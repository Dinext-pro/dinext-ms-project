using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dinext.Project.DesktopProbe;

internal sealed record MppPreviewIssue(string Code, int? TaskUniqueId = null, int? ResourceUniqueId = null,
    int? AssignmentUniqueId = null, string? Calendar = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MppCalendarExceptionEvidence? CalendarException = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field = null);
internal sealed record MppCalendarExceptionEvidence(int Index, int Type, int Occurrences, bool IsSingleDay,
    int WorkingShiftCount, int IncompleteShiftCount, int? Period = null, int? CalendarDayCount = null);
internal sealed record MppScheduleDifference(int TaskUniqueId, string Field, JsonElement Saved, JsonElement Recalculated,
    double? MinutesDelta, bool RequiresReview);
internal sealed record MppTaskPosition(int TaskUniqueId, int RowId, int? ParentUniqueId);
internal sealed record MppSourceSnapshot(string Title, DateTime? ProjectStart, DateTime? ProjectFinish, bool ScheduleFromStart,
    string ProjectCalendar, DesktopSchedule Model, MppTaskPosition[] Positions);
internal sealed record MppTaskText(string Column, IReadOnlyDictionary<int, string> OnOpen,
    IReadOnlyDictionary<int, string> Recalculated);
internal sealed record MppExtraction(string NativeFormat, MppSourceSnapshot OnOpen, MppSourceSnapshot? Recalculated,
    MppPreviewIssue[] Issues, MppScheduleDifference[] ScheduleDifferences, string? Failure = null, string? HResult = null,
    MppTaskText? TaskText = null, string? ReturnReference = null);

internal static class MppPreview
{
    private const int WorkingMinutes = 3;
    private const int ElapsedMinutes = 4;
    internal const int WorkingDays = 7;
    private const int DailyException = 1;
    private static readonly DesktopTaskSchedule EmptyTaskSchedule = new(null, null, null, null, null, null);

    public static string? NormalizeTaskCalendar(string? raw, IReadOnlySet<string> baseCalendarNames)
    {
        if (string.IsNullOrEmpty(raw) || (raw is "None" or "Нет" && !baseCalendarNames.Contains(raw)))
            return null;
        return raw;
    }

    public static IEnumerable<MppPreviewIssue> CheckManualScheduleText(DraftTaskFields fields, bool? startValid,
        bool? finishValid, bool? durationValid)
    {
        // Project exposes fallback dates even when it has not validated the displayed manual text.
        var values = new[] { (Field: "start", Text: fields.StartText, Valid: startValid),
            (Field: "finish", Text: fields.FinishText, Valid: finishValid),
            (Field: "durationMinutes", Text: fields.DurationText, Valid: durationValid) };
        return values.Where(value => value.Valid is not true && !string.IsNullOrWhiteSpace(value.Text))
            .Select(value => new MppPreviewIssue("unsupported_manual_schedule_text", TaskUniqueId: fields.UniqueId, Field: value.Field));
    }

    public static MppPreviewIssue? CheckCalendarException(DesktopCalendarException exception, int index)
    {
        if (IsSupportedCalendarException(exception))
            return null;

        var daySpan = (exception.Finish.Date - exception.Start.Date).Days;
        var shifts = exception.Shifts ?? [];
        var workingShifts = shifts.Count(shift => shift.StartMinute.HasValue && shift.FinishMinute.HasValue);
        var evidence = new MppCalendarExceptionEvidence(index, exception.Type ?? 0, exception.Occurrences ?? 0,
            daySpan == 0, workingShifts, shifts.Length - workingShifts, exception.Period, daySpan + 1);
        return new("unsupported_calendar_exception", Calendar: exception.Calendar, CalendarException: evidence);
    }

    public static bool IsSupportedCalendarException(DesktopCalendarException exception)
    {
        if (exception is not { Type: DailyException, Shifts: { Length: <= 5 } shifts,
            Occurrences: >= 1 and var occurrences, Period: >= 0 and var period })
        {
            return false;
        }

        var daySpan = (exception.Finish.Date - exception.Start.Date).Days;
        // Project 2019 records zero when a daily exception uses the default one-day interval.
        var daysBetweenOccurrences = Math.Max(1, period);
        if (daySpan != (long)(occurrences - 1) * daysBetweenOccurrences || (daySpan != 0 && shifts.Length != 0))
            return false;

        var previousFinish = 0;
        foreach (var shift in shifts)
        {
            if (shift.StartMinute is not int start || shift.FinishMinute is not int finish ||
                start < previousFinish || finish <= start || finish > 24 * 60)
            {
                return false;
            }
            previousFinish = finish;
        }
        return true;
    }

    public static MppScheduleDifference[] CompareSchedules(DesktopSchedule saved, DesktopSchedule recalculated)
    {
        var before = saved.Tasks.ToLookup(task => task.UniqueId);
        var after = recalculated.Tasks.ToLookup(task => task.UniqueId);
        var changes = new List<MppScheduleDifference>();
        foreach (var id in before.Select(group => group.Key).Union(after.Select(group => group.Key)).Order())
        {
            var oldCount = before[id].Count();
            var newCount = after[id].Count();
            if (oldCount != 1 || newCount != 1)
            {
                changes.Add(new(id, "task", JsonSerializer.SerializeToElement(oldCount),
                    JsonSerializer.SerializeToElement(newCount), null, true));
                continue;
            }

            var oldTask = before[id].Single();
            var newTask = after[id].Single();
            var oldValues = oldTask.Schedule;
            var newValues = newTask.Schedule;
            AddChange(changes, id, "start", oldValues.Start, newValues.Start, (newValues.Start - oldValues.Start)?.TotalMinutes, true);
            AddChange(changes, id, "finish", oldValues.Finish, newValues.Finish, (newValues.Finish - oldValues.Finish)?.TotalMinutes, true);
            AddChange(changes, id, "durationMinutes", oldValues.DurationMinutes, newValues.DurationMinutes,
                newValues.DurationMinutes - oldValues.DurationMinutes, true);
            AddChange(changes, id, "critical", oldValues.Critical, newValues.Critical, null, false);
            AddChange(changes, id, "totalSlackMinutes", oldValues.TotalSlackMinutes, newValues.TotalSlackMinutes,
                newValues.TotalSlackMinutes - oldValues.TotalSlackMinutes, false);
            AddChange(changes, id, "freeSlackMinutes", oldValues.FreeSlackMinutes, newValues.FreeSlackMinutes,
                newValues.FreeSlackMinutes - oldValues.FreeSlackMinutes, false);
            if (oldTask.Progress.ActualDates is { } oldActual && newTask.Progress.ActualDates is { } newActual)
            {
                AddChange(changes, id, "actualStart", oldActual.Start, newActual.Start,
                    (newActual.Start - oldActual.Start)?.TotalMinutes, true);
                AddChange(changes, id, "actualFinish", oldActual.Finish, newActual.Finish,
                    (newActual.Finish - oldActual.Finish)?.TotalMinutes, true);
            }
        }
        return changes.ToArray();
    }

    private static void AddChange<T>(List<MppScheduleDifference> changes, int uid, string field, T oldValue, T newValue,
        double? minutesDelta, bool requiresReview)
    {
        if (!EqualityComparer<T>.Default.Equals(oldValue, newValue))
        {
            changes.Add(new(uid, field, JsonSerializer.SerializeToElement(oldValue),
                JsonSerializer.SerializeToElement(newValue), minutesDelta, requiresReview));
        }
    }

    public static IEnumerable<MppPreviewIssue> CheckRecalculatedInputs(MppSourceSnapshot saved, MppSourceSnapshot recalculated)
    {
        var original = saved.Model;
        var calculated = recalculated.Model;
        if (saved.ProjectStart != recalculated.ProjectStart || original.StatusDate != calculated.StatusDate ||
            saved.ScheduleFromStart != recalculated.ScheduleFromStart || saved.ProjectCalendar != recalculated.ProjectCalendar)
        {
            yield return new("recalculation_changed_project_settings");
        }

        var originalTasks = original.Tasks.Select(TaskInputs).ToHashSet();
        var calculatedTasks = calculated.Tasks.Select(TaskInputs);
        if (!originalTasks.SetEquals(calculatedTasks) || !saved.Positions.ToHashSet().SetEquals(recalculated.Positions))
            yield return new("recalculation_changed_task_inputs");
        if (!original.Dependencies.ToHashSet().SetEquals(calculated.Dependencies))
            yield return new("recalculation_changed_dependencies");
        if (!original.Assignments.ToHashSet().SetEquals(calculated.Assignments))
            yield return new("recalculation_changed_assignments");
        if (!original.Resources.ToHashSet().SetEquals(calculated.Resources))
            yield return new("recalculation_changed_resources");
        if (!original.Weekdays.ToHashSet().SetEquals(calculated.Weekdays) ||
            !original.Exceptions.ToHashSet().SetEquals(calculated.Exceptions))
        {
            yield return new("recalculation_changed_calendars");
        }

        static DesktopTask TaskInputs(DesktopTask task) => task with
        {
            Schedule = EmptyTaskSchedule,
            Progress = task.Progress with { ActualDates = null },
        };
    }

    internal static bool IsUnscheduledRoot(DesktopTask task) =>
        task is
        {
            OutlineLevel: 1, Manual: true, Summary: false, Milestone: false, Calendar: null,
            Baseline: { Start: null, Finish: null, WorkMinutes: null or 0 },
            Progress: { WorkMinutes: null or 0, ActualWorkMinutes: null or 0, PercentComplete: 0, PercentWorkComplete: 0,
                ActualDates: null or { Start: null, Finish: null } },
            Constraint: { Type: 0, Date: null, Deadline: null },
        } && task.Schedule == EmptyTaskSchedule;

    public static IReadOnlyList<MppPreviewIssue> CheckStructure(DesktopSchedule model, bool allowUnscheduledRoots = false)
    {
        var issues = new List<MppPreviewIssue>();
        if (model.Tasks.Length == 0)
            issues.Add(new("empty_plan"));

        var relatedTasks = allowUnscheduledRoots && model.Tasks.Any(HasSchedule)
            ? model.Dependencies.Select(link => link.FromUniqueId).Concat(model.Dependencies.Select(link => link.ToUniqueId))
                .Concat(model.Assignments.Select(assignment => assignment.TaskUniqueId)).ToHashSet()
            : null;
        var tasks = new HashSet<int>();
        var resources = new HashSet<int>();
        var calendars = model.Weekdays.Select(day => day.Calendar).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var task in model.Tasks)
        {
            if (task.UniqueId <= 0)
                issues.Add(new("invalid_task_uid", TaskUniqueId: task.UniqueId));
            if (!tasks.Add(task.UniqueId))
                issues.Add(new("duplicate_task_uid", TaskUniqueId: task.UniqueId));
            if (string.IsNullOrWhiteSpace(task.Name) || task.OutlineLevel < 1 || string.IsNullOrWhiteSpace(task.Wbs))
                issues.Add(new("incomplete_task_identity", TaskUniqueId: task.UniqueId));
            if (task.Calendar is { } calendar && !calendars.Contains(calendar))
                issues.Add(new("unresolved_task_calendar", TaskUniqueId: task.UniqueId, Calendar: calendar));
            if (!task.Summary && task.Type is not (0 or 1 or 2))
                issues.Add(new("unsupported_task_type", TaskUniqueId: task.UniqueId));
            if (!HasSchedule(task) &&
                !(IsUnscheduledRoot(task) && relatedTasks?.Contains(task.UniqueId) is false))
                issues.Add(new("incomplete_task_schedule", TaskUniqueId: task.UniqueId));
        }
        foreach (var resource in model.Resources)
        {
            if (resource.UniqueId <= 0 || !resources.Add(resource.UniqueId))
                issues.Add(new("invalid_resource_uid", ResourceUniqueId: resource.UniqueId));
            if (!calendars.Contains(resource.BaseCalendar))
                issues.Add(new("unresolved_resource_calendar", ResourceUniqueId: resource.UniqueId, Calendar: resource.BaseCalendar));
        }

        foreach (var link in model.Dependencies)
        {
            if (!tasks.Contains(link.FromUniqueId))
                issues.Add(new("unresolved_dependency", TaskUniqueId: link.FromUniqueId));
            if (!tasks.Contains(link.ToUniqueId))
                issues.Add(new("unresolved_dependency", TaskUniqueId: link.ToUniqueId));
            if (link.FromUniqueId == link.ToUniqueId || link.Type is < 0 or > 3)
                issues.Add(new("unsupported_dependency", TaskUniqueId: link.ToUniqueId));
            if ((link.LagUnit is not (WorkingMinutes or ElapsedMinutes or WorkingDays) &&
                    (link.LagMinutes != 0 || link.LagUnit is not (5 or 9 or 11))) ||
                link.LagMinutes is < int.MinValue or > int.MaxValue ||
                !double.IsFinite(link.LagMinutes) || link.LagMinutes != Math.Truncate(link.LagMinutes))
            {
                issues.Add(new("unsupported_lag_unit", TaskUniqueId: link.ToUniqueId));
            }
        }

        var assignments = new HashSet<int>();
        foreach (var assignment in model.Assignments)
        {
            if (assignment.UniqueId <= 0 || !assignments.Add(assignment.UniqueId))
                issues.Add(new("invalid_assignment_uid", AssignmentUniqueId: assignment.UniqueId));
            if (!tasks.Contains(assignment.TaskUniqueId))
                issues.Add(new("unresolved_assignment_task", TaskUniqueId: assignment.TaskUniqueId, AssignmentUniqueId: assignment.UniqueId));
            if (!resources.Contains(assignment.ResourceUniqueId))
            {
                issues.Add(new("unresolved_assignment_resource", ResourceUniqueId: assignment.ResourceUniqueId,
                    AssignmentUniqueId: assignment.UniqueId));
            }
        }
        return issues;

        static bool HasSchedule(DesktopTask task) =>
            task.Schedule is { Start: not null, Finish: not null, DurationMinutes: >= 0 };
    }
}
