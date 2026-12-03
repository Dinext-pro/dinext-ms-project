namespace Dinext.Project.DesktopProbe;

internal sealed record DesktopTaskSchedule(DateTime? Start, DateTime? Finish, int? DurationMinutes, bool? Critical,
    int? TotalSlackMinutes, int? FreeSlackMinutes);
internal sealed record DesktopBaseline(DateTime? Start, DateTime? Finish, int? WorkMinutes);
internal sealed record DesktopProgress(int? WorkMinutes, int? ActualWorkMinutes, int? PercentComplete, int? PercentWorkComplete);
internal sealed record DesktopConstraint(int? Type, DateTime? Date, DateTime? Deadline);
internal sealed record DesktopTask(int UniqueId, string Name, string Wbs, int OutlineLevel, bool Manual, bool Summary,
    bool Milestone, int? Type, bool? EffortDriven, string? Calendar, DesktopTaskSchedule Schedule, DesktopBaseline Baseline,
    DesktopProgress Progress, DesktopConstraint Constraint);
internal sealed record DesktopDependency(int FromUniqueId, int ToUniqueId, int Type, double LagMinutes, int LagUnit);
internal sealed record DesktopAssignment(int UniqueId, int TaskUniqueId, int ResourceUniqueId, double Units,
    int WorkMinutes, int ActualWorkMinutes);
internal sealed record DesktopResource(int UniqueId, string Name, string BaseCalendar);
internal sealed record DesktopWeekday(string Calendar, int Day, bool Working, int? Start1, int? Finish1, int? Start2, int? Finish2);
internal sealed record DesktopCalendarException(string Calendar, string Name, DateTime Start, DateTime Finish);
internal sealed record DesktopSchedule(DateTime? StatusDate, DesktopTask[] Tasks, DesktopDependency[] Dependencies,
    DesktopAssignment[] Assignments, DesktopResource[] Resources, DesktopWeekday[] Weekdays, DesktopCalendarException[] Exceptions);
