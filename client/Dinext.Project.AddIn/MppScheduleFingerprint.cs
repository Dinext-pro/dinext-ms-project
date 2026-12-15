using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal static class MppScheduleFingerprint
    {
        private static readonly MSP.PjAssignmentTimescaledData[] WorkCurves =
        {
            MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledWork,
            MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledActualWork,
            MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledOvertimeWork,
            MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledActualOvertimeWork,
        };
        private static readonly string[] Baselines = Enumerable.Range(0, 11)
            .Select(index => index == 0 ? "Baseline" : "Baseline" + index.ToString(CultureInfo.InvariantCulture)).ToArray();
        private static readonly MSP.PjAssignmentTimescaledData[] BaselineWorkCurves = Baselines
            .Select(name => (MSP.PjAssignmentTimescaledData)Enum.Parse(typeof(MSP.PjAssignmentTimescaledData),
                "pjAssignmentTimescaled" + name + "Work")).ToArray();

        internal static void Write(BinaryWriter writer, MSP.Project project, MSP.Task[] tasks,
            bool compareAfterDeletion, int? removedRow, MppAssignmentAddition addition = null,
            MppDurationProjection duration = null, ISet<int> moveSummaries = null)
        {
            if (project.Subprojects.Count != 0 || tasks.Any(task => Convert.ToBoolean(task.ExternalTask, CultureInfo.InvariantCulture)))
                throw new InvalidDataException("Журнал не поддерживает вложенные проекты и внешние задачи в связанном MPP.");

            // Deleting a leaf may move the boundary calculated from the remaining tasks.
            var fromStart = project.ScheduleFromStart;
            WriteValues(writer, compareAfterDeletion && !fromStart ? null : (object)project.ProjectStart,
                (compareAfterDeletion || duration != null) && fromStart ? null : (object)project.ProjectFinish, fromStart,
                project.StatusDate);
            writer.Write(tasks.Length);
            foreach (var task in tasks)
                WriteTask(writer, task, task.ID > removedRow ? RenumberWbs(task) : task.WBS, addition, duration, moveSummaries);

            var resources = project.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                .OrderBy(resource => resource.UniqueID).ToArray();
            writer.Write(resources.Length);
            foreach (var resource in resources)
                WriteResource(writer, resource);
        }

        private static string RenumberWbs(MSP.Task task)
        {
            var wbs = task.WBS;
            if (wbs != task.OutlineNumber)
                return wbs;
            var separator = wbs.IndexOf('.');
            var root = separator < 0 ? wbs : wbs.Substring(0, separator);
            var shifted = (int.Parse(root, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture);
            return separator < 0 ? shifted : shifted + wbs.Substring(separator);
        }

        private static void WriteTask(BinaryWriter writer, MSP.Task task, string wbs, MppAssignmentAddition addition,
            MppDurationProjection duration, ISet<int> moveSummaries)
        {
            var summaryMoved = moveSummaries?.Contains(task.UniqueID) == true;
            var datesMove = summaryMoved || duration?.IncludesDates(task.UniqueID) == true;
            var durationChanges = summaryMoved || duration?.IncludesDuration(task.UniqueID) == true;
            var summaryRollsUp = summaryMoved || duration?.IncludesSummary(task.UniqueID) == true;
            var moving = moveSummaries != null;
            WriteValues(writer, task.UniqueID, moving ? null : (object)task.OutlineLevel, moving ? null : wbs,
                task.Manual, moving ? null : (object)task.Summary,
            summaryMoved ? null : (object)task.Milestone, task.Active, task.Type, task.EffortDriven,
                datesMove ? null : task.StartText, datesMove ? null : task.FinishText,
                durationChanges ? null : task.DurationText,
                datesMove ? null : (object)task.ScheduledStart, datesMove ? null : (object)task.ScheduledFinish,
                durationChanges ? null : (object)task.ScheduledDuration,
            task.Deadline, summaryMoved ? null : (object)task.Stop, summaryMoved ? null : (object)task.Resume,
            summaryMoved ? null : (object)task.ActualStart, summaryMoved ? null : (object)task.ActualFinish,
                summaryRollsUp ? null : (object)task.ActualDuration, durationChanges ? null : (object)task.RemainingDuration,
            summaryMoved ? null : addition == null ? task.RemainingWork : addition.NormalizeWork(task, remaining: true),
                task.OvertimeWork, task.ActualOvertimeWork,
            summaryRollsUp ? null : (object)task.PercentComplete, summaryMoved ? null : (object)task.PercentWorkComplete,
            task.Priority, task.LevelingDelay,
                task.PreleveledStart, task.PreleveledFinish, task.LevelingCanSplit, task.LevelIndividualAssignments);
            WriteBaselines(writer, task, "Start", "Finish", "Duration", "Work", "Cost");

            var parts = task.SplitParts;
            writer.Write(parts.Count);
            for (var index = 1; index <= parts.Count; index++)
            {
                var part = parts[index];
                var taskSpan = datesMove && parts.Count == 1 && Equals(part.Start, task.Start) && Equals(part.Finish, task.Finish);
                WriteValues(writer, taskSpan ? null : (object)part.Start, taskSpan ? null : (object)part.Finish);
            }

            var links = task.TaskDependencies.Cast<MSP.TaskDependency>()
                .Where(link => link.From.UniqueID == task.UniqueID)
                .OrderBy(link => link.To.UniqueID).ThenBy(link => link.Type).ToArray();
            writer.Write(links.Length);
            foreach (var link in links)
                WriteValues(writer, link.To.UniqueID, link.Type, link.Lag, link.LagType);

            var assignments = task.Assignments.Cast<MSP.Assignment>()
                .Where(item => addition == null || !addition.IsAddedAssignment(task, item))
                .OrderBy(item => item.UniqueID).ToArray();
            writer.Write(assignments.Length);
            foreach (var assignment in assignments)
                WriteAssignment(writer, assignment);
        }

        private static void WriteResource(BinaryWriter writer, MSP.Resource resource)
        {
            WriteValues(writer, resource.UniqueID, resource.ID, resource.Name, resource.Type, resource.BaseCalendar,
                resource.MaxUnits, resource.CanLevel, resource.StandardRate, resource.OvertimeRate, resource.CostPerUse);
            WriteBaselines(writer, resource, "Work", "Cost");
            if (resource.Type == MSP.PjResourceTypes.pjResourceTypeWork)
            {
                MppCalendarFingerprint.WriteCalendar(writer, resource.Calendar);
                var availability = resource.Availabilities;
                writer.Write(availability.Count);
                for (var index = 1; index <= availability.Count; index++)
                {
                    var interval = availability[index];
                    WriteValues(writer, interval.AvailableFrom, interval.AvailableTo, interval.AvailableUnit);
                }
            }
        }

        private static void WriteAssignment(BinaryWriter writer, MSP.Assignment assignment)
        {
            WriteValues(writer, assignment.UniqueID, assignment.Resource?.UniqueID, assignment.Units,
                assignment.Start, assignment.Finish, assignment.ActualStart, assignment.ActualFinish,
                assignment.Work, assignment.ActualWork, assignment.RemainingWork, assignment.OvertimeWork,
                assignment.ActualOvertimeWork, assignment.RemainingOvertimeWork, assignment.WorkContour,
                assignment.Delay, assignment.LevelingDelay, assignment.CostRateTable);
            if (!(assignment.Start is DateTime start) || !(assignment.Finish is DateTime finish))
                throw new InvalidDataException("У назначения нет полного диапазона дат для проверки повременной работы.");
            if (assignment.ActualStart is DateTime actualStart && actualStart < start)
                start = actualStart;
            if (assignment.ActualFinish is DateTime actualFinish && actualFinish > finish)
                finish = actualFinish;
            foreach (var field in WorkCurves)
                WriteTimephased(writer, assignment, field, start, finish);
            for (var index = 0; index < Baselines.Length; index++)
            {
                var prefix = Baselines[index];
                var baselineStart = ReadBaselineField(assignment, prefix + "Start");
                var baselineFinish = ReadBaselineField(assignment, prefix + "Finish");
                WriteValues(writer, baselineStart, baselineFinish, ReadBaselineField(assignment, prefix + "Work"),
                    ReadBaselineField(assignment, prefix + "Cost"));
                // Project can store timephased baseline work independently of its totals and dates.
                WriteTimephased(writer, assignment, BaselineWorkCurves[index],
                    baselineStart is DateTime bookedStart && bookedStart < start ? bookedStart : start,
                    baselineFinish is DateTime bookedFinish && bookedFinish > finish ? bookedFinish : finish);
            }
        }

        private static void WriteTimephased(BinaryWriter writer, MSP.Assignment assignment,
            MSP.PjAssignmentTimescaledData field, DateTime start, DateTime finish)
        {
            var days = assignment.TimeScaleData(start.Date, finish, field, MSP.PjTimescaleUnit.pjTimescaleDays);
            writer.Write(days.Count);
            foreach (MSP.TimeScaleValue day in days)
            {
                var startDate = day.StartDate;
                var endDate = day.EndDate;
                var value = day.Value;
                WriteValues(writer, startDate, endDate, value);
                if (value == null || value is string work && work.Length == 0)
                {
                    writer.Write(0);
                    continue;
                }
                var minutes = assignment.TimeScaleData(startDate, endDate, field, MSP.PjTimescaleUnit.pjTimescaleMinutes);
                writer.Write(minutes.Count);
                foreach (MSP.TimeScaleValue minute in minutes)
                    WriteValue(writer, minute.Value);
            }
        }

        private static void WriteBaselines(BinaryWriter writer, object item, params string[] suffixes)
        {
            foreach (var prefix in Baselines)
                foreach (var suffix in suffixes)
                    WriteValue(writer, ReadBaselineField(item, prefix + suffix));
        }

        private static object ReadBaselineField(object item, string name) =>
            item.GetType().InvokeMember(name, BindingFlags.GetProperty, null, item, null);

        internal static bool HasAssignmentBaseline(MSP.Assignment assignment) => Baselines.Any(prefix =>
            ReadBaselineField(assignment, prefix + "Start") is DateTime ||
            ReadBaselineField(assignment, prefix + "Finish") is DateTime ||
            Convert.ToDecimal(ReadBaselineField(assignment, prefix + "Work"), CultureInfo.InvariantCulture) != 0 ||
            Convert.ToDecimal(ReadBaselineField(assignment, prefix + "Cost"), CultureInfo.InvariantCulture) != 0);

        private static void WriteValues(BinaryWriter writer, params object[] values)
        {
            foreach (var value in values)
                WriteValue(writer, value);
        }

        private static void WriteValue(BinaryWriter writer, object value)
        {
            writer.Write(value != null);
            if (value != null)
                writer.Write(value is DateTime date ? date.ToString("O", CultureInfo.InvariantCulture)
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        }
    }
}
