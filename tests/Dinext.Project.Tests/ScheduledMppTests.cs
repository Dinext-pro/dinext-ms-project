using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class ScheduledMppTests
{
    private static readonly Guid Revision = Guid.Parse("9bc19926-eff0-4871-acf6-142ea96c4560");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    public void AcceptsAStandaloneScheduleWithCalendarHierarchyActualWorkAndSignedLag(int lagUnit)
    {
        var snapshot = Snapshot();
        var model = snapshot.Model;
        snapshot = snapshot with { Model = model with
            { Dependencies = [model.Dependencies[0] with { LagUnit = lagUnit }, model.Dependencies[1]] } };
        var manifest = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(Envelope(snapshot), Json));

        Assert.Equal(Revision, manifest.RevisionId);
        Assert.Equal(15, manifest.Snapshot.Model.Assignments[0].ActualWorkMinutes);
        Assert.Equal(-30, manifest.Snapshot.Model.Dependencies[0].LagMinutes);
        Assert.Equal(lagUnit, manifest.Snapshot.Model.Dependencies[0].LagUnit);
        Assert.Equal(7, manifest.Snapshot.Model.Dependencies[1].LagUnit);
        Assert.Equal(10, manifest.Snapshot.Positions[1].ParentUniqueId);
        Assert.Equal("Planning calendar", manifest.Snapshot.ProjectCalendar);
    }

    [Theory]
    [InlineData("schedule")]
    [InlineData("contractor-schedule")]
    public void ExportsPlannedTasksBesideAnUnscheduledManualRoot(string kind)
    {
        var baseline = kind == "schedule" ? Snapshot() : ContractorSnapshot();
        var input = WithUnscheduledRoot(baseline);
        var envelope = Envelope(input);
        envelope["kind"] = kind;

        var manifest = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), kind);

        Assert.Equal(baseline.Model.Dependencies, manifest.Snapshot.Model.Dependencies);
        Assert.Equal(baseline.Model.Weekdays, manifest.Snapshot.Model.Weekdays);
        Assert.Equal(baseline.Model.Tasks, manifest.Snapshot.Model.Tasks[..^1]);
        Assert.Equal(new DesktopTaskSchedule(null, null, null, null, null, null),
            manifest.Snapshot.Model.Tasks[^1].Schedule);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("automatic")]
    [InlineData("dependency")]
    [InlineData("assignment")]
    [InlineData("baseline")]
    [InlineData("only-placeholder")]
    public void RejectsIncompleteOrNonIsolatedTasksInVerifiedSchedules(string change)
    {
        var input = WithUnscheduledRoot(Snapshot());
        var model = input.Model;
        var task = model.Tasks[^1];
        model = change switch
        {
            "dependency" => model with { Dependencies = [.. model.Dependencies, new(40, task.UniqueId, 1, 0, 3)] },
            "assignment" => model with { Assignments = [.. model.Assignments, new(89, task.UniqueId, 90, 1, 0, 0)] },
            "only-placeholder" => model with { Tasks = [task], Dependencies = [], Assignments = [] },
            _ => model with { Tasks = [.. model.Tasks[..^1], change switch
            {
                "partial" => task with { Schedule = task.Schedule with { Start = input.ProjectStart } },
                "automatic" => task with { Manual = false },
                "baseline" => task with { Baseline = new(input.ProjectStart, input.ProjectFinish, 30) },
                _ => throw new ArgumentException(nameof(change)),
            }] },
        };
        var positions = change == "only-placeholder" ? [input.Positions[^1]] : input.Positions;
        AssertInvalid(Envelope(input with { Model = model, Positions = positions }));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("2027-03-05T09:17:00", null)]
    [InlineData("2027-03-05T09:17:00", "2027-03-05T10:53:00")]
    public void ManifestPreservesKnownActualDatesAndExplicitEmptyDates(string? start, string? finish)
    {
        var envelope = Envelope(Snapshot());
        var progress = envelope["snapshot"]!["model"]!["tasks"]![1]!["progress"]!;
        progress["actualDates"] = new JsonObject { ["start"] = start, ["finish"] = finish };

        var manifest = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json));
        var dates = JsonSerializer.SerializeToElement(manifest.Snapshot.Model.Tasks[1].Progress, Json)
            .GetProperty("actualDates");

        Assert.Equal(start, dates.GetProperty("start").GetString());
        Assert.Equal(finish, dates.GetProperty("finish").GetString());
        Assert.False(JsonSerializer.SerializeToElement(manifest.Snapshot.Model.Tasks[2].Progress, Json)
            .TryGetProperty("actualDates", out _));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"start\":null}")]
    [InlineData("{\"start\":null,\"finish\":null,\"planned\":null}")]
    [InlineData("{\"start\":\"2027-03-05T09:17:00+03:00\",\"finish\":null}")]
    [InlineData("{\"start\":null,\"finish\":\"2027-03-05T10:53:01\"}")]
    public void RejectsMalformedActualDatesInTheStrictManifest(string dates)
    {
        var envelope = Envelope(Snapshot());
        envelope["snapshot"]!["model"]!["tasks"]![1]!["progress"]!["actualDates"] = JsonNode.Parse(dates);

        AssertInvalid(envelope);
    }

    [Fact]
    public void ChecksLeafActualDatesOnReopenAndSummaryDatesAfterCalculation()
    {
        var source = Snapshot();
        var envelope = Envelope(source);
        var tasks = envelope["snapshot"]!["model"]!["tasks"]!;
        tasks[0]!["progress"]!["actualDates"] = JsonNode.Parse("""{"start":"2027-03-05T09:17:00","finish":null}""");
        tasks[1]!["progress"]!["actualDates"] = JsonNode.Parse("""{"start":"2027-03-05T09:17:00","finish":null}""");
        var expected = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json)).Snapshot;

        ScheduledMpp.AssertPreserved(source, expected, beforeCalculation: false);
        tasks[0]!["progress"]!["actualDates"]!["start"] = null;
        var reopened = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json)).Snapshot;

        ScheduledMpp.AssertPreserved(expected, reopened, beforeCalculation: true);
        var summaryMismatch = Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(expected, reopened, beforeCalculation: false));
        Assert.Equal(["Model.Tasks[0].Progress.ActualDates.Start"], summaryMismatch.Fields);

        tasks[1]!["progress"]!["actualDates"]!["start"] = "2027-03-05T09:18:00";
        reopened = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json)).Snapshot;
        var leafMismatch = Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(expected, reopened, beforeCalculation: true));
        Assert.Equal(["Model.Tasks[1].Progress.ActualDates.Start"], leafMismatch.Fields);

        tasks[1]!["progress"]!.AsObject().Remove("actualDates");
        reopened = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json)).Snapshot;
        var missingDates = Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(expected, reopened, beforeCalculation: true));
        Assert.Equal(["Model.Tasks[1].Progress.ActualDates"], missingDates.Fields);
    }

    [Fact]
    public void ContractorExportRequiresItsOwnManifestKind()
    {
        const string kind = "contractor-schedule";
        var envelope = Envelope(ContractorSnapshot());
        Assert.Throws<InvalidDataException>(() =>
            ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), kind));

        envelope["kind"] = kind;
        var external = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        Assert.Throws<InvalidDataException>(() => ScheduledMpp.Parse(external));
        Assert.Equal(Revision, ScheduledMpp.Parse(external, kind).RevisionId);

        var task = envelope["snapshot"]!["model"]!["tasks"]![0]!;
        task["name"] = "Internal worksite";
        var rejected = Assert.Throws<InvalidDataException>(() =>
            ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), kind));
        Assert.DoesNotContain("Internal worksite", rejected.Message, StringComparison.Ordinal);
        task["name"] = "Task 1";
        task["wbs"] = "CUSTOM-ID";
        Assert.Throws<InvalidDataException>(() =>
            ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), kind));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2027-03-05T09:17:00")]
    public void ContractorManifestCannotAddActualDatesOutsideItsProjection(string? start)
    {
        const string kind = "contractor-schedule";
        var envelope = Envelope(ContractorSnapshot());
        envelope["kind"] = kind;
        envelope["snapshot"]!["model"]!["tasks"]![1]!["progress"]!["actualDates"] =
            new JsonObject { ["start"] = start, ["finish"] = null };

        Assert.Throws<InvalidDataException>(() =>
            ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), kind));
    }

    [Theory]
    [InlineData(true, "contractor")]
    [InlineData(false, "internal")]
    public void ScheduleSignatureBindsThePurposeAndTheVerified2019Binary(bool contractor, string purpose)
    {
        using var signer = RSA.Create(2048);
        var manifestHash = new string('a', 64);
        var artifactHash = new string('b', 64);
        const string nativeFormat = "MSProject.MPP.14";
        var writer = new DesktopVersion(2019, "16.0", "16.0.14334.21048", "x64", EditionConfirmed: true);
        var signature = ScheduleVerification.Sign(signer, Revision, manifestHash, artifactHash, nativeFormat, writer, contractor);
        var signedMessage = Encoding.UTF8.GetBytes(
            $"Dinext {purpose} MPP v1\n9bc19926-eff0-4871-acf6-142ea96c4560\n{manifestHash}\n{artifactHash}\n" +
            "MSProject.MPP.14\n2019\n16.0\n16.0.14334.21048\nx64\ntrue");

        Assert.True(signer.VerifyData(signedMessage, Convert.FromBase64String(signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        signedMessage[30] ^= 1;
        Assert.False(signer.VerifyData(signedMessage, Convert.FromBase64String(signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Theory]
    [InlineData("O365ProPlusRetail, ProjectPro2019Retail", true)]
    [InlineData("ProjectStd2019Volume", true)]
    [InlineData("ProjectPro2019Retail,ProjectPro2021Volume", false)]
    [InlineData("ProjectPro2024Volume", false)]
    [InlineData(null, false)]
    public void AttestationRequiresOneProject2019ClickToRunProduct(string? installedProducts, bool expected)
    {
        Assert.Equal(expected, ScheduleVerification.HasSingle2019Edition(installedProducts));
    }

    [Fact]
    public void RejectsDraftsUnknownMetadataAndMissingNestedScheduleValues()
    {
        var draft = Envelope(Snapshot());
        draft["kind"] = "draft";
        AssertInvalid(draft);

        var metadata = Envelope(Snapshot());
        metadata["snapshot"]!["model"]!["tasks"]![0]!["notes"] = "Confidential input outside the supported schema";
        AssertInvalid(metadata);

        var incomplete = Envelope(Snapshot());
        var task = incomplete["snapshot"]!["model"]!["tasks"]![0]!.AsObject();
        Assert.True(task.Remove("manual"));
        AssertInvalid(incomplete);

        var invalidClock = Envelope(Snapshot());
        invalidClock["snapshot"]!["projectStart"] = "2027-03-05T09:00:00+03:00";
        AssertInvalid(invalidClock);
    }

    [Fact]
    public void RejectsDuplicateMembersEvenWhenBothValuesAreValid()
    {
        var json = Envelope(Snapshot()).ToJsonString(Json);
        var duplicate = json.Replace("\"manual\":true", "\"manual\":false,\"manual\":true", StringComparison.Ordinal);
        Assert.NotEqual(json, duplicate);
        Assert.Throws<InvalidDataException>(() => ScheduledMpp.Parse(System.Text.Encoding.UTF8.GetBytes(duplicate)));
    }

    [Fact]
    public void AcceptsNativeDailyExceptionPeriodZeroAndRejectsUnverifiedMidnightEnd()
    {
        var snapshot = Snapshot();
        var day = new DateTime(2027, 3, 8);
        var exception = new DesktopCalendarException(snapshot.ProjectCalendar, "Short day", day, day)
        {
            Type = 1, Occurrences = 1, Period = 0, Shifts = [new(480, 720), new(780, 960)],
        };
        var model = snapshot.Model with { Exceptions = [exception] };
        var accepted = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(Envelope(snapshot with { Model = model }), Json));
        Assert.Equal(exception, Assert.Single(accepted.Snapshot.Model.Exceptions));

        var midnight = exception with { Shifts = [new(480, 1440)] };
        AssertInvalid(Envelope(snapshot with { Model = model with { Exceptions = [midnight] } }));
    }

    [Fact]
    public void PreservesAnUnassignedResourceSheetRowWithAnEmptyName()
    {
        var snapshot = Snapshot();
        var empty = new DesktopResource(91, string.Empty, snapshot.ProjectCalendar);
        var model = snapshot.Model with { Resources = [.. snapshot.Model.Resources, empty] };
        var accepted = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(Envelope(snapshot with { Model = model }), Json));
        Assert.Equal(empty, accepted.Snapshot.Model.Resources[1]);

        var assignment = model.Assignments[0] with { ResourceUniqueId = empty.UniqueId };
        AssertInvalid(Envelope(snapshot with { Model = model with { Assignments = [assignment] } }));
    }

    [Fact]
    public void ProjectStartTimeIsIndependentOfTheFirstWorkingShift()
    {
        var snapshot = Snapshot();
        var weekdays = snapshot.Model.Weekdays.Select(day => day.Working ? day with { Start1 = 480 } : day).ToArray();
        var defaults = ScheduledMpp.CalendarDefaults(snapshot with { Model = snapshot.Model with { Weekdays = weekdays } });

        Assert.Equal(540, defaults.StartMinute);
        Assert.Equal(1080, defaults.FinishMinute);
        Assert.Equal(9, defaults.HoursPerDay);
        Assert.Equal(45, defaults.HoursPerWeek);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("parent")]
    [InlineData("resource")]
    [InlineData("weekday")]
    [InlineData("lag")]
    [InlineData("work")]
    public void RejectsSchedulesThatCannotBeReconstructed(string change)
    {
        var snapshot = Snapshot();
        var model = snapshot.Model;
        snapshot = change switch
        {
            "cycle" => snapshot with { Model = model with { Dependencies = [.. model.Dependencies, new(40, 20, 1, 0, 7)] } },
            "parent" => snapshot with { Positions = [snapshot.Positions[0], new(20, 3, 30), .. snapshot.Positions.Skip(2)] },
            "resource" => snapshot with { Model = model with { Resources = [] } },
            "weekday" => snapshot with { Model = model with { Weekdays = model.Weekdays[1..] } },
            "lag" => snapshot with { Model = model with { Dependencies = [new(20, 30, 1, -30.5, 3)] } },
            _ => snapshot with { Model = model with { Assignments = [model.Assignments[0] with { ActualWorkMinutes = 121 }] } },
        };

        AssertInvalid(Envelope(snapshot));
    }

    [Fact]
    public void ComparesGraphSemanticsAfterProjectReallocatesNativeIds()
    {
        var original = Snapshot();
        var model = original.Model;
        var reopened = original with
        {
            Model = model with
            {
                Tasks = model.Tasks.Select((task, index) => task with { UniqueId = index + 1 }).ToArray(),
                Dependencies = model.Dependencies.Reverse().Select(link => link with
                    { FromUniqueId = link.FromUniqueId / 10, ToUniqueId = link.ToUniqueId / 10 }).ToArray(),
                Resources = [model.Resources[0] with { UniqueId = 1 }],
                Assignments = [model.Assignments[0] with { UniqueId = 3, TaskUniqueId = 2, ResourceUniqueId = 1 }],
                Weekdays = model.Weekdays.Reverse().ToArray(),
            },
            Positions = [new(1, 1, null), new(2, 2, 1), new(3, 3, 1), new(4, 4, null)],
        };

        ScheduledMpp.AssertPreserved(original, reopened, beforeCalculation: false);
        var changed = reopened with { Model = reopened.Model with
            { Assignments = [reopened.Model.Assignments[0] with { ActualWorkMinutes = 0 }] } };
        Assert.Contains("ActualWorkMinutes", Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(original, changed, beforeCalculation: false)).Message);

        changed = reopened with { Model = reopened.Model with { Dependencies = reopened.Model.Dependencies.Select(link =>
            link.LagMinutes == 0 ? link : link with { LagUnit = 4 }).ToArray() } };
        Assert.Contains("LagUnit", Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(original, changed, beforeCalculation: false)).Message);
    }

    [Fact]
    public void StoredDatesMustSurviveOpeningAndDerivedSlackIsCheckedAfterCalculation()
    {
        var original = Snapshot();
        var model = original.Model;
        var task = model.Tasks[1];
        var changed = task with { Schedule = task.Schedule with { FreeSlackMinutes = 37 } };
        var reopened = original with { Model = model with { Tasks = [model.Tasks[0], changed, .. model.Tasks.Skip(2)] } };

        ScheduledMpp.AssertPreserved(original, reopened, beforeCalculation: true);
        Assert.Contains("FreeSlackMinutes", Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(original, reopened, beforeCalculation: false)).Message);

        changed = task with { Schedule = task.Schedule with { Start = task.Schedule.Start?.AddMinutes(1) } };
        reopened = original with { Model = model with { Tasks = [model.Tasks[0], changed, .. model.Tasks.Skip(2)] } };
        Assert.Contains("Schedule.Start", Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(original, reopened, beforeCalculation: true)).Message);
    }

    [Fact]
    public void ReportsFieldPathsAndProjectOffsetsWithoutExposingSnapshotValues()
    {
        var source = Snapshot();
        var first = source.Model.Tasks[0];
        var native = source with
        {
            ProjectStart = source.ProjectStart?.AddMinutes(5),
            ProjectFinish = source.ProjectFinish?.AddMinutes(-10),
            Model = source.Model with { Tasks = [first with { Name = "A name absent from public diagnostics" }, .. source.Model.Tasks.Skip(1)] },
        };

        var problem = Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(source, native, beforeCalculation: false, "before saving"));
        Assert.Equal(5, problem.ProjectStartOffsetMinutes);
        Assert.Equal(-10, problem.ProjectFinishOffsetMinutes);
        Assert.Equal(["ProjectStart", "ProjectFinish", "Model.Tasks[0].Name"], problem.Fields);
        Assert.DoesNotContain(first.Name, problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("A name absent", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DateOnlyVerificationKeepsPlannedDatesAndLetsProjectCalculateSummaryDuration()
    {
        var source = Snapshot();
        var tasks = source.Model.Tasks.Select(task => task with { Manual = true }).ToArray();
        source = source with { Model = source.Model with { Tasks = tasks } };
        var envelope = Envelope(source);
        envelope["dateOnly"] = true;
        var manifest = ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json));
        Assert.True(manifest.DateOnly);

        var summary = tasks[0];
        var observed = tasks.ToArray();
        observed[0] = summary with { Schedule = summary.Schedule with { DurationMinutes = 90, Critical = false } };
        var reopened = source with { Model = source.Model with { Tasks = observed } };
        ScheduledMpp.AssertPreserved(source, reopened, beforeCalculation: false, dateOnly: true);
        Assert.Throws<ScheduledMppMismatch>(() => ScheduledMpp.AssertPreserved(source, reopened, beforeCalculation: false));

        observed[0] = summary with { Schedule = summary.Schedule with { Finish = summary.Schedule.Finish!.Value.AddDays(1) } };
        var error = Assert.Throws<ScheduledMppMismatch>(() =>
            ScheduledMpp.AssertPreserved(source, reopened, beforeCalculation: false, dateOnly: true));
        Assert.Equal(["Model.Tasks[0].Schedule.Finish"], error.Fields);
    }

    private static JsonObject Envelope(MppSourceSnapshot snapshot) => JsonSerializer.SerializeToNode(new
    {
        SchemaVersion = 1, Kind = "schedule", RevisionId = Revision, Snapshot = snapshot,
    }, Json)!.AsObject();

    private static void AssertInvalid(JsonObject envelope) => Assert.Throws<InvalidDataException>(() =>
        ScheduledMpp.Parse(JsonSerializer.SerializeToUtf8Bytes(envelope, Json)));

    private static MppSourceSnapshot WithUnscheduledRoot(MppSourceSnapshot source)
    {
        const int uid = 50;
        var task = new DesktopTask(uid, "Task 5", "3", 1, true, false, false, 1, false, null,
            new(null, null, null, null, null, null), new(null, null, 0), new(0, 0, 0, 0), new(0, null, null));
        return source with
        {
            Model = source.Model with { Tasks = [.. source.Model.Tasks, task] },
            Positions = [.. source.Positions, new(uid, 10, null)],
        };
    }

    private static MppSourceSnapshot ContractorSnapshot()
    {
        var snapshot = Snapshot();
        var model = snapshot.Model;
        return snapshot with
        {
            Title = "Contractor schedule (draft)",
            ProjectCalendar = "Calendar 1",
            Model = model with
            {
                Tasks = model.Tasks.Select((task, index) => task with { Name = $"Task {index + 1}" }).ToArray(),
                Resources = [model.Resources[0] with { Name = "Resource 1", BaseCalendar = "Calendar 1" }],
                Weekdays = model.Weekdays.Select(day => day with { Calendar = "Calendar 1" }).ToArray(),
            },
        };
    }

    private static MppSourceSnapshot Snapshot()
    {
        const string calendar = "Planning calendar";
        var start = new DateTime(2027, 3, 5, 9, 0, 0);
        var finish = start.AddHours(2);
        var task = new DesktopTask(20, "Install", "1.1", 2, false, false, false, 1, false, null,
            new(start, finish, 120, true, 0, 0), new(null, null, 0), new(120, 15, 12, 12), new(0, null, null));
        var summary = task with { UniqueId = 10, Name = "Phase", Wbs = "1", OutlineLevel = 1, Manual = true, Summary = true,
            Type = null, EffortDriven = null, Constraint = new(null, null, null),
            Schedule = task.Schedule with { Critical = null, TotalSlackMinutes = null, FreeSlackMinutes = null } };
        var check = task with { UniqueId = 30, Name = "Check", Wbs = "1.2", Progress = new(0, 0, 0, 0) };
        var release = check with { UniqueId = 40, Name = "Release", Wbs = "2", OutlineLevel = 1 };
        var days = Enumerable.Range(1, 7).Select(day => day is 1 or 7
            ? new DesktopWeekday(calendar, day, false, null, null, null, null)
            : new DesktopWeekday(calendar, day, true, 540, 780, 840, 1080)).ToArray();

        return new("Approved schedule", start, finish, true, calendar,
            new(null, [summary, task, check, release], [new(20, 30, 1, -30, 3), new(30, 40, 1, 0, 7)],
                [new(88, 20, 90, 1, 120, 15)], [new(90, "Crew", calendar)], days, []),
            [new(10, 2, null), new(20, 3, 10), new(30, 7, 10), new(40, 9, null)]);
    }
}
