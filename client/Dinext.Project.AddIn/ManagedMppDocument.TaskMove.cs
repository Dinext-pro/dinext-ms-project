using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Dinext.Project.Protocol;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class TaskMoveTarget
    {
        internal TaskMoveTarget(string taskId, string parentTaskId, string title, string outline, bool canBeParent)
        {
            TaskId = taskId;
            ParentTaskId = parentTaskId;
            Title = title;
            Outline = outline;
            CanBeParent = canBeParent;
        }

        internal string TaskId { get; }
        internal string ParentTaskId { get; }
        internal string Title { get; }
        internal string Outline { get; }
        internal bool CanBeParent { get; }
    }

    internal sealed partial class ManagedMppDocument
    {
        internal IReadOnlyList<TaskMoveTarget> ReadTaskMoveTargets(int selectedUid)
        {
            RequireActive();
            var rows = MoveTasks();
            return rows.Where(task => task.UniqueID != selectedUid).Select(task =>
            {
                var parent = MoveParent(task);
                return new TaskMoveTarget(taskIds[task.UniqueID], parent.HasValue ? taskIds[parent.Value] : null,
                    task.Name, task.OutlineNumber,
                    Flag(task.Summary) && !MoveAncestors(parent).Contains(selectedUid));
            }).ToArray();
        }

        internal sealed class TaskMoveProjection
        {
            internal TaskMoveProjection(TaskMovePreview preview, ISet<int> summaries, ISet<int> generatedCodes,
                Dictionary<int, DurationScheduleChange> schedule, string protectedFingerprint, string calendar, string metadata)
            {
                Preview = preview;
                Summaries = summaries;
                GeneratedCodes = generatedCodes;
                OriginalSchedule = schedule;
                ProtectedFingerprint = protectedFingerprint;
                Calendar = calendar;
                Metadata = metadata;
            }

            internal TaskMovePreview Preview { get; }
            internal ISet<int> Summaries { get; }
            internal ISet<int> GeneratedCodes { get; }
            internal Dictionary<int, DurationScheduleChange> OriginalSchedule { get; }
            internal string ProtectedFingerprint { get; }
            internal string Calendar { get; }
            internal string Metadata { get; }
        }

        internal TaskMoveProjection CaptureTaskMoveSource(int uid, string parentTaskId, TaskMovePreview preview)
        {
            RequireActive();
            if (!protectSchedule)
                throw new InvalidOperationException("Для переноса откройте рабочий MPP с минутной редакцией Dinext.");
            VerifyCalendar();
            VerifyProtectedFields();
            var moving = ReadMappedTask(uid);
            var sourceParent = MoveParent(moving);
            var targetParent = MoveUid(parentTaskId);
            var affected = new HashSet<int>();
            if (sourceParent != targetParent)
            {
                affected.UnionWith(MoveAncestors(sourceParent));
                affected.UnionWith(MoveAncestors(targetParent));
            }
            if (!new HashSet<string>(affected.Select(id => taskIds[id]), StringComparer.Ordinal).SetEquals(preview.SummaryTaskIds))
                throw new InvalidDataException("Ветви рабочего MPP расходятся с предпросмотром Dinext.");

            var parents = new HashSet<string>(preview.Positions.Select(row => row.ParentTaskId), StringComparer.Ordinal);
            var rows = MoveTasks();
            var summaries = new HashSet<int>(rows.Where(row => affected.Contains(row.UniqueID) &&
                parents.Contains(taskIds[row.UniqueID]) && !Flag(row.Manual)).Select(row => row.UniqueID));
            var generatedCodes = new HashSet<int>(rows.Where(row => row.WBS == row.OutlineNumber).Select(row => row.UniqueID));
            return new TaskMoveProjection(preview, summaries, generatedCodes,
                rows.ToDictionary(row => row.UniqueID, row => MppDurationProjection.ReadSchedule(row, taskIds)),
                CaptureMoveProtection(summaries), CaptureMoveCalendar(rows),
                CaptureStructuralMetadata(project, compareMove: true));
        }

        internal void MoveNativeTask(int uid, string parentTaskId, string beforeTaskId)
        {
            RequireActive();
            var parent = MoveUid(parentTaskId);
            var neighbor = MoveUid(beforeTaskId);
            var current = MoveParent(ReadMappedTask(uid));
            var destination = MoveAncestors(parent).ToArray();
            if (destination.Contains(uid) || neighbor == uid ||
                (neighbor.HasValue && MoveParent(ReadMappedTask(neighbor.Value)) != parent))
                throw new InvalidDataException("Положение задачи в MPP расходится с выбранной ветвью.");
            var shared = MoveAncestors(current).Intersect(destination).Select(item => (int?)item).FirstOrDefault();
            while (current != shared)
            {
                var next = MoveParent(ReadMappedTask(current.Value));
                SortMoveSiblings(current, uid, beforeUid: null);
                ReadMappedTask(uid).OutlineOutdent();
                RequireMoveParent(uid, next);
                current = next;
            }
            foreach (var destinationGroup in destination.TakeWhile(item => item != shared).Reverse())
            {
                var afterGroup = MoveTasks().Where(row => row.UniqueID != uid && MoveParent(row) == current)
                    .SkipWhile(row => row.UniqueID != destinationGroup).Skip(1).FirstOrDefault();
                SortMoveSiblings(current, uid, afterGroup?.UniqueID);
                ReadMappedTask(uid).OutlineIndent();
                RequireMoveParent(uid, destinationGroup);
                current = destinationGroup;
            }
            SortMoveSiblings(parent, uid, neighbor);
        }

        internal (DurationScheduleChange[] Changes, TaskMoveSummaryProgress[] SummaryProgress, bool ReopenForWbs) VerifyTaskMove(TaskMoveProjection before,
            bool allowGeneratedCodesBeforeSave = false)
        {
            RequireActive();
            VerifyProtectedFields();
            var expected = before.Preview.Positions;
            var rows = MoveTasks();
            if (rows.Length != expected.Count)
                throw new InvalidDataException("После переноса изменился состав задач Project.");
            var parents = new HashSet<string>(expected.Select(row => row.ParentTaskId), StringComparer.Ordinal);
            var reopenForWbs = false;
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                var wanted = expected[index];
                var parent = MoveParent(row);
                if (!taskIds.TryGetValue(row.UniqueID, out var taskId) || taskId != wanted.TaskId ||
                    (parent.HasValue ? taskIds[parent.Value] : null) != wanted.ParentTaskId ||
                    row.ID != wanted.RowId || row.OutlineLevel != wanted.OutlineLevel ||
                    Flag(row.Summary) != parents.Contains(taskId))
                    throw new InvalidDataException("Project не подтвердил иерархию и порядок из предпросмотра Dinext.");
                if (row.WBS == wanted.Wbs)
                    continue;
                if (!allowGeneratedCodesBeforeSave || !before.GeneratedCodes.Contains(row.UniqueID) || row.WBS != row.OutlineNumber)
                    throw new InvalidDataException("Код СДР задачи после переноса расходится с предпросмотром Dinext.");
                reopenForWbs = true;
            }

            if (CaptureMoveProtection(before.Summaries) != before.ProtectedFingerprint ||
                CaptureMoveCalendar(rows) != before.Calendar ||
                CaptureStructuralMetadata(project, compareMove: true) != before.Metadata)
                throw new InvalidDataException("При переносе Project изменил защищённые данные MPP.");

            var changes = new List<DurationScheduleChange>();
            var progress = new List<TaskMoveSummaryProgress>();
            var children = rows.ToLookup(MoveParent);
            foreach (var row in rows)
            {
                var prior = before.OriginalSchedule[row.UniqueID];
                var current = MppDurationProjection.ReadSchedule(row, taskIds);
                if (before.Summaries.Contains(row.UniqueID))
                    progress.Add(ReadMoveSummaryProgress(row, children[row.UniqueID], current));
                if (prior.Start == current.Start && prior.Finish == current.Finish &&
                    prior.DurationMinutes == current.DurationMinutes && prior.PercentComplete == current.PercentComplete &&
                    prior.Critical == current.Critical && prior.TotalSlackMinutes == current.TotalSlackMinutes &&
                    prior.FreeSlackMinutes == current.FreeSlackMinutes)
                    continue;
                if (!before.Summaries.Contains(row.UniqueID))
                    throw new InvalidDataException("Перенос изменил расписание задачи вне затронутых автоматических сводных.");
                changes.Add(current);
            }
            return (changes.ToArray(), progress.ToArray(), reopenForWbs);
        }

        private static TaskMoveSummaryProgress ReadMoveSummaryProgress(MSP.Task summary, IEnumerable<MSP.Task> children,
            DurationScheduleChange schedule)
        {
            int Minutes(object value) => MppDurationProjection.ReadMinutes(value) ??
                throw new InvalidDataException("Project не вернул числовые трудозатраты сводной задачи.");
            var assignments = summary.Assignments.Cast<MSP.Assignment>().ToArray();
            var work = Minutes(summary.Work);
            var actual = Minutes(summary.ActualWork);
            var milestone = Flag(summary.Milestone);
            if (work != children.Sum(task => (long)Minutes(task.Work)) + assignments.Sum(row => (long)Minutes(row.Work)) ||
                actual != children.Sum(task => (long)Minutes(task.ActualWork)) + assignments.Sum(row => (long)Minutes(row.ActualWork)) ||
                Minutes(summary.RemainingWork) != work - actual ||
                (milestone && (schedule.DurationMinutes != 0 || schedule.Start != schedule.Finish)))
                throw new InvalidDataException("После переноса Project не подтвердил расчёт трудозатрат или длительность сводной задачи.");
            return new TaskMoveSummaryProgress
            {
                TaskId = schedule.TaskId, WorkMinutes = work, ActualWorkMinutes = actual,
                PercentWorkComplete = Minutes(summary.PercentWorkComplete), Milestone = milestone,
                ActualStart = MppDurationProjection.ReadDate(summary.ActualStart),
                ActualFinish = MppDurationProjection.ReadDate(summary.ActualFinish),
            };
        }

        private string CaptureMoveProtection(ISet<int> summaries) =>
            CaptureDraft(project, taskIds, TaskTypes, protectSchedule, moveSummaries: summaries).Fingerprint;

        private string CaptureMoveCalendar(IEnumerable<MSP.Task> rows) =>
            MppCalendarFingerprint.Capture(project, rows.OrderBy(row => row.UniqueID));

        private MSP.Task[] MoveTasks() => project.Tasks.Cast<MSP.Task>().Where(row => row != null).OrderBy(row => row.ID).ToArray();

        private static int? MoveParent(MSP.Task task) => task.OutlineLevel > 1 ? task.OutlineParent.UniqueID : (int?)null;

        private int? MoveUid(string taskId) => taskId == null ? (int?)null : taskIds.Single(pair => pair.Value == taskId).Key;

        private IEnumerable<int> MoveAncestors(int? parent)
        {
            while (parent.HasValue)
            {
                yield return parent.Value;
                parent = MoveParent(ReadMappedTask(parent.Value));
            }
        }

        private void RequireMoveParent(int uid, int? expected)
        {
            if (MoveParent(ReadMappedTask(uid)) != expected)
                throw new InvalidDataException("Project не переместил задачу в ожидаемую ветвь.");
        }

        private void SortMoveSiblings(int? parent, int uid, int? beforeUid)
        {
            var rows = MoveTasks();
            var peers = rows.Where(row => MoveParent(row) == parent).ToArray();
            var ordered = peers.Select(row => row.UniqueID).ToList();
            if (!ordered.Remove(uid))
                throw new InvalidDataException("В исходной ветви MPP нет переносимой задачи.");
            var index = beforeUid.HasValue ? ordered.IndexOf(beforeUid.Value) : ordered.Count;
            if (index < 0)
                throw new InvalidDataException("В целевой ветви MPP нет выбранной соседней задачи.");
            ordered.Insert(index, uid);
            if (ordered.SequenceEqual(peers.Select(row => row.UniqueID)) &&
                rows.Select((row, position) => row.ID == position + 1).All(matches => matches))
                return;

            var names = rows.ToDictionary(row => row.UniqueID, row => row.Name);
            var ranks = rows.ToDictionary(row => row.UniqueID, row => row.ID);
            for (var rank = 0; rank < peers.Length; rank++)
                ranks[ordered[rank]] = peers[rank].ID;
            try
            {
                foreach (var row in rows)
                    row.Name = ranks[row.UniqueID].ToString("D10", CultureInfo.InvariantCulture);
                var field = application.FieldConstantToFieldName(MSP.PjField.pjTaskName);
                if (!application.Sort(Key1: field, Ascending1: true, Renumber: true, Outline: true))
                    throw new IOException("Project отклонил перестановку задач.");
            }
            finally
            {
                foreach (var pair in names)
                    ReadMappedTask(pair.Key).Name = pair.Value;
            }
            if (!MoveTasks().Where(row => MoveParent(row) == parent).Select(row => row.UniqueID).SequenceEqual(ordered))
                throw new InvalidDataException("Project не подтвердил порядок задач внутри ветви.");
        }
    }
}
