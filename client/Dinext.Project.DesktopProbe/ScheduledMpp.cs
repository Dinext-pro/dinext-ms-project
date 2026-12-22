using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Dinext.Project.DesktopProbe;

internal sealed record ScheduledMppManifest(int SchemaVersion, string Kind, Guid RevisionId, MppSourceSnapshot Snapshot)
{
    public bool DateOnly { get; init; }
}

internal sealed class ScheduledMppMismatch(string[] fields, string? phase, double? projectStartOffsetMinutes,
    double? projectFinishOffsetMinutes) : InvalidOperationException(
        $"Project changed the schedule field {fields[0]}{(phase is null ? "" : " " + phase)}.")
{
    public string[] Fields { get; } = fields;
    public string? ComparisonPhase { get; } = phase;
    public double? ProjectStartOffsetMinutes { get; } = projectStartOffsetMinutes;
    public double? ProjectFinishOffsetMinutes { get; } = projectFinishOffsetMinutes;
}

internal static class ScheduledMpp
{
    public const int SchemaVersion = 1;
    public const string Kind = "schedule";
    public const string ContractorKind = "contractor-schedule";

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RequireKnownFields } },
    };

    public static ScheduledMppManifest Parse(ReadOnlyMemory<byte> json, string expectedKind = Kind)
    {
        ScheduledMppManifest? manifest;
        try
        {
            using var document = JsonDocument.Parse(json);
            CheckDuplicateFields(document.RootElement);
            manifest = document.RootElement.Deserialize<ScheduledMppManifest>(ManifestJson);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The schedule manifest contains malformed or unsupported fields.", error);
        }
        if (expectedKind is not (Kind or ContractorKind) ||
            manifest is not { SchemaVersion: SchemaVersion, Snapshot: not null } ||
            manifest.Kind != expectedKind || manifest.RevisionId == Guid.Empty)
        {
            throw new InvalidDataException("Expected the selected version 1 schedule manifest with a frozen revision ID.");
        }

        CheckSnapshot(manifest.Snapshot);
        if (manifest.DateOnly && (expectedKind != Kind || manifest.Snapshot.Model.Tasks.Any(task => !task.Manual)))
            throw new InvalidDataException("A date-only schedule must contain manually scheduled tasks.");
        if (expectedKind == ContractorKind)
            CheckContractorProjection(manifest.Snapshot);
        return manifest;
    }

    private static void CheckContractorProjection(MppSourceSnapshot snapshot)
    {
        var model = snapshot.Model;
        if (model.Tasks.Any(task => task.Progress.ActualDates is not null))
            throw new InvalidDataException("The contractor schedule contains actual dates outside its projection.");

        if (snapshot.Title != "Contractor schedule (draft)" || snapshot.ProjectCalendar != "Calendar 1" ||
            !HasLabels(model.Weekdays.Select(day => day.Calendar).Distinct(StringComparer.Ordinal), "Calendar") ||
            !HasLabels(model.Resources.Select(resource => resource.Name), "Resource") ||
            !HasLabels(model.Exceptions.Select(exception => exception.Name), "Exception"))
        {
            throw new InvalidDataException("The contractor schedule contains a document, calendar or resource label outside its projection.");
        }

        var tasks = model.Tasks.ToDictionary(task => task.UniqueId);
        var siblingCounts = new Dictionary<int, int>();
        var wbs = new Dictionary<int, string>();
        var row = 0;
        foreach (var position in snapshot.Positions.OrderBy(position => position.RowId))
        {
            var parent = position.ParentUniqueId ?? 0;
            var sibling = siblingCounts.GetValueOrDefault(parent) + 1;
            siblingCounts[parent] = sibling;
            var sequence = FormattableString.Invariant($"{sibling}");
            var code = parent == 0 ? sequence : wbs[parent] + "." + sequence;
            wbs.Add(position.TaskUniqueId, code);
            var task = tasks[position.TaskUniqueId];
            if (task.Name != Label("Task", ++row) || task.Wbs != code)
                throw new InvalidDataException("The contractor schedule contains a task label or outline code outside its projection.");
        }

        static bool HasLabels(IEnumerable<string> labels, string prefix)
        {
            var values = labels.ToArray();
            return values.ToHashSet(StringComparer.Ordinal)
                .SetEquals(Enumerable.Range(1, values.Length).Select(index => Label(prefix, index)));
        }

        static string Label(string prefix, int index) => FormattableString.Invariant($"{prefix} {index}");
    }

    public static void AssertPreserved(MppSourceSnapshot expected, MppSourceSnapshot observed, bool beforeCalculation,
        string? phase = null, bool dateOnly = false)
    {
        var fields = DesktopSnapshotComparison.Find(NormalizeForComparison(expected, beforeCalculation, dateOnly),
                NormalizeForComparison(observed, beforeCalculation, dateOnly))
            .Where(difference => !(beforeCalculation || dateOnly) || !difference.DerivedBeforeCalculation)
            .Select(difference => difference.Field).ToArray();
        if (fields.Length != 0)
            throw new ScheduledMppMismatch(fields, phase, (observed.ProjectStart - expected.ProjectStart)?.TotalMinutes,
                (observed.ProjectFinish - expected.ProjectFinish)?.TotalMinutes);
    }

    public static (int StartMinute, int FinishMinute, double HoursPerDay, double HoursPerWeek) CalendarDefaults(MppSourceSnapshot snapshot)
    {
        var days = snapshot.Model.Weekdays.Where(day => day.Calendar == snapshot.ProjectCalendar && day.Working)
            .OrderBy(day => day.Day).ToArray();
        var first = days[0];
        // The configured project start can be inside a working shift.
        return ((int)snapshot.ProjectStart!.Value.TimeOfDay.TotalMinutes, (first.Finish2 ?? first.Finish1)!.Value,
            WorkHours(first), days.Sum(WorkHours));

        static double WorkHours(DesktopWeekday day) =>
            (day.Finish1!.Value - day.Start1!.Value + ((day.Finish2 - day.Start2) ?? 0)) / 60.0;
    }

    private static void RequireKnownFields(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            if (type.Type == typeof(ScheduledMppManifest) && property.Name == "dateOnly")
                continue;
            if (type.Type == typeof(DesktopProgress) && property.Name == "actualDates")
            {
                var set = property.Set!;
                property.Set = (progress, value) => set(progress,
                    value ?? throw new JsonException("Expected an object with actual start and finish dates."));
                continue;
            }
            property.IsRequired = true;
        }
    }

    private static void CheckDuplicateFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                CheckDuplicateFields(item);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!names.Add(field.Name))
                    throw new InvalidDataException("The schedule manifest contains a duplicate field.");
                CheckDuplicateFields(field.Value);
            }
        }
    }

    private static void CheckSnapshot(MppSourceSnapshot snapshot)
    {
        if (!TextAvailable(snapshot.Title) || !TextAvailable(snapshot.ProjectCalendar) || !snapshot.ScheduleFromStart ||
            snapshot.ProjectStart is null || snapshot.ProjectFinish is null || snapshot.ProjectStart > snapshot.ProjectFinish ||
            !LocalMinute(snapshot.ProjectStart) || !LocalMinute(snapshot.ProjectFinish) ||
            snapshot.Model is not { Tasks: not null, Resources: not null, Dependencies: not null,
                Assignments: not null, Weekdays: not null, Exceptions: not null } model || snapshot.Positions is null ||
            !LocalMinute(model.StatusDate) || model.Tasks.Any(t => t is not { Schedule: not null, Constraint: not null,
                Progress: not null, Baseline: not null }) || model.Resources.Any(r => r is null) ||
            model.Dependencies.Any(link => link is null) || model.Assignments.Any(a => a is null) ||
            model.Weekdays.Any(day => day is null) || model.Exceptions.Any(exception => exception is null) ||
            snapshot.Positions.Any(position => position is null))
        {
            throw new InvalidDataException("The schedule manifest has incomplete or unsupported project settings.");
        }

        if (MppPreview.CheckStructure(model, allowUnscheduledRoots: true).FirstOrDefault() is { } issue)
            throw new InvalidDataException($"The schedule manifest has an unsupported field ({issue.Code}).");
        var assignedResources = model.Assignments.Select(assignment => assignment.ResourceUniqueId).ToHashSet();
        if (model.Tasks.Any(task => !SupportedTask(task)) ||
            model.Resources.Any(resource => !TextAvailable(resource.Name) &&
                (resource.Name != string.Empty || assignedResources.Contains(resource.UniqueId))) ||
            model.Assignments.Any(assignment => !double.IsFinite(assignment.Units) || assignment.Units < 0 ||
                assignment.WorkMinutes < 0 || assignment.ActualWorkMinutes < 0 || assignment.ActualWorkMinutes > assignment.WorkMinutes) ||
            model.Assignments.Select(assignment => (assignment.TaskUniqueId, assignment.ResourceUniqueId)).Distinct().Count() !=
                model.Assignments.Length)
        {
            throw new InvalidDataException("The schedule manifest contains unsupported task, resource, or assignment settings.");
        }

        CheckOutline(snapshot.Positions, model.Tasks);
        CheckLinks(model.Dependencies, model.Tasks);
        CheckCalendars(snapshot.ProjectCalendar, model);
    }

    private static bool SupportedTask(DesktopTask task) =>
        TextAvailable(task.Name) && TextAvailable(task.Wbs) && task.OutlineLevel <= short.MaxValue &&
        LocalMinute(task.Schedule.Start) && LocalMinute(task.Schedule.Finish) &&
        (task.Schedule.Start <= task.Schedule.Finish || MppPreview.IsUnscheduledRoot(task)) &&
        (!task.Milestone || (task.Schedule.DurationMinutes == 0 && task.Schedule.Start == task.Schedule.Finish)) &&
        LocalMinute(task.Constraint.Date) && LocalMinute(task.Constraint.Deadline) &&
        (task.Summary ? task.Type is null && task.EffortDriven is null && task.Constraint.Type is null :
            task.EffortDriven.HasValue && task.Constraint.Type is >= 0 and <= 7 &&
            (task.Constraint.Type < 2 || task.Constraint.Date.HasValue)) &&
        LocalMinute(task.Baseline.Start) && LocalMinute(task.Baseline.Finish) &&
        task.Baseline.Start.HasValue == task.Baseline.Finish.HasValue && task.Baseline.WorkMinutes is not < 0 &&
        (task.Progress.ActualDates is not { } dates || (LocalMinute(dates.Start) && LocalMinute(dates.Finish))) &&
        task.Progress.WorkMinutes is not < 0 && task.Progress.ActualWorkMinutes is not < 0 &&
        task.Progress.ActualWorkMinutes <= task.Progress.WorkMinutes &&
        task.Progress.PercentComplete is >= 0 and <= 100 && task.Progress.PercentWorkComplete is >= 0 and <= 100;

    private static void CheckOutline(MppTaskPosition[] positions, DesktopTask[] tasks)
    {
        var byId = tasks.ToDictionary(task => task.UniqueId);
        if (positions.Length != tasks.Length || positions.Any(position => position.RowId <= 0 || !byId.ContainsKey(position.TaskUniqueId)) ||
            positions.Select(position => position.RowId).Distinct().Count() != positions.Length ||
            positions.Select(position => position.TaskUniqueId).Distinct().Count() != positions.Length)
            throw new InvalidDataException("The schedule manifest has missing or duplicate task positions.");

        var active = new List<DesktopTask>();
        var parents = positions.Select(position => position.ParentUniqueId).ToHashSet();
        foreach (var position in positions.OrderBy(position => position.RowId))
        {
            var task = byId[position.TaskUniqueId];
            while (active.Count >= task.OutlineLevel)
                active.RemoveAt(active.Count - 1);
            var parent = active.Count == 0 ? null : active[^1];
            if (task.OutlineLevel != active.Count + 1 || position.ParentUniqueId != parent?.UniqueId ||
                parent is { Summary: false } || task.Summary != parents.Contains(task.UniqueId))
                throw new InvalidDataException("The schedule manifest has an unsupported task hierarchy.");
            active.Add(task);
        }
    }

    private static void CheckLinks(DesktopDependency[] links, DesktopTask[] tasks)
    {
        if (links.Any(link => Math.Abs(link.LagMinutes) > int.MaxValue) ||
            links.Select(link => (link.FromUniqueId, link.ToUniqueId)).Distinct().Count() != links.Length)
            throw new InvalidDataException("The schedule manifest contains duplicate or out-of-range dependencies.");

        var incoming = tasks.ToDictionary(task => task.UniqueId, _ => 0);
        var outgoing = links.ToLookup(link => link.FromUniqueId);
        foreach (var link in links)
            incoming[link.ToUniqueId]++;
        var ready = new Queue<int>(incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key));
        var visited = 0;
        while (ready.TryDequeue(out var id))
        {
            visited++;
            foreach (var link in outgoing[id])
                if (--incoming[link.ToUniqueId] == 0)
                    ready.Enqueue(link.ToUniqueId);
        }
        if (visited != tasks.Length)
            throw new InvalidDataException("The schedule manifest contains a dependency cycle.");
    }

    private static void CheckCalendars(string projectCalendar, DesktopSchedule model)
    {
        var calendars = model.Weekdays.ToLookup(day => day.Calendar, StringComparer.Ordinal);
        var names = calendars.Select(calendar => calendar.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var referenced = model.Tasks.Select(task => task.Calendar).OfType<string>()
            .Concat(model.Resources.Select(resource => resource.BaseCalendar)).Append(projectCalendar)
            .ToHashSet(StringComparer.Ordinal);
        if (!calendars.Contains(projectCalendar) || names.Count != calendars.Count ||
            !referenced.SetEquals(calendars.Select(calendar => calendar.Key)) ||
            !calendars[projectCalendar].Any(day => day.Working) ||
            calendars.Any(calendar => !TextAvailable(calendar.Key) ||
                !calendar.Select(day => day.Day).Order().SequenceEqual(Enumerable.Range(1, 7)) || calendar.Any(day => !SupportedDay(day))) ||
            model.Exceptions.Any(exception => !calendars.Contains(exception.Calendar) || !TextAvailable(exception.Name) ||
                !LocalMinute(exception.Start) || !LocalMinute(exception.Finish) || exception.Start > exception.Finish ||
                exception.Shifts is null || exception.Shifts.Any(shift => shift is null || shift.FinishMinute == 1440) ||
                !MppPreview.IsSupportedCalendarException(exception)))
        {
            throw new InvalidDataException("The schedule manifest has incomplete or unsupported calendars.");
        }
    }

    private static bool SupportedDay(DesktopWeekday day) => day.Working
        ? ValidShift(day.Start1, day.Finish1) &&
            ((day.Start2 is null && day.Finish2 is null) || (ValidShift(day.Start2, day.Finish2) && day.Finish1 <= day.Start2))
        : day.Start1 is null && day.Finish1 is null && day.Start2 is null && day.Finish2 is null;

    private static bool ValidShift(int? start, int? finish) => start is >= 0 and < 1440 &&
        finish is > 0 and < 1440 && start < finish;

    private static bool TextAvailable(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool LocalMinute(DateTime? value) => value is null ||
        value.Value.Kind == DateTimeKind.Unspecified && value.Value.Ticks % TimeSpan.TicksPerMinute == 0;

    private static MppSourceSnapshot NormalizeForComparison(MppSourceSnapshot snapshot, bool beforeCalculation, bool dateOnly)
    {
        var model = snapshot.Model;
        var positions = snapshot.Positions.OrderBy(position => position.RowId).ToArray();
        var taskIds = positions.Select((position, index) => (position.TaskUniqueId, Id: index + 1))
            .ToDictionary(position => position.TaskUniqueId, position => position.Id);
        var resourceIds = model.Resources.Select((resource, index) => (resource.UniqueId, Id: index + 1))
            .ToDictionary(resource => resource.UniqueId, resource => resource.Id);
        return snapshot with
        {
            Positions = positions.Select((position, index) => new MppTaskPosition(index + 1, index + 1,
                position.ParentUniqueId is { } parent ? taskIds[parent] : null)).ToArray(),
            Model = model with
            {
                Tasks = model.Tasks.Select(task => task with
                {
                    UniqueId = taskIds[task.UniqueId],
                    // Desk stores the summary's dates. Project derives its duration from its calendar.
                    Schedule = dateOnly && task.Summary ? task.Schedule with { DurationMinutes = null } : task.Schedule,
                    Progress = beforeCalculation && task.Summary
                        ? task.Progress with { ActualDates = null } : task.Progress,
                }).OrderBy(task => task.UniqueId).ToArray(),
                Resources = model.Resources.Select(resource => resource with { UniqueId = resourceIds[resource.UniqueId] }).ToArray(),
                Dependencies = model.Dependencies.Select(link => link with
                {
                    FromUniqueId = taskIds[link.FromUniqueId], ToUniqueId = taskIds[link.ToUniqueId],
                }).OrderBy(link => link.FromUniqueId).ThenBy(link => link.ToUniqueId).ToArray(),
                Assignments = model.Assignments.Select(assignment => assignment with
                {
                    TaskUniqueId = taskIds[assignment.TaskUniqueId], ResourceUniqueId = resourceIds[assignment.ResourceUniqueId],
                }).OrderBy(assignment => assignment.TaskUniqueId).ThenBy(assignment => assignment.ResourceUniqueId)
                    .Select((assignment, index) => assignment with { UniqueId = index + 1 }).ToArray(),
                Weekdays = model.Weekdays.OrderBy(day => day.Calendar, StringComparer.Ordinal).ThenBy(day => day.Day).ToArray(),
                Exceptions = model.Exceptions.OrderBy(exception => exception.Calendar, StringComparer.Ordinal)
                    .ThenBy(exception => exception.Start).ThenBy(exception => exception.Finish)
                    .ThenBy(exception => exception.Name, StringComparer.Ordinal).ToArray(),
            },
        };
    }
}
