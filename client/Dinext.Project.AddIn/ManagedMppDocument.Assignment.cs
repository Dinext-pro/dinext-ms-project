using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Dinext.Project.Protocol;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        internal MppAssignmentAddition AddNativeAssignment(int taskUid, int resourceUid, DateTime start, DateTime finish,
            int minutes, Action allowNew, Action<int> allowWork)
        {
            RequireActive();
            var task = ReadMappedTask(taskUid);
            var worker = project.Resources.Cast<MSP.Resource>().SingleOrDefault(item => item?.UniqueID == resourceUid);
            if (!protectSchedule || worker?.Type != MSP.PjResourceTypes.pjResourceTypeWork ||
                Flag(task.Summary) || Flag(task.Milestone) || Flag(task.ExternalTask) ||
                !Equals(task.Start, start) || !Equals(task.Finish, finish) || minutes <= 0 ||
                task.Assignments.Cast<MSP.Assignment>().Any(item => item.Resource?.UniqueID == resourceUid))
                throw new InvalidDataException("Выбранная задача, ресурс или период изменились. Обновите снимок Dinext.");

            var before = new Dictionary<int, (object Work, object Remaining)>();
            for (var row = task; ; row = row.OutlineParent)
            {
                before.Add(row.UniqueID, (row.Work, row.RemainingWork));
                if (row.OutlineLevel == 1)
                    break;
            }
            var existing = new HashSet<int>(project.Tasks.Cast<MSP.Task>().Where(item => item != null)
                .SelectMany(item => item.Assignments.Cast<MSP.Assignment>()).Select(item => item.UniqueID));
            var units = minutes / Convert.ToDouble(task.Duration, CultureInfo.InvariantCulture);
            if (!(units > 0 && units <= int.MaxValue))
                throw new InvalidDataException("Назначение требует задачи с заданной продолжительностью.");
            allowNew();
            var added = task.Assignments.Add(task.ID, worker.ID, units);
            if (added == null || added.UniqueID <= 0 || existing.Contains(added.UniqueID))
                throw new InvalidDataException("Project не создал новое назначение.");
            if (MppAssignmentAddition.Minutes(added.Work) != minutes)
            {
                allowWork(added.UniqueID);
                added.Work = minutes;
            }
            return new MppAssignmentAddition(taskUid, resourceUid, added.UniqueID, start, finish, minutes, before);
        }

        internal NativeAssignment VerifyAssignmentAddition(MppAssignmentAddition addition, string originalFingerprint)
        {
            RequireActive();
            VerifyProtectedFields();
            VerifyCalendar();
            var result = addition.Read(project);
            if (CaptureDraft(project, taskIds, TaskTypes, protectSchedule, addition: addition).Fingerprint != originalFingerprint)
                throw new InvalidDataException("При назначении ресурса Project изменил другие данные расписания.");
            return result;
        }

        internal void VerifyConfirmedAssignment(SavedAssignment expected)
        {
            RequireActive();
            var start = DateTime.ParseExact(expected.Start, "s", CultureInfo.InvariantCulture);
            var finish = DateTime.ParseExact(expected.Finish, "s", CultureInfo.InvariantCulture);
            MppAssignmentAddition.Read(project, expected.TaskUid, expected.ResourceUid, expected.AssignmentUid, start,
                finish, expected.WorkMinutes);
        }
    }

    internal sealed class MppAssignmentAddition
    {
        private readonly int taskUid;
        private readonly int resourceUid;
        private readonly int assignmentUid;
        private readonly DateTime start;
        private readonly DateTime finish;
        private readonly int minutes;
        private readonly IReadOnlyDictionary<int, (object Work, object Remaining)> originalWork;

        public MppAssignmentAddition(int taskUid, int resourceUid, int assignmentUid, DateTime start, DateTime finish,
            int minutes, IReadOnlyDictionary<int, (object Work, object Remaining)> originalWork)
        {
            this.taskUid = taskUid;
            this.resourceUid = resourceUid;
            this.assignmentUid = assignmentUid;
            this.start = start;
            this.finish = finish;
            this.minutes = minutes;
            this.originalWork = originalWork;
        }

        internal bool IsAddedAssignment(MSP.Task task, MSP.Assignment assignment) =>
            task.UniqueID == taskUid && assignment.UniqueID == assignmentUid && assignment.Resource?.UniqueID == resourceUid;

        internal object NormalizeWork(MSP.Task task, bool remaining)
        {
            var actual = remaining ? task.RemainingWork : task.Work;
            if (!originalWork.TryGetValue(task.UniqueID, out var before))
                return actual;
            var expected = remaining ? before.Remaining : before.Work;
            if (Minutes(actual) != Minutes(expected) + minutes)
                throw new InvalidDataException($"Project изменил трудозатраты задачи с UID {task.UniqueID}.");
            return expected;
        }

        internal NativeAssignment Read(MSP.Project project) => Read(project, taskUid, resourceUid, assignmentUid, start, finish, minutes);

        internal static NativeAssignment Read(MSP.Project project, int taskUid, int resourceUid, int assignmentUid, DateTime start,
            DateTime finish, int minutes)
        {
            var task = project.Tasks.get_UniqueID(taskUid);
            var assignments = task?.Assignments.Cast<MSP.Assignment>()
                .Where(item => item.Resource?.UniqueID == resourceUid).ToArray();
            var assignment = assignments?.Length == 1 ? assignments[0] : null;
            if (assignment == null || assignment.UniqueID != assignmentUid || assignment.Task?.UniqueID != taskUid ||
                !Equals(assignment.Start, start) || !Equals(assignment.Finish, finish) ||
                Minutes(assignment.Work) != minutes || Minutes(assignment.RemainingWork) != minutes ||
                Minutes(assignment.ActualWork) != 0 || assignment.ActualStart is DateTime || assignment.ActualFinish is DateTime ||
                Minutes(assignment.OvertimeWork) != 0 || Minutes(assignment.ActualOvertimeWork) != 0 ||
                Minutes(assignment.RemainingOvertimeWork) != 0 || MppScheduleFingerprint.HasAssignmentBaseline(assignment))
                throw new InvalidDataException("Project изменил период, трудозатраты или факт нового назначения.");

            return new NativeAssignment
            {
                UniqueId = assignmentUid, TaskUniqueId = taskUid, ResourceUniqueId = resourceUid,
                Units = Convert.ToDouble(assignment.Units, CultureInfo.InvariantCulture), WorkMinutes = minutes,
                ActualWorkMinutes = 0,
            };
        }

        internal static decimal Minutes(object value) => Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }
}
