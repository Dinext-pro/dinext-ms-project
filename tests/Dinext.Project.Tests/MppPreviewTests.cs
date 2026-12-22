using System.Text.Json;
using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class MppPreviewTests
{
    [Fact]
    public void ManualTextWithInvalidNativeFlagsIsReportedByFieldAndTask()
    {
        var fields = new DraftTaskFields(22, "Pending start", "Pending finish", "Pending effort");
        var issues = MppPreview.CheckManualScheduleText(fields, startValid: false, finishValid: false, durationValid: false);
        Assert.Equal(new[] { "start", "finish", "durationMinutes" }, issues.Select(issue => issue.Field));
        Assert.All(issues, issue => Assert.Equal(new("unsupported_manual_schedule_text", TaskUniqueId: 22, Field: issue.Field), issue));
    }

    [Fact]
    public void ManualTextVerificationAllowsEmptyAndNativeValidFieldDisplays()
    {
        var fields = new DraftTaskFields(22, "", "09.03.2027 15:00", null);
        Assert.Empty(MppPreview.CheckManualScheduleText(fields, startValid: false, finishValid: true, durationValid: null));
        Assert.Equal("finish", Assert.Single(
            MppPreview.CheckManualScheduleText(fields, startValid: false, finishValid: null, durationValid: null)).Field);
    }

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
    public void ActualDateChangeProducesAPreviewDifferenceWithItsMinuteOffset()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var before = JsonSerializer.Deserialize<DesktopProgress>(
            """{"percentComplete":50,"actualDates":{"start":"2027-03-05T09:17:00","finish":null}}""", json)!;
        var after = JsonSerializer.Deserialize<DesktopProgress>(
            """{"percentComplete":50,"actualDates":{"start":"2027-03-05T09:18:00","finish":null}}""", json)!;
        var model = Model();
        var saved = model with { Tasks = [model.Tasks[0] with { Progress = before }, model.Tasks[1]] };
        var recalculated = model with { Tasks = [model.Tasks[0] with { Progress = after }, model.Tasks[1]] };
        var original = new MppSourceSnapshot("Synthetic", Start, Start.AddHours(2), true, "Standard",
            saved, [new(7, 1, null), new(17, 2, null)]);

        Assert.Empty(MppPreview.CheckRecalculatedInputs(original, original with { Model = recalculated }));
        var difference = Assert.Single(MppPreview.CompareSchedules(saved, recalculated));
        Assert.Equal(7, difference.TaskUniqueId);
        Assert.Equal("actualStart", difference.Field);
        Assert.Equal("2027-03-05T09:17:00", difference.Saved.GetString());
        Assert.Equal("2027-03-05T09:18:00", difference.Recalculated.GetString());
        Assert.Equal(1, difference.MinutesDelta);
        Assert.True(difference.RequiresReview);
    }

    [Fact]
    public void RecalculationStillReportsNumericProgressAsChangedTaskInput()
    {
        var model = Model();
        var task = model.Tasks[0];
        var updated = task with { Progress = task.Progress with { PercentComplete = 50 } };
        var original = new MppSourceSnapshot("Synthetic", Start, Start.AddHours(2), true, "Standard",
            model, [new(7, 1, null), new(17, 2, null)]);
        var recalculated = original with { Model = model with { Tasks = [updated, model.Tasks[1]] } };

        var issue = Assert.Single(MppPreview.CheckRecalculatedInputs(original, recalculated));
        Assert.Equal("recalculation_changed_task_inputs", issue.Code);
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
    public void BrokenReferencesAndElapsedHourLagAreReportedAsBlockingIssues()
    {
        var model = Model() with
        {
            Dependencies = [new(7, 123, 1, 120, 3), new(7, 17, 2, -60, 6)],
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

    [Fact]
    public void CalendarExceptionDiagnosticDistinguishesIncompleteShiftsFromCompleteShifts()
    {
        var exception = CalendarException(3, [new(540, 780), new(840, null)]);
        var issue = MppPreview.CheckCalendarException(exception, 2);

        Assert.NotNull(issue);
        Assert.Equal("unsupported_calendar_exception", issue.Code);
        Assert.Equal(new MppCalendarExceptionEvidence(2, 1, 3, false, 1, 1, 0, 3), issue.CalendarException);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(10)]
    public void CompleteDailyNonworkingRangesAreRepresentable(int days)
    {
        var exception = CalendarException(days, []);

        Assert.Null(MppPreview.CheckCalendarException(exception, 1));
    }

    [Fact]
    public void SingleDayWithTwoWorkingShiftsIsRepresentable()
    {
        var exception = CalendarException(1, [new(540, 780), new(840, 1080)]);

        Assert.Null(MppPreview.CheckCalendarException(exception, 1));
    }

    [Fact]
    public void IntervalPeriodAndRangeDescribeTheSameDailyOccurrences()
    {
        var exception = CalendarException(5, []) with { Occurrences = 3, Period = 2 };

        Assert.Null(MppPreview.CheckCalendarException(exception, 1));
        Assert.NotNull(MppPreview.CheckCalendarException(exception with { Period = 3 }, 1));
    }

    [Fact]
    public void AnUnsupportedRecurrenceOrIncompleteOrOverlappingShiftsStillBlocks()
    {
        var exception = CalendarException(3, []);
        var badRecurrence = exception with { Type = 6 };
        var wrongCount = exception with { Occurrences = 2 };
        var workingRange = exception with { Shifts = [new(540, 780)] };
        var incomplete = CalendarException(1, [new(540, null)]);
        var overlapping = CalendarException(1, [new(540, 780), new(750, 900)]);

        foreach (var invalid in new[] { badRecurrence, wrongCount, workingRange, incomplete, overlapping })
            Assert.Equal("unsupported_calendar_exception", MppPreview.CheckCalendarException(invalid, 1)?.Code);
    }

    [Fact]
    public void CalendarComparisonUsesShiftValuesAndDistinguishesMissingDetailsFromNoShifts()
    {
        var exception = CalendarException(1, [new(540, 780), new(840, 1080)]);
        var original = new MppSourceSnapshot("Synthetic", Start, Start.AddHours(2), true, "Standard",
            Model() with { Exceptions = [exception] }, [new(7, 1, null), new(17, 2, null)]);
        var same = original with { Model = original.Model with { Exceptions = [CalendarException(1, [new(540, 780), new(840, 1080)])] } };
        var changed = original with { Model = original.Model with { Exceptions = [CalendarException(1, [new(540, 780), new(841, 1080)])] } };

        Assert.Empty(MppPreview.CheckRecalculatedInputs(original, same));
        Assert.Contains(MppPreview.CheckRecalculatedInputs(original, changed), issue => issue.Code == "recalculation_changed_calendars");
        Assert.NotEqual(CalendarException(1, []), CalendarException(1, []) with { Shifts = null });
    }

    [Fact]
    public void LegacyF14ExceptionJsonKeepsItsOriginalShape()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.SerializeToElement(new DesktopCalendarException("Standard", "Synthetic", Start.Date, Start.Date), options);
        var full = JsonSerializer.SerializeToElement(CalendarException(1, []), options);

        Assert.Equal(new[] { "calendar", "finish", "name", "start" }, legacy.EnumerateObject().Select(field => field.Name).Order());
        Assert.Equal(0, full.GetProperty("shifts").GetArrayLength());
        Assert.Equal(0, full.GetProperty("period").GetInt32());
    }

    [Fact]
    public void ExtractedText8IsKeptOutsideTheScheduleShapeUsedByExports()
    {
        var snapshot = new MppSourceSnapshot("Synthetic", Start, Start.AddHours(2), true, "Standard",
            Model(), [new(7, 1, null), new(17, 2, null)]);
        var extraction = new MppExtraction("MSProject.MPP", snapshot, snapshot, [], []);
        var ordinary = Program.CreateExtractionReport("compatibility_review_required", "MSProject.MPP14",
            new string('a', 64), null, true, extraction);
        var codes = new Dictionary<int, string> { [7] = "Зона Б", [17] = "" };
        var extended = Program.CreateExtractionReport("compatibility_review_required", "MSProject.MPP14",
            new string('a', 64), null, true, extraction with { TaskText = new("pjTaskText8", codes, codes) },
            legacyText8: true);

        Assert.False(ordinary.ContainsKey("taskText8"));
        Assert.False(extended.ContainsKey("taskText"));
        Assert.Equal(ordinary["onOpen"]!.ToJsonString(), extended["onOpen"]!.ToJsonString());
        Assert.Equal(ordinary["recalculated"]!.ToJsonString(), extended["recalculated"]!.ToJsonString());
        Assert.Equal("Зона Б", extended["taskText8"]!["onOpen"]!["7"]!.GetValue<string>());
        Assert.Equal("", extended["taskText8"]!["recalculated"]!["17"]!.GetValue<string>());
    }

    [Fact]
    public void ConfiguredTextExtractionIdentifiesExactlyOneColumn()
    {
        var snapshot = new MppSourceSnapshot("Synthetic", Start, Start.AddHours(2), true, "Standard",
            Model(), [new(7, 1, null), new(17, 2, null)]);
        var codes = new Dictionary<int, string> { [7] = "A", [17] = "" };
        var extraction = new MppExtraction("MSProject.MPP", snapshot, snapshot, [], [],
            TaskText: new("pjTaskText12", codes, codes));

        var report = Program.CreateExtractionReport("compatibility_review_required", "MSProject.MPP14",
            new string('a', 64), null, true, extraction);

        Assert.False(report.ContainsKey("taskText8"));
        Assert.Equal("pjTaskText12", report["taskText"]!["column"]!.GetValue<string>());
        Assert.Equal("A", report["taskText"]!["onOpen"]!["7"]!.GetValue<string>());
        Assert.False(report["onOpen"]!.AsObject().ContainsKey("taskText"));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("12", 12)]
    [InlineData("30", 30)]
    [InlineData("0", null)]
    [InlineData("31", null)]
    [InlineData("Text12", null)]
    public void ExtractionOptionUsesOneSupportedSlotOnlyOn2019(string value, int? expectedSlot)
    {
        string[] args = ["extract", "2019", "source.mpp", "preview.json", "--task-text-slot", value];

        Assert.Equal(expectedSlot.HasValue, Program.TryReadTaskTextSlot(args, 2019, out var slot));
        Assert.Equal(expectedSlot, slot);
        Assert.False(Program.TryReadTaskTextSlot(args, 2021, out _));
    }

    [Theory]
    [InlineData(0, 7, false)]
    [InlineData(0, 4, false)]
    [InlineData(60, 3, false)]
    [InlineData(-120, 3, false)]
    [InlineData(60, 4, false)]
    [InlineData(-60, 4, false)]
    [InlineData(60.4, 3, true)]
    [InlineData(-60.5, 4, true)]
    [InlineData(60, 7, false)]
    [InlineData(60.4, 7, true)]
    [InlineData(60, 6, true)]
    [InlineData(2147483648d, 4, true)]
    public void NumericLagMustBeExactInItsObservedNativeUnit(double minutes, int unit, bool blocks)
    {
        var model = Model() with { Dependencies = [new(7, 17, 1, minutes, unit)] };

        Assert.Equal(blocks, MppPreview.CheckStructure(model).Any(issue => issue.Code == "unsupported_lag_unit"));
    }

    private static DesktopCalendarException CalendarException(int days, DesktopCalendarShift[] shifts) =>
        new("Standard", "Synthetic", Start.Date, Start.Date.AddDays(days - 1))
        {
            Type = 1,
            Occurrences = days,
            Period = 0,
            Shifts = shifts,
        };

    private static readonly DateTime Start = new(2027, 3, 5, 9, 0, 0);

    private static DesktopSchedule Model()
    {
        var task = new DesktopTask(7, "Монтаж", "1", 1, false, false, false, 0, false, null,
            new(Start, Start.AddHours(2), 120, false, 0, 0),
            new(null, null, 0), new(0, 0, 0, 0), new(0, null, null));
        return new(Start, [task, task with { UniqueId = 17, Wbs = "2" }], [], [], [], [], []);
    }
}
