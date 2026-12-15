using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        private static readonly Regex LocalCustomSlot = new Regex(
            "^(Cost|Date|Duration|Finish|Flag|Number|OutlineCode|Start|Text)[1-9][0-9]*$", RegexOptions.CultureInvariant);
        private static readonly MSP.PjCustomField[] LocalTaskCustomFields = LocalCustomFields("pjCustomTask");
        private static readonly MSP.PjCustomField[] LocalResourceCustomFields = LocalCustomFields("pjCustomResource");
        private static readonly string[] TaskCustomProperties = LocalCustomProperties(typeof(MSP.Task));
        private static readonly string[] NativeTaskMetadataFields = TaskCustomProperties
            .Where(field => !field.StartsWith("Text", StringComparison.Ordinal)).Concat(new[]
            {
                nameof(MSP.Task.FixedCost), nameof(MSP.Task.FixedCostAccrual), nameof(MSP.Task.Contact),
                nameof(MSP.Task.HyperlinkAddress), nameof(MSP.Task.HyperlinkSubAddress), nameof(MSP.Task.HyperlinkScreenTip),
            }).ToArray();
        private static readonly string[] NativeResourceMetadataFields = LocalCustomProperties(typeof(MSP.Resource)).Concat(new[]
            {
                nameof(MSP.Resource.Code), nameof(MSP.Resource.Group), nameof(MSP.Resource.Initials),
            }).ToArray();
        private static readonly string[] NativeAssignmentCustomFields = LocalCustomProperties(typeof(MSP.Assignment));

        private static MSP.PjCustomField[] LocalCustomFields(string prefix) => Enum.GetNames(typeof(MSP.PjCustomField))
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && LocalCustomSlot.IsMatch(name.Substring(prefix.Length)))
            .Select(name => (MSP.PjCustomField)Enum.Parse(typeof(MSP.PjCustomField), name)).ToArray();

        private static string[] LocalCustomProperties(Type entity) => new[] { entity }.Concat(entity.GetInterfaces())
            .SelectMany(type => type.GetProperties()).Select(property => property.Name)
            .Where(name => LocalCustomSlot.IsMatch(name)).Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();

        private static string CaptureNativeMetadata(MSP.Project plan)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write(CaptureStructuralMetadata(plan));
            var application = plan.Application;
            foreach (var field in LocalTaskCustomFields.Concat(LocalResourceCustomFields))
                WriteValue(writer, application.CustomFieldGetName(field));

            // The normal task text proof covers mapped and unmapped Text fields, including the managed type slot.
            // This probe covers editable local values outside the journal's field mappings.
            var summary = plan.ProjectSummaryTask;
            WriteNativeFields(writer, summary, TaskCustomProperties);
            foreach (var task in plan.Tasks.Cast<MSP.Task>().Where(task => task != null).OrderBy(task => task.UniqueID))
            {
                writer.Write(task.UniqueID);
                WriteNativeFields(writer, task, NativeTaskMetadataFields);
                var assignments = task.Assignments.Cast<MSP.Assignment>().Where(row => row?.Resource != null)
                    .OrderBy(row => row.UniqueID).ToArray();
                writer.Write(assignments.Length);
                foreach (var assignment in assignments)
                {
                    writer.Write(assignment.UniqueID);
                    WriteValue(writer, assignment.Notes);
                    WriteValue(writer, assignment.ActualCost);
                    WriteValue(writer, assignment.BookingType);
                    WriteNativeFields(writer, assignment, NativeAssignmentCustomFields);
                }
            }
            foreach (var resource in plan.Resources.Cast<MSP.Resource>().Where(resource => resource != null).OrderBy(resource => resource.UniqueID))
            {
                writer.Write(resource.UniqueID);
                WriteNativeFields(writer, resource, NativeResourceMetadataFields);
            }
            writer.Flush();
            return Hash(buffer.ToArray());
        }

        private static void WriteNativeFields(BinaryWriter writer, object entity, string[] fields)
        {
            foreach (var field in fields)
            {
                var value = Get(entity, field);
                // Project's formatted GetField value can hide a change below the display precision.
                if (value is double precise)
                    writer.Write(precise.ToString("R", CultureInfo.InvariantCulture));
                else if (value is float singlePrecision)
                    writer.Write(singlePrecision.ToString("R", CultureInfo.InvariantCulture));
                else
                    WriteValue(writer, value);
            }
        }
    }
}
