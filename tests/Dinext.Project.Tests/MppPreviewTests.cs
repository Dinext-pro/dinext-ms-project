using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class MppPreviewTests
{
    [Fact]
    public void OneMinuteChangeIsReportedByTaskUidWithDuplicateNames()
    {
        var saved = Model();
        var next = saved.Tasks[1] with { Schedule = saved.Tasks[1].Schedule with { Start = Start.AddMinutes(1) } };
        var recalculated = saved with { Tasks = [next, saved.Tasks[0]] };

        var difference = Assert.Single(MppPreview.CompareSchedules(saved, recalculated));
        Assert.Equal(17, difference.TaskUniqueId);
        Assert.Equal("start", difference.Field);
        Assert.Equal(1, difference.MinutesDelta);
        Assert.True(difference.RequiresReview);
    }

    [Fact]
    public void CalculatedSlackIsReportedSeparatelyFromSavedScheduleDates()
    {
        var saved = Model();
        var changed = saved.Tasks[0] with { Schedule = saved.Tasks[0].Schedule with { TotalSlackMinutes = 60 } };
        var recalculated = saved with { Tasks = [changed, saved.Tasks[1]] };

        var difference = Assert.Single(MppPreview.CompareSchedules(saved, recalculated));
        Assert.Equal("totalSlackMinutes", difference.Field);
        Assert.Equal(60, difference.MinutesDelta);
        Assert.False(difference.RequiresReview);
    }

    [Fact]
    public void BrokenReferencesAndElapsedLagAreReportedAsBlockingIssues()
    {
        var model = Model() with
        {
            Dependencies = [new(7, 123, 1, 120, 3), new(7, 17, 2, -60, 4)],
            Assignments = [new(9, 7, 42, 1, 240, 0)],
        };

        var issues = MppPreview.CheckStructure(model);
        Assert.Contains(issues, issue => issue is { Code: "unresolved_dependency", TaskUniqueId: 123 });
        Assert.Contains(issues, issue => issue is { Code: "unsupported_lag_unit", TaskUniqueId: 17 });
        Assert.Contains(issues, issue => issue is { Code: "unresolved_assignment_resource", AssignmentUniqueId: 9, ResourceUniqueId: 42 });
    }

    [Fact]
    public void MissingAndDuplicatedTaskUidsCanNeverBeComparedAsMatches()
    {
        var saved = Model();
        var duplicated = saved with { Tasks = [saved.Tasks[0], saved.Tasks[0]] };

        Assert.Contains(MppPreview.CheckStructure(duplicated), issue => issue is { Code: "duplicate_task_uid", TaskUniqueId: 7 });
        Assert.Contains(MppPreview.CompareSchedules(saved, duplicated),
            issue => issue is { TaskUniqueId: 17, Field: "task", RequiresReview: true });
    }

    [Fact]
    public void RecalculationCannotSilentlyReplaceDependencies()
    {
        var original = new MppSourceSnapshot("Тест", Start, Start.AddHours(2), true, "Standard",
            Model() with { Dependencies = [new(7, 17, 1, 0, 3)] }, [new(7, 1, null), new(17, 2, null)]);
        var changed = original with { Model = original.Model with { Dependencies = [new(7, 17, 3, 0, 3)] } };

        Assert.Empty(MppPreview.CheckRecalculatedInputs(original, original));
        Assert.Contains(MppPreview.CheckRecalculatedInputs(original, changed),
            issue => issue.Code == "recalculation_changed_dependencies");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("None")]
    [InlineData("Нет")]
    public void MissingTaskCalendarDoesNotCreateAnUnresolvedReference(string? raw)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Standard" };
        Assert.Null(MppPreview.NormalizeTaskCalendar(raw, known));
    }

    [Theory]
    [InlineData("None")]
    [InlineData("Нет")]
    public void KnownCalendarNamedLikeASentinelIsPreserved(string name)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        Assert.Equal(name, MppPreview.NormalizeTaskCalendar(name, known));
    }

    [Fact]
    public void UnrecognizedCalendarStillBlocksExtraction()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Standard" };
        var model = Model();
        var calendar = MppPreview.NormalizeTaskCalendar("Особый", known);
        var changed = model with { Tasks = [model.Tasks[0] with { Calendar = calendar }, model.Tasks[1]] };

        Assert.Contains(MppPreview.CheckStructure(changed),
            issue => issue is { Code: "unresolved_task_calendar", TaskUniqueId: 7, Calendar: "Особый" });
    }

    [Theory]
    [InlineData(1, true, 0, 0, false)]
    [InlineData(2, true, 0, 0, true)]
    [InlineData(1, false, 0, 0, true)]
    [InlineData(1, true, 1, 0, true)]
    [InlineData(1, true, 0, 1, true)]
    public void CalendarExceptionReportsEachUnsupportedShape(int occurrences, bool isSingleDay,
        int workingShiftCount, int incompleteShiftCount, bool blocks)
    {
        var evidence = new MppCalendarExceptionEvidence(1, 1, occurrences, isSingleDay, workingShiftCount, incompleteShiftCount);
        var issue = MppPreview.CheckCalendarException("Standard", evidence);

        if (blocks)
        {
            Assert.NotNull(issue);
            Assert.Equal("unsupported_calendar_exception", issue.Code);
            Assert.Equal(evidence, issue.CalendarException);
        }
        else
        {
            Assert.Null(issue);
        }
    }

    private static readonly DateTime Start = new(2027, 3, 5, 9, 0, 0);

    private static DesktopSchedule Model()
    {
        var task = new DesktopTask(7, "Монтаж", "1", 1, false, false, false, 0, false, null,
            new(Start, Start.AddHours(2), 120, false, 0, 0),
            new(null, null, 0), new(0, 0, 0, 0), new(0, null, null));
        return new(Start, [task, task with { UniqueId = 17, Wbs = "2" }], [], [], [], [], []);
    }
}
