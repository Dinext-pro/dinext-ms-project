using System.Text.Json;

namespace Dinext.Project.DesktopProbe;

internal sealed record DraftTask(Guid TaskId, string Name);
internal sealed record DraftManifest(Guid RevisionId, DraftTask[] Tasks);
internal sealed record DraftTaskBinding(Guid TaskId, int UniqueId);
internal sealed record DraftTaskFields(int UniqueId, string? StartText, string? FinishText, string? DurationText);
internal sealed record DraftReadback(string? DocumentTitle, string ProjectCalendar, DesktopSchedule Model, DraftTaskFields[] Fields,
    DateTime? ProjectStart = null, DateTime? ProjectFinish = null, bool ScheduleFromStart = true);

internal static class DraftMpp
{
    public const string Kind = "draft";
    public const string Title = "Черновик";
    public const int SchemaVersion = 1;

    public static DraftManifest Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        RequireProperties(root, "schemaVersion", "kind", "revisionId", "tasks");
        var version = root.GetProperty("schemaVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != SchemaVersion ||
            ReadString(root, "kind") != Kind)
        {
            throw new InvalidDataException("Expected the draft manifest with schema version 1.");
        }

        var revisionId = ReadUuid(root, "revisionId");
        var rows = root.GetProperty("tasks");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
            throw new InvalidDataException("The draft manifest must contain a nonempty tasks array.");
        var ids = new HashSet<Guid>();
        var tasks = new List<DraftTask>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            RequireProperties(row, "taskId", "name");
            var taskId = ReadUuid(row, "taskId");
            var name = ReadString(row, "name");
            if (string.IsNullOrWhiteSpace(name) || !ids.Add(taskId))
                throw new InvalidDataException("Each draft task needs a name and a unique taskId.");
            tasks.Add(new(taskId, name));
        }
        return new DraftManifest(revisionId, tasks.ToArray());
    }

    private static void RequireProperties(JsonElement item, params string[] properties)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Expected a JSON object in the draft manifest.");
        var remaining = properties.ToHashSet(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
        {
            if (!remaining.Remove(property.Name))
                throw new InvalidDataException($"Unsupported or duplicate draft manifest field '{property.Name}'.");
        }
        if (remaining.Count != 0)
            throw new InvalidDataException($"Missing draft manifest fields {string.Join(", ", remaining.Order())}.");
    }

    private static string ReadString(JsonElement item, string property)
    {
        var value = item.GetProperty(property);
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Draft manifest field '{property}' must contain a string.");
        return value.GetString()!;
    }

    private static Guid ReadUuid(JsonElement item, string property)
    {
        if (!Guid.TryParseExact(ReadString(item, property), "D", out var id) || id == Guid.Empty)
            throw new InvalidDataException($"Draft manifest field '{property}' must contain a nonempty UUID.");
        return id;
    }

    public static DraftTaskBinding[] CheckReadback(DraftManifest manifest, DraftReadback preview)
    {
        if (preview.DocumentTitle != Title)
            throw new InvalidDataException("Draft MPP document title changed.");
        var model = preview.Model;
        if (model.StatusDate is not null || model.Dependencies.Length != 0 || model.Assignments.Length != 0 ||
            model.Resources.Length != 0 || model.Exceptions.Length != 0)
        {
            throw new InvalidDataException("Draft MPP contains status dates, links, assignments, resources, or calendar exceptions.");
        }
        if (model.Tasks.Length != manifest.Tasks.Length || preview.Fields.Length != manifest.Tasks.Length)
            throw new InvalidDataException("Draft MPP task count differs from the manifest.");

        var bindings = new List<DraftTaskBinding>(manifest.Tasks.Length);
        var uids = new HashSet<int>();
        for (var index = 0; index < manifest.Tasks.Length; index++)
        {
            var expected = manifest.Tasks[index];
            var task = model.Tasks[index];
            var fields = preview.Fields[index];
            if (task.Name != expected.Name || task.UniqueId != fields.UniqueId || task.UniqueId <= 0 || !uids.Add(task.UniqueId) ||
                task.OutlineLevel != 1 || !task.Manual || task.Summary || task.Milestone)
            {
                throw new InvalidDataException($"Draft MPP task {expected.TaskId} did not retain its name or flat manual task mode.");
            }
            if (task.Schedule is not { Start: null, Finish: null, DurationMinutes: null or 0 } ||
                !string.IsNullOrEmpty(fields.StartText) || !string.IsNullOrEmpty(fields.FinishText) ||
                !string.IsNullOrEmpty(fields.DurationText))
            {
                throw new InvalidDataException($"Draft MPP task {expected.TaskId} has scheduling values. " +
                    $"Start={(task.Schedule.Start.HasValue ? "set" : "unset")}, Finish={(task.Schedule.Finish.HasValue ? "set" : "unset")}, " +
                    $"DurationMinutes={task.Schedule.DurationMinutes?.ToString() ?? "unset"}, " +
                    $"StartText={DescribeScheduleText(fields.StartText)}, FinishText={DescribeScheduleText(fields.FinishText)}, " +
                    $"DurationText={DescribeScheduleText(fields.DurationText)}.");
            }
            if (task.Calendar is not null || task.Constraint is not { Type: null or 0, Date: null, Deadline: null } ||
                task.Baseline is not { Start: null, Finish: null, WorkMinutes: null or 0 } ||
                task.Progress is not { WorkMinutes: null or 0, ActualWorkMinutes: null or 0,
                    PercentComplete: null or 0, PercentWorkComplete: null or 0 })
            {
                throw new InvalidDataException($"Draft MPP task {expected.TaskId} has a calendar, constraint, baseline, or progress.");
            }
            bindings.Add(new(expected.TaskId, task.UniqueId));
        }
        return bindings.ToArray();
    }

    private static string DescribeScheduleText(string? value) => value switch
    {
        null => "null",
        "" => "empty",
        "NA" or "N/A" or "НД" or "Н/Д" or "?" => $"'{value}'",
        _ => $"nonempty ({value.Length} characters)",
    };
}
