using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DurationOptions
{
    public Guid ScheduleRevisionId { get; set; }
    public IReadOnlyList<string> EditableTaskIds { get; set; } = null!;
    public IReadOnlyList<string> EditableStartTaskIds { get; set; } = null!;
    public IReadOnlyList<string> EditableFinishTaskIds { get; set; } = null!;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DurationScheduleChange
{
    public string TaskId { get; set; } = "";
    public string? Start { get; set; }
    public string? Finish { get; set; }
    public int? DurationMinutes { get; set; }
    public bool? Critical { get; set; }
    public int? TotalSlackMinutes { get; set; }
    public int? FreeSlackMinutes { get; set; }
    public int? PercentComplete { get; set; }
}

public sealed partial class ExchangeClient
{
    private static bool ValidDurationOptions(DurationOptions options, ManagedPlanSnapshot plan, HashSet<string> visible)
    {
        bool Subset(IReadOnlyList<string>? tasks) => tasks is not null &&
            tasks.All(visible.Contains) && tasks.Distinct(StringComparer.Ordinal).Count() == tasks.Count;

        return plan.CanWriteProject && plan.EffectiveProfile.Profile.AllowDurationChanges &&
            options.ScheduleRevisionId != Guid.Empty && options.EditableTaskIds is { Count: > 0 } &&
            Subset(options.EditableTaskIds) && Subset(options.EditableStartTaskIds) && Subset(options.EditableFinishTaskIds);
    }

    public static string PrepareManagedDuration(ManagedPlanSnapshot plan, Guid batchId, string taskId, int minutes,
        string projectStart, string projectFinish, IReadOnlyList<DurationScheduleChange> changes)
    {
        ValidateManagedSnapshot(plan, plan.Snapshot.ProjectId, plan.PlanId);
        var options = plan.DurationOptions;
        var visible = new HashSet<string>(plan.Snapshot.Tasks.Select(task => task.TaskId), StringComparer.Ordinal);
        if (options is null || !options.EditableTaskIds.Contains(taskId) ||
            changes.Any(row => row is null || !visible.Contains(row.TaskId)))
            throw new ArgumentException("The duration change is outside the current plan authority.");

        var intent = new DurationIntent
        {
            PlanId = plan.PlanId, SiteId = plan.SiteId, UserId = plan.UserId, BatchId = batchId,
            ProfileId = plan.EffectiveProfile.ProfileId, ProfileVersion = plan.EffectiveProfile.ProfileVersion,
            ProfileHash = plan.EffectiveProfile.ProfileHash, BaseRevision = plan.Snapshot.Revision,
            ScheduleRevisionId = options.ScheduleRevisionId, TaskId = taskId, DurationMinutes = minutes,
            ProjectStart = projectStart, ProjectFinish = projectFinish, Changes = changes,
        };
        ValidateDurationIntent(intent, plan.PlanId, batchId);
        return JsonSerializer.Serialize(intent, Json);
    }

    public async Task<BatchReceipt> ApplyManagedDurationAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadDurationIntent(projectId, planId, batchId, frozenCommand);
        var body = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed_duration.apply_duration", body, token)
            .ConfigureAwait(false);
        return ConfirmDurationReceipt(receipt, intent, frozenCommand);
    }

    public async Task<BatchReceipt?> GetManagedDurationReceiptAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadDurationIntent(projectId, planId, batchId, frozenCommand);
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : ConfirmDurationReceipt(receipt, intent, frozenCommand);
    }

    internal static DurationIntent ReadDurationIntent(string projectId, Guid planId, Guid batchId, string command)
    {
        if (!CatalogSnapshot.ValidValue(projectId))
            throw new ArgumentException("A project ID is required.", nameof(projectId));
        var intent = JsonSerializer.Deserialize<DurationIntent>(command, Json);
        ValidateDurationIntent(intent, planId, batchId);
        return intent!;
    }

    private static void ValidateDurationIntent(DurationIntent? intent, Guid planId, Guid batchId)
    {
        if (intent is null || intent.SchemaVersion != SchemaVersion || intent.PlanId != planId || planId == Guid.Empty ||
            intent.BatchId != batchId || batchId == Guid.Empty || intent.ScheduleRevisionId == Guid.Empty ||
            !CatalogSnapshot.ValidValue(intent.SiteId) || !CatalogSnapshot.ValidValue(intent.UserId) ||
            !ProfileIdentifier.IsMatch(intent.ProfileId ?? "") || intent.ProfileVersion < 1 ||
            !ProfileDigest.IsMatch(intent.ProfileHash ?? "") || !ProfileDigest.IsMatch(intent.BaseRevision ?? "") ||
            !CatalogSnapshot.ValidValue(intent.TaskId) || intent.DurationMinutes <= 0 ||
            !ValidPeriod(intent.ProjectStart, intent.ProjectFinish, allowBlank: false) ||
            intent.Changes is not { Count: > 0 and <= 5000 } changes ||
            changes.Any(row => row is null || !CatalogSnapshot.ValidValue(row.TaskId) ||
                !ValidPeriod(row.Start, row.Finish, allowBlank: row.DurationMinutes is null) ||
                row.DurationMinutes < 0 || row.PercentComplete is < 0 or > 100) ||
            changes.Select(row => row.TaskId).Distinct(StringComparer.Ordinal).Count() != changes.Count ||
            !changes.Any(row => row.TaskId == intent.TaskId && row.DurationMinutes == intent.DurationMinutes))
            throw new ArgumentException("The frozen duration change does not match the managed plan and batch.");
    }

    private static bool ValidPeriod(string? start, string? finish, bool allowBlank)
    {
        if (allowBlank && start is null && finish is null)
            return true;
        return DateTime.TryParseExact(start, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) &&
            DateTime.TryParseExact(finish, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) &&
            first <= last;
    }

    internal static BatchReceipt ConfirmDurationReceipt(BatchReceipt receipt, DurationIntent intent, string command)
    {
        CheckManagedReceipt(receipt, intent.BatchId, command);
        if (receipt.Applied != 1 || receipt.Assignment is not null || receipt.CreatedTask is not null ||
            receipt.Deletion is not null || !ProfileDigest.IsMatch(receipt.Revision) || receipt.Revision == intent.BaseRevision ||
            receipt.ScheduleRevisionId is not { } revision || revision == Guid.Empty || revision == intent.ScheduleRevisionId)
            throw new ExchangeException(409, "duration_receipt_mismatch");
        return receipt;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class DurationIntent
    {
        public int SchemaVersion { get; set; } = ExchangeClient.SchemaVersion;
        public Guid PlanId { get; set; }
        public Guid BatchId { get; set; }
        public string SiteId { get; set; } = "";
        public string UserId { get; set; } = "";
        public string ProfileId { get; set; } = "";
        public int ProfileVersion { get; set; }
        public string ProfileHash { get; set; } = "";
        public string BaseRevision { get; set; } = "";
        public Guid ScheduleRevisionId { get; set; }
        public string TaskId { get; set; } = "";
        public int DurationMinutes { get; set; }
        public string ProjectStart { get; set; } = "";
        public string ProjectFinish { get; set; } = "";
        public IReadOnlyList<DurationScheduleChange> Changes { get; set; } = null!;
    }
}
