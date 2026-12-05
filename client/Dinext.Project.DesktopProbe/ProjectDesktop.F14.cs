using System.Runtime.InteropServices;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed record F14Observation(string NativeFormat, DesktopSchedule OnOpen, DesktopDifference[] OnOpenDifferences)
{
    public DesktopSchedule? Recalculated { get; init; }
    public DesktopDifference[]? RecalculatedDifferences { get; init; }
    public DesktopSchedule? AfterEdit { get; init; }
    public DesktopSchedule? Reopened { get; init; }
    public DesktopDifference[]? ReopenedDifferences { get; init; }
    public DesktopSchedule? ReopenedRecalculated { get; init; }
    public DesktopDifference[]? ReopenedRecalculatedDifferences { get; init; }
    public string? Failure { get; init; }
}

internal sealed partial class ProjectDesktop
{
    public DesktopSchedule CreateF14(string path)
    {
        var project = CreatePlan();
        Confirm(CallNamed(_application, "OptionsSchedule", [false, false, true, false, false],
            ["StartOnCurrentDate", "AutoLink", "AutoTrack", "NewTasksEstimated", "SetDefaults"]), "Set F14 scheduling options");
        Set(project, "StatusDate", F14Probe.StatusDate);
        var collection = Get(project, "Tasks");
        var tasks = new Dictionary<string, object>();
        foreach (var spec in F14Probe.Tasks)
        {
            var task = Call(collection, "Add", spec.Name)
                ?? throw new InvalidOperationException($"Project did not add F14 task '{spec.Name}'.");
            tasks.Add(spec.Name, task);
            Set(task, "OutlineLevel", (short)spec.Level);
            Set(task, "Manual", spec.Manual);
            if (spec.Summary)
                continue;
            Set(task, "Type", spec.Type);
            if (spec.Type != F14Probe.FixedWork)
                Set(task, "EffortDriven", false);
            if (spec.Manual)
                Set(task, "Start", F14Probe.ManualStart);
            Set(task, "Duration", spec.DurationMinutes);
            if (spec.Milestone)
                Set(task, "Milestone", true);
        }

        var constrained = tasks[F14Probe.ConstrainedTask];
        Set(constrained, "ConstraintType", F14Probe.StartNoEarlierThan);
        Set(constrained, "ConstraintDate", F14Probe.ConstraintDate);
        Set(constrained, "Deadline", F14Probe.Deadline);
        foreach (var link in F14Probe.Links)
        {
            // A numeric lag uses Project's default display unit, which can round a fraction of a day.
            var lag = (string?)Call(_application, "DurationFormat", Math.Abs(link.LagMinutes), F14Probe.WorkingMinutes)
                ?? throw new InvalidOperationException("Project did not format the F14 lag in working minutes.");
            if (link.LagMinutes < 0)
                lag = "-" + lag;
            Call(Get(tasks[link.To], "TaskDependencies"), "Add", tasks[link.From], link.Type, lag);
        }

        var work = tasks[F14Probe.WorkTask];
        AddF14Resource(project, work);
        Recalculate();
        Set(work, "ActualDuration", 120);
        Set(work, "ActualWork", 120);
        Recalculate();
        Confirm(Call(_application, "BaselineSave", true, 0, 0, false, false, false), "Save F14 baseline");
        SaveNative(path);

        var snapshot = ReadF14(project);
        F14Probe.CheckFixture(snapshot);
        CheckF14Control(snapshot, afterEdit: false);
        return snapshot;
    }

    private void AddF14Resource(object project, object task)
    {
        var projectCalendar = Get(project, "Calendar");
        Confirm(Call(_application, "BaseCalendarCreate", F14Probe.ResourceCalendar, Get(projectCalendar, "Name")),
            "Create F14 resource calendar");
        var calendar = Get(Get(project, "BaseCalendars"), "Item", F14Probe.ResourceCalendar);
        var friday = Get(Get(calendar, "WeekDays"), "Item", 6);
        for (var shift = 2; shift <= 5; shift++)
            Call(Get(friday, $"Shift{shift}"), "Clear");

        var resource = Call(Get(project, "Resources"), "Add", F14Probe.ResourceName)
            ?? throw new InvalidOperationException("Project did not add the F14 resource.");
        Set(resource, "BaseCalendar", F14Probe.ResourceCalendar);
        Set(task, "Calendar", F14Probe.ResourceCalendar);
        Call(Get(task, "Assignments"), "Add", Get(task, "ID"), Get(resource, "ID"), 1.0);
    }

    public F14Observation VerifyF14(string copyPath, DesktopSchedule written)
    {
        F14Probe.CheckFixture(written);
        CheckF14Control(written, afterEdit: false);
        var calculationMode = Get(_application, "Calculation");
        Set(_application, "Calculation", ManualCalculation);
        try
        {
            var nativeFormat = OpenF14Copy(copyPath);
            var project = Get(_application, "ActiveProject");
            var onOpen = ReadF14(project);
            var observation = new F14Observation(nativeFormat, onOpen, DesktopSnapshotComparison.Find(written, onOpen));
            try
            {
                Recalculate();
                var recalculated = ReadF14(project);
                var recalculatedDifferences = DesktopSnapshotComparison.Find(written, recalculated);
                observation = observation with { Recalculated = recalculated, RecalculatedDifferences = recalculatedDifferences };
                F14Probe.RequireMatch(observation.OnOpenDifferences.Where(difference => !difference.DerivedBeforeCalculation),
                    "before calculation");
                F14Probe.RequireMatch(recalculatedDifferences, "after calculation");
                CheckF14Control(recalculated, afterEdit: false);

                var predecessor = CollectionItems(Get(project, "Tasks"))
                    .Single(task => (string)Get(task, "Name") == F14Probe.Predecessor);
                Set(predecessor, "Duration", ScheduleProbe.EditedDuration);
                Recalculate();
                var edited = ReadF14(project);
                observation = observation with { AfterEdit = edited };
                CheckF14Control(edited, afterEdit: true);
                F14Probe.CompareAfterControlEdit(recalculated, edited);
                Confirm(Call(_application, "FileSave"), "Save edited F14");
                Close();

                OpenF14Copy(copyPath);
                project = Get(_application, "ActiveProject");
                var reopened = ReadF14(project);
                var reopenDifferences = DesktopSnapshotComparison.Find(edited, reopened);
                observation = observation with { Reopened = reopened, ReopenedDifferences = reopenDifferences };
                Recalculate();
                var reopenedRecalculated = ReadF14(project);
                var reopenedRecalculatedDifferences = DesktopSnapshotComparison.Find(edited, reopenedRecalculated);
                observation = observation with
                {
                    ReopenedRecalculated = reopenedRecalculated,
                    ReopenedRecalculatedDifferences = reopenedRecalculatedDifferences,
                };
                F14Probe.RequireMatch(reopenDifferences.Where(difference => !difference.DerivedBeforeCalculation),
                    "after reopening before calculation");
                F14Probe.RequireMatch(reopenedRecalculatedDifferences, "after reopening and calculating");
                CheckF14Control(reopenedRecalculated, afterEdit: true);
                Close();
                return observation;
            }
            catch (Exception error) when (error is InvalidDataException or COMException or InvalidOperationException)
            {
                return observation with { Failure = error.Message };
            }
        }
        finally
        {
            Set(_application, "Calculation", calculationMode);
        }
    }

    private string OpenF14Copy(string copyPath)
    {
        Confirm(CallNamed(_application, "FileOpenEx", [copyPath, false, true, true],
            ["Name", "ReadOnly", "NoAuto", "DoNotLoadFromEnterprise"]), "Open F14");
        return ScheduleProbe.ReadNativeFormat(_application, copyPath);
    }

    private static void CheckF14Control(DesktopSchedule snapshot, bool afterEdit)
    {
        var before = snapshot.Tasks.Single(task => task.Name == F14Probe.Predecessor);
        var after = snapshot.Tasks.Single(task => task.Name == F14Probe.Successor);
        F14Probe.CheckControl(
            after.Schedule.Start ?? throw new InvalidDataException("F14 successor has no start date."),
            before.Schedule.DurationMinutes ?? throw new InvalidDataException("F14 predecessor has no duration."),
            afterEdit);
    }

    private static DesktopSchedule ReadF14(object project)
    {
        var tasks = CollectionItems(Get(project, "Tasks")).ToArray();
        var resources = CollectionItems(Get(project, "Resources")).ToArray();
        var projectCalendar = Get(project, "Calendar");
        var resourceCalendar = Get(Get(project, "BaseCalendars"), "Item", F14Probe.ResourceCalendar);
        var schedule = ReadSchedule(project, tasks, resources,
            [(F14Probe.ProjectCalendarRole, projectCalendar), (F14Probe.ResourceCalendar, resourceCalendar)]);
        return schedule with
        {
            Tasks = schedule.Tasks.Select(task => task with
                { Calendar = task.Calendar == F14Probe.ResourceCalendar ? task.Calendar : null }).ToArray(),
        };
    }
}
