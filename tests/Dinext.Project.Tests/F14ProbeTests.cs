using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class F14ProbeTests
{
    [Theory]
    [InlineData(false, 9, 480)]
    [InlineData(true, 10, 960)]
    public void ControlEditRespectsBothHolidayAndWorkingLag(bool edited, int day, int minutes)
    {
        F14Probe.CheckControl(new DateTime(2027, 3, day, 11, 0, 0), minutes, edited);
    }

    [Theory]
    [InlineData(10, 0, 960)]
    [InlineData(11, 1, 960)]
    [InlineData(11, 0, 480)]
    public void WrongTimeOrUnpersistedDurationFailsTheEditedControl(int hour, int minute, int minutes)
    {
        Assert.Throws<InvalidDataException>(() =>
            F14Probe.CheckControl(new DateTime(2027, 3, 10, hour, minute, 0), minutes, afterEdit: true));
    }

    [Fact]
    public void RecalculationChangesAreComparedToTheStoredSnapshot()
    {
        var original = Snapshot();
        var changed = original with { Tasks = [original.Tasks[0] with {
            Schedule = original.Tasks[0].Schedule with { FreeSlackMinutes = 1 }
        }] };

        F14Probe.Compare(original, Snapshot(), "Open");
        Assert.Contains("Tasks[0].Schedule.FreeSlackMinutes", Assert.Throws<InvalidDataException>(() =>
            F14Probe.Compare(original, changed, "Recalculate")).Message);
    }

    [Fact]
    public void OnOpenReportIdentifiesSlackAsDerivedAndKeepsStoredDatesSubjectToComparison()
    {
        var original = Snapshot();
        var task = original.Tasks[0];
        var opened = original with { Tasks = [task with
        {
            Schedule = task.Schedule with { Start = task.Schedule.Start?.AddMinutes(1), TotalSlackMinutes = 480 },
        }] };

        var differences = DesktopSnapshotComparison.Find(original, opened);
        var slack = Assert.Single(differences, difference => difference.DerivedBeforeCalculation);
        Assert.Equal("Tasks[0].Schedule.TotalSlackMinutes", slack.Field);
        Assert.Equal(0, slack.Expected.GetInt32());
        Assert.Equal(480, slack.Observed.GetInt32());
        Assert.Contains("Tasks[0].Schedule.Start", Assert.Throws<InvalidDataException>(() =>
            F14Probe.RequireMatch(differences.Where(difference => !difference.DerivedBeforeCalculation), "Open")).Message);
        Assert.Throws<InvalidDataException>(() => F14Probe.RequireMatch([slack], "Recalculate"));
    }

    [Fact]
    public void PlannedEditMayChangeCalculationAndCannotReplaceTheBaseline()
    {
        var original = Snapshot();
        var task = original.Tasks[0];
        var edited = task with
        {
            Schedule = task.Schedule with { DurationMinutes = 960, Finish = task.Schedule.Finish?.AddDays(1) },
        };
        F14Probe.CompareAfterControlEdit(original, original with { Tasks = [edited] });

        var baselineChanged = edited with { Baseline = task.Baseline with { Finish = edited.Schedule.Finish } };
        Assert.Throws<InvalidDataException>(() =>
            F14Probe.CompareAfterControlEdit(original, original with { Tasks = [baselineChanged] }));
    }

    [Fact]
    public void DependencyUnitsAndAssignmentIdentityMustSurviveReopening()
    {
        var original = Snapshot() with
        {
            Dependencies = [new(1, 2, 1, 120, 3)],
            Assignments = [new(3, 1, 2, 0.5, 240, 120)],
        };
        var lagChanged = original with { Dependencies = [new(1, 2, 1, 120, 4)] };
        var assignmentChanged = original with { Assignments = [new(4, 1, 2, 0.5, 240, 120)] };

        Assert.Throws<InvalidDataException>(() => F14Probe.Compare(original, lagChanged, "Reopen"));
        Assert.Throws<InvalidDataException>(() => F14Probe.Compare(original, assignmentChanged, "Reopen"));
    }

    [Theory]
    [InlineData(62, 7)]
    [InlineData(60, 7)]
    [InlineData(60.4, 3)]
    public void DependencyMismatchShowsExpectedAndNativeSignedLag(double observedMinutes, int observedUnit)
    {
        var sample = Snapshot().Tasks[0];
        var tasks = F14Probe.Tasks.Select((spec, index) => sample with
        {
            UniqueId = index + 1, Name = spec.Name, OutlineLevel = spec.Level, Manual = spec.Manual,
            Summary = spec.Summary, Milestone = spec.Milestone, Type = spec.Type,
        }).ToArray();
        var taskIds = tasks.ToDictionary(task => task.Name, task => task.UniqueId);
        var dependencies = F14Probe.Links.Select(link => link.Type == 0
            ? new DesktopDependency(taskIds[link.From], taskIds[link.To], link.Type, observedMinutes, observedUnit)
            : new DesktopDependency(taskIds[link.From], taskIds[link.To], link.Type, link.LagMinutes, 3)).ToArray();
        var error = Assert.Throws<InvalidDataException>(() =>
            F14Probe.CheckFixture(Snapshot() with { StatusDate = F14Probe.StatusDate, Tasks = tasks, Dependencies = dependencies }));

        Assert.Contains("6→7 type=0 lag=60 min", error.Message);
        Assert.Contains($"6→7 type=0 lag={observedMinutes} unit={observedUnit}", error.Message);
    }

    private static DesktopSchedule Snapshot()
    {
        var start = new DateTime(2027, 3, 5, 9, 0, 0);
        var finish = new DateTime(2027, 3, 5, 18, 0, 0);
        return new(start, [
            new DesktopTask(1, F14Probe.Predecessor, "1.1.1", 3, false, false, false, 0, false, null,
                new(start, finish, 480, true, 0, 0),
                new(start, finish, 0),
                new(0, 0, 0, 0),
                new(0, null, null))
        ], [], [], [], [], []);
    }
}
