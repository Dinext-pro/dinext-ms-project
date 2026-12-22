namespace Dinext.Project.DesktopProbe;

internal sealed record F14TaskSpec(string Name, int Level, int Type, bool Manual, int DurationMinutes,
    bool Summary = false, bool Milestone = false);
internal sealed record F14LinkSpec(string From, string To, int Type, int LagMinutes);
internal static class F14Probe
{
    public const string Fixture = "F14-synthetic-v1";
    public const string Predecessor = "Монтаж";
    public const string Successor = "Проверка";
    public const string Milestone = "Приёмка";
    public const string WorkTask = "Трудоёмкость";
    public const string ConstrainedTask = "Увязка";
    public const string ResourceName = "Ресурс F14";
    public const string ResourceCalendar = "Календарь F14";
    public const string ProjectCalendarRole = "project";
    public const int StartNoEarlierThan = 4;
    public const int FixedWork = 2;
    public const int WorkingMinutes = 3;
    public static readonly DateTime StatusDate = new(2027, 3, 9, 18, 0, 0);
    public static readonly DateTime ConstraintDate = new(2027, 3, 10, 9, 0, 0);
    public static readonly DateTime Deadline = new(2027, 3, 12, 18, 0, 0);
    public static readonly DateTime Holiday = new(2027, 3, 8);
    public static readonly DateTime ManualStart = new(2027, 3, 11, 9, 0, 0);
    private const int FixedUnits = 0;
    private const int FixedDuration = 1;

    public static IReadOnlyList<F14TaskSpec> Tasks { get; } =
    [
        new("Этап", 1, FixedUnits, false, 0, Summary: true),
        new("Операции", 2, FixedUnits, false, 0, Summary: true),
        new(Predecessor, 3, FixedUnits, false, ScheduleProbe.InitialDuration),
        new(Successor, 3, FixedDuration, false, ScheduleProbe.InitialDuration),
        new(Milestone, 3, FixedUnits, false, 0, Milestone: true),
        new(WorkTask, 3, FixedWork, false, 480),
        new(ConstrainedTask, 3, FixedDuration, false, 240),
        new("Отсечка", 3, FixedDuration, false, 60),
        new("Ручные единицы", 3, FixedUnits, true, 120),
        new("Ручная длительность", 3, FixedDuration, true, 120),
        new("Ручная работа", 3, FixedWork, true, 120),
    ];

    public static IReadOnlyList<F14LinkSpec> Links { get; } =
    [
        new(Predecessor, Successor, 1, 120),
        new(Successor, Milestone, 1, 0),
        new(Predecessor, ConstrainedTask, 3, -120),
        new(WorkTask, ConstrainedTask, 0, 60),
        new(ConstrainedTask, "Отсечка", 2, -60),
    ];

    public static void CheckControl(DateTime successorStart, int predecessorMinutes, bool afterEdit)
    {
        var expectedStart = new DateTime(2027, 3, afterEdit ? 10 : 9, 11, 0, 0);
        var expectedMinutes = afterEdit ? ScheduleProbe.EditedDuration : ScheduleProbe.InitialDuration;
        if (successorStart != expectedStart || predecessorMinutes != expectedMinutes)
        {
            throw new InvalidDataException($"F14 control expected {expectedStart:s} and {expectedMinutes} minutes. " +
                $"Project returned {successorStart:s} and {predecessorMinutes} minutes.");
        }
    }

    public static void CheckFixture(DesktopSchedule snapshot)
    {
        if (snapshot.StatusDate != StatusDate || snapshot.Tasks.Length != Tasks.Count ||
            snapshot.Tasks.Select(task => task.UniqueId).Distinct().Count() != Tasks.Count ||
            snapshot.Tasks.Any(task => task.UniqueId <= 0))
        {
            throw new InvalidDataException("F14 task identity or project status date changed.");
        }

        foreach (var (spec, task) in Tasks.Zip(snapshot.Tasks))
        {
            if (task.Name != spec.Name || task.OutlineLevel != spec.Level || string.IsNullOrEmpty(task.Wbs) ||
                task.Manual != spec.Manual || task.Summary != spec.Summary || task.Milestone != spec.Milestone ||
                (!task.Summary && task.Type != spec.Type) ||
                task.Baseline.Start is null || task.Baseline.Finish is null ||
                (!task.Manual && (task.Schedule.Critical is null ||
                    task.Schedule.TotalSlackMinutes is null || task.Schedule.FreeSlackMinutes is null)))
            {
                throw new InvalidDataException($"F14 task structure or schedule fields changed for '{spec.Name}'.");
            }
        }

        var tasks = snapshot.Tasks.ToDictionary(task => task.Name);
        var expected = Links.Select(link =>
            (From: tasks[link.From].UniqueId, To: tasks[link.To].UniqueId, link.Type,
                LagMinutes: (double)link.LagMinutes, LagUnit: link.LagMinutes == 0 ? (int?)null : WorkingMinutes)).ToArray();
        var dependencies = snapshot.Dependencies
            .Select(link => (link.FromUniqueId, link.ToUniqueId, link.Type,
                link.LagMinutes, LagUnit: link.LagMinutes == 0 ? (int?)null : link.LagUnit))
            .ToHashSet();
        if (snapshot.Dependencies.Length != expected.Length || !dependencies.SetEquals(expected))
        {
            var planned = string.Join(", ", expected.Select(link =>
                $"{link.From}→{link.To} type={link.Type} lag={link.LagMinutes} min"));
            var observed = string.Join(", ", snapshot.Dependencies.Select(link =>
                $"{link.FromUniqueId}→{link.ToUniqueId} type={link.Type} lag={link.LagMinutes} unit={link.LagUnit}"));
            throw new InvalidDataException($"F14 expected {expected.Length} dependencies [{planned}]. " +
                $"Project returned {snapshot.Dependencies.Length} [{observed}].");
        }

        var marker = tasks[Milestone];
        if (marker.Schedule.DurationMinutes != 0 || marker.Schedule.Start is null || marker.Schedule.Start != marker.Schedule.Finish)
            throw new InvalidDataException("F14 milestone does not have one date and zero duration.");
        var constrained = tasks[ConstrainedTask].Constraint;
        if (constrained != new DesktopConstraint(StartNoEarlierThan, ConstraintDate, Deadline))
            throw new InvalidDataException("F14 constraint or deadline changed.");

        CheckResource(snapshot, tasks[WorkTask]);
    }

    private static void CheckResource(DesktopSchedule snapshot, DesktopTask work)
    {
        if (snapshot.Resources is not [{ Name: ResourceName, BaseCalendar: ResourceCalendar } resource] ||
            snapshot.Assignments is not [{ Units: 1.0, ActualWorkMinutes: > 0 } assignment] ||
            assignment.TaskUniqueId != work.UniqueId || assignment.ResourceUniqueId != resource.UniqueId ||
            assignment.WorkMinutes <= assignment.ActualWorkMinutes || work.EffortDriven != true ||
            work.Progress.PercentComplete is not (> 0 and < 100))
        {
            throw new InvalidDataException("F14 assignment, fixed work, progress or actual work changed.");
        }
        if (!snapshot.Exceptions.Any(exception => exception.Calendar == ProjectCalendarRole &&
                exception.Start.Date == Holiday && exception.Finish.Date == Holiday) ||
            !snapshot.Weekdays.Any(day => day is { Calendar: ResourceCalendar, Day: 6, Working: true,
                Start1: 540, Finish1: 780, Start2: null or 0, Finish2: null or 0 }))
        {
            throw new InvalidDataException("F14 holiday or shorter resource calendar day changed.");
        }
    }

    public static void RequireMatch(IEnumerable<DesktopDifference> differences, string phase)
    {
        if (differences.FirstOrDefault() is { } first)
            throw new InvalidDataException($"F14 {phase} {first.Field} expected {first.Expected.GetRawText()}. " +
                $"Project returned {first.Observed.GetRawText()}.");
    }

    public static void Compare(DesktopSchedule expected, DesktopSchedule actual, string phase) =>
        RequireMatch(DesktopSnapshotComparison.Find(expected, actual), phase);

    public static void CompareAfterControlEdit(DesktopSchedule initial, DesktopSchedule edited)
    {
        Compare(KeepInputs(initial), KeepInputs(edited), "Control edit");
    }

    private static DesktopSchedule KeepInputs(DesktopSchedule snapshot) => snapshot with
    {
        Tasks = snapshot.Tasks.Select(task => task with
        {
            Schedule = task.Schedule with
            {
                Start = task.Manual ? task.Schedule.Start : null,
                Finish = task.Manual ? task.Schedule.Finish : null,
                DurationMinutes = task.Summary || task.Name == Predecessor ? null : task.Schedule.DurationMinutes,
                Critical = null,
                TotalSlackMinutes = null,
                FreeSlackMinutes = null,
            },
            Progress = task.Summary ? new DesktopProgress(null, null, null, null) : task.Progress,
        }).ToArray(),
    };
}
