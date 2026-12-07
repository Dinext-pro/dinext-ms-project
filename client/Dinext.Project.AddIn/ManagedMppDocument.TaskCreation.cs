using System;
using System.Globalization;
using System.IO;
using System.Linq;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        internal MSP.Task AppendUnscheduledTask(string title, Action<int> allowSetup)
        {
            RequireActive();
            var task = project.Tasks.Add() ?? throw new IOException("Project не создал строку задачи.");
            if (task.UniqueID < 1 || taskIds.ContainsKey(task.UniqueID))
                throw new InvalidDataException("Project вернул существующий UID вместо новой задачи.");
            allowSetup(task.UniqueID);
            // A row appended below a nested task inherits its outline level.
            if (task.OutlineLevel > 1)
                task.OutlineLevel = 1;
            task.Manual = true;
            task.Name = title;
            task.StartText = string.Empty;
            task.FinishText = string.Empty;
            task.DurationText = string.Empty;
            VerifyUnscheduledTask(project, task.UniqueID, title);
            return task;
        }

        internal void VerifyTasksBeforeAppend(MSP.Task added, string originalFingerprint, string originalMetadata)
        {
            RequireActive();
            if (CaptureDraft(project, taskIds, TaskTypes, protectSchedule, removedTask: added).Fingerprint != originalFingerprint ||
                MppCalendarFingerprint.Capture(project, added.UniqueID) != CalendarFingerprint ||
                CaptureStructuralMetadata(project, added.UniqueID) != originalMetadata)
                throw new InvalidDataException("При создании задачи Project изменил существующий график.");
        }

        internal static void VerifyUnscheduledTask(MSP.Project project, int uid, string title)
        {
            var task = project.Tasks.get_UniqueID(uid);
            if (task == null || task.Name != title || task.OutlineLevel != 1 ||
                project.Tasks.Cast<MSP.Task>().LastOrDefault(item => item != null)?.UniqueID != uid ||
                !(task.Manual is bool manual && manual) || !Flag(task.Placeholder) ||
                Flag(task.IsStartValid) || Flag(task.IsFinishValid) || Flag(task.IsDurationValid) ||
                Flag(task.Summary) || Flag(task.Milestone) || Flag(task.ExternalTask) ||
                task.Assignments.Count != 0 || task.TaskDependencies.Count != 0 ||
                task.ActualStart is DateTime || task.ActualFinish is DateTime ||
                Convert.ToDecimal(task.ActualWork, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToInt32(task.PercentComplete, CultureInfo.InvariantCulture) != 0 ||
                Convert.ToInt32(task.PhysicalPercentComplete, CultureInfo.InvariantCulture) != 0)
                throw new InvalidDataException("Project должен добавить самостоятельную ручную задачу без расписания и факта.");
        }

        private static bool Flag(object value) => Convert.ToBoolean(value, CultureInfo.InvariantCulture);
    }
}
