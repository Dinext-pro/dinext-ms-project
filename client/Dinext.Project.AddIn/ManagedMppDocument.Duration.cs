using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Dinext.Project.Protocol;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
    {
        internal int SelectedDurationMinutes()
        {
            var task = SelectedMappedTask();
            RequireDurationTarget(task);
            return MppDurationProjection.ReadMinutes(task.Duration).Value;
        }

        internal MppDurationProjection CaptureDurationSource(int uid)
        {
            RequireActive();
            RequireDurationTarget(ReadMappedTask(uid));
            var projection = new MppDurationProjection(project, taskIds, uid);
            projection.ProtectedFingerprint = CaptureDurationProtection(projection);
            return projection;
        }

        internal void SetNativeDuration(int uid, int minutes)
        {
            RequireActive();
            var task = ReadMappedTask(uid);
            RequireDurationTarget(task);
            if (minutes <= 0 || MppDurationProjection.ReadMinutes(task.Duration) == minutes)
                throw new InvalidOperationException("Укажите новую длительность задачи в минутах.");
            try { task.Duration = minutes; }
            catch (COMException error)
            {
                throw new InvalidDataException("Project отклонил запись длительности выбранной задачи.", error);
            }
            if (MppDurationProjection.ReadMinutes(task.Duration) != minutes)
                throw new InvalidDataException("Project не записал выбранную длительность.");
        }

        internal (string Start, string Finish, DurationScheduleChange[] Changes) VerifyDurationResult(
            MppDurationProjection before, int expectedMinutes, DurationOptions options)
        {
            RequireActive();
            if (CaptureDurationProtection(before) != before.ProtectedFingerprint)
                throw new InvalidDataException("При изменении длительности Project изменил защищённые данные графика.");
            return before.Changes(project, taskIds, expectedMinutes, options);
        }

        private void RequireDurationTarget(MSP.Task task)
        {
            if (!protectSchedule || !project.ScheduleFromStart || Flag(task.Summary) || Flag(task.Milestone) ||
                Flag(task.ExternalTask) || !Flag(task.Active) || task.Assignments.Count != 0 ||
                !(task.Start is DateTime) || !(task.Finish is DateTime) || MppDurationProjection.ReadMinutes(task.Duration) == null)
                throw new InvalidOperationException("Для изменения длительности выберите запланированную задачу без назначений.");
        }

        private string CaptureDurationProtection(MppDurationProjection projection)
        {
            VerifyProtectedFields();
            VerifyCalendar();
            return CaptureDraft(project, taskIds, TaskTypes, protectSchedule, duration: projection).Fingerprint;
        }
    }

    internal sealed class MppDurationProjection
    {
        private readonly int target;
        private readonly HashSet<int> affected;
        private readonly HashSet<int> summaries;
        private readonly Dictionary<int, DurationScheduleChange> original;

        internal MppDurationProjection(MSP.Project project, IReadOnlyDictionary<int, string> binding, int target)
        {
            this.target = target;
            var tasks = NativeTasks(project);
            affected = AffectedTasks(tasks, target);
            summaries = new HashSet<int>(tasks.Values.Where(task => affected.Contains(task.UniqueID) &&
                Equals(task.Summary, true) && !Equals(task.Manual, true)).Select(task => task.UniqueID));
            original = tasks.Values.ToDictionary(task => task.UniqueID, task => ReadSchedule(task, binding));
        }

        internal string ProtectedFingerprint { get; set; }

        internal bool IncludesDates(int uid) => affected.Contains(uid);
        internal bool IncludesSummary(int uid) => summaries.Contains(uid);
        internal bool IncludesDuration(int uid) => uid == target || IncludesSummary(uid);

        internal (string Start, string Finish, DurationScheduleChange[] Changes) Changes(
            MSP.Project project, IReadOnlyDictionary<int, string> binding, int minutes, DurationOptions options)
        {
            var tasks = NativeTasks(project);
            var start = ReadDate(project.ProjectStart);
            var finish = ReadDate(project.ProjectFinish);
            if (start == null || finish == null || ReadMinutes(tasks[target].Duration) != minutes)
                throw new InvalidDataException("Project не подтвердил рассчитанные даты и длительность.");
            var editableStart = new HashSet<string>(options.EditableStartTaskIds, StringComparer.Ordinal);
            var editableFinish = new HashSet<string>(options.EditableFinishTaskIds, StringComparer.Ordinal);
            var changes = new List<DurationScheduleChange>();
            foreach (var task in tasks.Values.OrderBy(task => task.ID))
            {
                var prior = original[task.UniqueID];
                var current = ReadSchedule(task, binding);
                var startMoved = current.Start != prior.Start;
                var finishMoved = current.Finish != prior.Finish;
                var durationChanged = current.DurationMinutes != prior.DurationMinutes;
                var percentChanged = current.PercentComplete != prior.PercentComplete;
                if ((startMoved && !editableStart.Contains(current.TaskId)) ||
                    (finishMoved && !editableFinish.Contains(current.TaskId)))
                    throw new InvalidOperationException("Отсутствует право менять рассчитанные даты одной из задач.");
                if ((startMoved || finishMoved || durationChanged) && task.Assignments.Count != 0)
                    throw new InvalidDataException("Изменение длительности затронуло расписание назначения.");
                if (startMoved || finishMoved || durationChanged || percentChanged || current.Critical != prior.Critical ||
                    current.TotalSlackMinutes != prior.TotalSlackMinutes || current.FreeSlackMinutes != prior.FreeSlackMinutes)
                    changes.Add(current);
            }
            return (start, finish, changes.ToArray());
        }

        private static Dictionary<int, MSP.Task> NativeTasks(MSP.Project project) =>
            project.Tasks.Cast<MSP.Task>().Where(task => task != null).ToDictionary(task => task.UniqueID);

        private static HashSet<int> AffectedTasks(Dictionary<int, MSP.Task> tasks, int target)
        {
            var affected = new HashSet<int> { target };
            var queue = new Queue<int>();
            queue.Enqueue(target);
            while (queue.Count > 0)
            {
                var uid = queue.Dequeue();
                var task = tasks[uid];
                var successors = task.TaskDependencies.Cast<MSP.TaskDependency>()
                    .Where(link => link.From.UniqueID == uid).Select(link => link.To.UniqueID);
                foreach (var next in successors)
                    if (affected.Add(next))
                        queue.Enqueue(next);
                if (task.OutlineLevel > 1 && affected.Add(task.OutlineParent.UniqueID))
                    queue.Enqueue(task.OutlineParent.UniqueID);
            }
            return affected;
        }

        internal static DurationScheduleChange ReadSchedule(MSP.Task task, IReadOnlyDictionary<int, string> binding) =>
            new DurationScheduleChange
            {
                TaskId = binding[task.UniqueID], Start = ReadDate(task.Start), Finish = ReadDate(task.Finish),
                DurationMinutes = ReadMinutes(task.Duration), Critical = task.Critical is bool critical ? critical : (bool?)null,
                TotalSlackMinutes = ReadMinutes(task.TotalSlack), FreeSlackMinutes = ReadMinutes(task.FreeSlack),
                PercentComplete = ReadMinutes(task.PercentComplete),
            };

        internal static string ReadDate(object value) =>
            value is DateTime date ? date.ToString("s", CultureInfo.InvariantCulture) : null;

        internal static int? ReadMinutes(object value)
        {
            if (value == null || !decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Number,
                CultureInfo.InvariantCulture, out var number))
                return null;
            if (number != decimal.Truncate(number) || number < int.MinValue || number > int.MaxValue)
                throw new InvalidDataException("Project вернул значение, которое нельзя сохранить в целых минутах.");
            return (int)number;
        }
    }
}
