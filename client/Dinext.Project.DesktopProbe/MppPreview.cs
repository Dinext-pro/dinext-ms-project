using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dinext.Project.DesktopProbe;

internal sealed record MppPreviewIssue(string Code, int? TaskUniqueId = null, int? ResourceUniqueId = null,
    int? AssignmentUniqueId = null, string? Calendar = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MppCalendarExceptionEvidence? CalendarException = null);
internal sealed record MppCalendarExceptionEvidence(int Index, int Type, int Occurrences, bool IsSingleDay,
    int WorkingShiftCount, int IncompleteShiftCount);
internal sealed record MppScheduleDifference(int TaskUniqueId, string Field, JsonElement Saved, JsonElement Recalculated,
    double? MinutesDelta, bool RequiresReview);
internal sealed record MppTaskPosition(int TaskUniqueId, int RowId, int? ParentUniqueId);
internal sealed record MppSourceSnapshot(string Title, DateTime? ProjectStart, DateTime? ProjectFinish, bool ScheduleFromStart,
    string ProjectCalendar, DesktopSchedule Model, MppTaskPosition[] Positions);
internal sealed record MppExtraction(string NativeFormat, MppSourceSnapshot OnOpen, MppSourceSnapshot? Recalculated,
    MppPreviewIssue[] Issues, MppScheduleDifference[] ScheduleDifferences, string? Failure = null, string? HResult = null);

internal static class MppPreview
{
    private const int WorkingMinutes = 3;
    private static readonly DesktopTaskSchedule EmptyTaskSchedule = new(null, null, null, null, null, null);

    public static string? NormalizeTaskCalendar(string? raw, IReadOnlySet<string> baseCalendarNames)
    {
        if (string.IsNullOrEmpty(raw) || (raw is "None" or "Нет" && !baseCalendarNames.Contains(raw)))
            return null;
        return raw;
    }

    public static MppPreviewIssue? CheckCalendarException(string calendar, MppCalendarExceptionEvidence evidence)
    {
        if (evidence is { Occurrences: 1, IsSingleDay: true, WorkingShiftCount: 0, IncompleteShiftCount: 0 })
            return null;
        return new("unsupported_calendar_exception", Calendar: calendar, CalendarException: evidence);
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

            var oldValues = before[id].Single().Schedule;
            var newValues = after[id].Single().Schedule;
            AddChange(changes, id, "start", oldValues.Start, newValues.Start, (newValues.Start - oldValues.Start)?.TotalMinutes, true);
            AddChange(changes, id, "finish", oldValues.Finish, newValues.Finish, (newValues.Finish - oldValues.Finish)?.TotalMinutes, true);
            AddChange(changes, id, "durationMinutes", oldValues.DurationMinutes, newValues.DurationMinutes,
                newValues.DurationMinutes - oldValues.DurationMinutes, true);
            AddChange(changes, id, "critical", oldValues.Critical, newValues.Critical, null, false);
            AddChange(changes, id, "totalSlackMinutes", oldValues.TotalSlackMinutes, newValues.TotalSlackMinutes,
                newValues.TotalSlackMinutes - oldValues.TotalSlackMinutes, false);
            AddChange(changes, id, "freeSlackMinutes", oldValues.FreeSlackMinutes, newValues.FreeSlackMinutes,
                newValues.FreeSlackMinutes - oldValues.FreeSlackMinutes, false);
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

        var originalTasks = original.Tasks.Select(task => task with { Schedule = EmptyTaskSchedule }).ToHashSet();
        var calculatedTasks = calculated.Tasks.Select(task => task with { Schedule = EmptyTaskSchedule });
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
    }

    public static IReadOnlyList<MppPreviewIssue> CheckStructure(DesktopSchedule model)
    {
        var issues = new List<MppPreviewIssue>();
        if (model.Tasks.Length == 0)
            issues.Add(new("empty_plan"));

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
            if (task.Schedule is { Start: null } or { Finish: null } or { DurationMinutes: null or < 0 })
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
            // Numeric COM lag values can be rounded when the source stores fractions of a different unit.
            if ((link.LagUnit != WorkingMinutes && (link.LagMinutes != 0 || link.LagUnit is not (5 or 7 or 9 or 11))) ||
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
    }
}
