using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        internal MSP.Task SelectedTaskForDeletion()
        {
            var mapped = SelectedMappedTask();
            RequireDeletable(mapped);
            return mapped;
        }

        internal MSP.Task SelectedMappedTask()
        {
            RequireActive();
            var selection = application.ActiveSelection?.Tasks;
            if (selection == null || selection.Count != 1)
                throw new InvalidOperationException("Выберите одну задачу в таблице Project.");
            var selected = selection.Cast<MSP.Task>().Single();
            if (selected == null || !taskIds.ContainsKey(selected.UniqueID) ||
                !string.Equals((selected.Parent as MSP.Project)?.FullName, planPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выберите связанную с Dinext задачу.");
            return ReadMappedTask(selected.UniqueID);
        }

        internal void VerifyStructuralSource(PlanCheckpoint expected)
        {
            VerifySavedCheckpoint(expected);
            if (!project.Saved && CaptureStructuralMetadata(project) != ReadSavedPlan(saved => CaptureStructuralMetadata(saved)))
                throw new InvalidOperationException("Сохраните или откройте заново рабочий MPP перед изменением состава задач.");
        }

        internal static string CaptureStructuralMetadata(MSP.Project plan, int? excludedUid = null,
            IReadOnlyDictionary<string, (string Before, string After)> linkedProjections = null, bool compareMove = false)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            var builtIn = Get(plan, "BuiltinDocumentProperties");
            foreach (var index in new[] { 1, 2, 3, 4, 5, 18, 20, 21, 29 })
                WriteValue(writer, Get(Get(builtIn, "Item", index), "Value"));
            WriteValue(writer, plan.ProjectNotes);
            WriteValue(writer, plan.AutoLinkTasks);

            var custom = Get(plan, "CustomDocumentProperties");
            var count = Convert.ToInt32(Get(custom, "Count"), CultureInfo.InvariantCulture);
            for (var index = 1; index <= count; index++)
            {
                var property = Get(custom, "Item", index);
                var name = (string)Get(property, "Name");
                if (PropertyNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                writer.Write(name);
                WriteValue(writer, Get(property, "Type"));
                var value = Get(property, "Value");
                if (linkedProjections != null)
                {
                    var source = Flag(Get(property, "LinkToContent")) ? (string)Get(property, "LinkSource") : null;
                    WriteValue(writer, source);
                    if (source != null && linkedProjections.TryGetValue(source, out var projection) &&
                        Equals(value, projection.Before))
                        value = projection.After;
                }
                WriteValue(writer, value);
            }

            var tasks = plan.Tasks.Cast<MSP.Task>().Where(item => item != null && item.UniqueID != excludedUid);
            foreach (var task in compareMove ? tasks.OrderBy(task => task.UniqueID) : tasks)
            {
                writer.Write(task.UniqueID);
                WriteValue(writer, task.Notes);
                WriteValue(writer, task.PhysicalPercentComplete);
                WriteValue(writer, task.ActualCost);
            }
            foreach (var resource in plan.Resources.Cast<MSP.Resource>().Where(item => item != null))
            {
                writer.Write(resource.UniqueID);
                WriteValue(writer, resource.Notes);
            }
            writer.Flush();
            return Hash(buffer.ToArray());
        }

        internal void VerifySavedCheckpoint(PlanCheckpoint expected)
        {
            var actual = ReadCheckpoint();
            if (actual == null || actual.Id != expected.Id || actual.Fingerprint != expected.Fingerprint ||
                !MatchesSavedModel(expected))
                throw new InvalidDataException("Содержимое MPP расходится с сохранённой контрольной точкой.");
        }

        internal static bool HasCheckpointId(string path, PlanCheckpoint expected) =>
            Guid.TryParse(MppCheckpointStorage.ReadProperties(path, PropertyNames)[2], out var id) && id == expected.Id;

        internal string FingerprintAfterDeletion(IReadOnlyDictionary<int, string> remaining, ManagedMppTaskTypes types,
            int? removedUid = null)
        {
            RequireActive();
            return CaptureDraft(project, remaining, types, protectSchedule, compareAfterDeletion: true,
                removedTask: removedUid.HasValue ? ReadMappedTask(removedUid.Value) : null).Fingerprint;
        }

        internal void DeleteNativeTask(int uid, Action armDeletion)
        {
            RequireActive();
            var task = ReadMappedTask(uid);
            RequireDeletable(task);
            if (!application.EditGoTo(ID: task.ID) || !application.SelectRow() ||
                !application.ActiveSelection.Tasks.Cast<MSP.Task>()
                    .Select(selected => selected?.UniqueID).SequenceEqual(new int?[] { uid }))
                throw new InvalidOperationException("Строка задачи недоступна в сохранённом представлении MPP.");
            armDeletion();
            if (!application.EditDelete())
                throw new IOException("Project не выполнил удаление выбранной задачи.");
        }

        private static void RequireDeletable(MSP.Task task)
        {
            if (task.OutlineLevel != 1 || Convert.ToBoolean(task.Summary, CultureInfo.InvariantCulture) ||
                Convert.ToBoolean(task.Milestone, CultureInfo.InvariantCulture) ||
                Convert.ToBoolean(task.ExternalTask, CultureInfo.InvariantCulture) ||
                task.TaskDependencies.Count != 0 || task.Assignments.Count != 0 ||
                Convert.ToInt32(task.PercentComplete, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToInt32(task.PercentWorkComplete, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToInt32(task.PhysicalPercentComplete, CultureInfo.InvariantCulture) != 0 ||
                task.ActualStart is DateTime || task.ActualFinish is DateTime ||
                Convert.ToDecimal(task.ActualDuration, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToDecimal(task.ActualWork, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToDecimal(task.ActualOvertimeWork, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToDecimal(task.ActualCost, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToDecimal(task.ActualOvertimeCost, CultureInfo.InvariantCulture) != 0)
                throw new InvalidOperationException("Можно удалить только самостоятельную незапущенную задачу без связей и назначений.");
        }
    }
}
