using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TaskMovePosition
{
    [JsonConstructor]
    public TaskMovePosition(string taskId, string? parentTaskId, int rowId, int outlineLevel, string wbs)
    {
        TaskId = taskId;
        ParentTaskId = parentTaskId;
        RowId = rowId;
        OutlineLevel = outlineLevel;
        Wbs = wbs;
    }

    public string TaskId { get; }
    public string? ParentTaskId { get; }
    public int RowId { get; }
    public int OutlineLevel { get; }
    public string Wbs { get; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class TaskMoveSummaryProgress
{
    public string TaskId { get; set; } = "";
    [JsonRequired]
    public int WorkMinutes { get; set; }
    [JsonRequired]
    public int ActualWorkMinutes { get; set; }
    [JsonRequired]
    public int PercentWorkComplete { get; set; }
    [JsonRequired]
    public string? ActualStart { get; set; }
    [JsonRequired]
    public string? ActualFinish { get; set; }
    [JsonRequired]
    public bool Milestone { get; set; }
}

public sealed class TaskMovePreview
{
    internal TaskMovePreview(ExchangeClient.TaskMoveIntent intent, long validUntil, string previewToken,
        TaskMovePosition[] positions, string[] summaryTaskIds)
    {
        Intent = intent;
        ValidUntil = validUntil;
        PreviewToken = previewToken;
        Positions = Array.AsReadOnly(positions);
        SummaryTaskIds = Array.AsReadOnly(summaryTaskIds);
    }

    internal ExchangeClient.TaskMoveIntent Intent { get; }
    internal string PreviewToken { get; }
    public long ValidUntil { get; }
    public IReadOnlyList<TaskMovePosition> Positions { get; }
    public IReadOnlyList<string> SummaryTaskIds { get; }
}

public sealed partial class ExchangeClient
{
    public async Task<TaskMovePreview> PreviewManagedTaskMoveAsync(ManagedPlanSnapshot plan, Guid batchId, string taskId,
        string? parentTaskId, string? beforeTaskId, CancellationToken token = default)
    {
        if (plan?.Snapshot is null)
            throw new ArgumentException("A managed plan is required.", nameof(plan));
        var projectId = plan.Snapshot.ProjectId;
        ValidateManagedSnapshot(plan, projectId, plan.PlanId);
        if (plan.TaskMoveScheduleRevisionId is not { } scheduleRevisionId)
            throw new ExchangeException(403, "task_move_disabled");

        var profile = plan.EffectiveProfile;
        var intent = new TaskMoveIntent
        {
            PlanId = plan.PlanId, SiteId = plan.SiteId, UserId = plan.UserId, BatchId = batchId,
            ProfileId = profile.ProfileId, ProfileVersion = profile.ProfileVersion, ProfileHash = profile.ProfileHash,
            BaseRevision = plan.Snapshot.Revision, ScheduleRevisionId = scheduleRevisionId, TaskId = taskId,
            ParentTaskId = parentTaskId, BeforeTaskId = beforeTaskId,
        };
        ValidateMoveIntent(intent, plan.PlanId, batchId);
        var visible = new HashSet<string>(plan.Snapshot.Tasks.Select(task => task.TaskId), StringComparer.Ordinal);
        if (!visible.Contains(taskId) || (parentTaskId is not null && !visible.Contains(parentTaskId)) ||
            (beforeTaskId is not null && !visible.Contains(beforeTaskId)))
            throw new ArgumentException("All tasks in the move must belong to the visible plan.");

        var request = new Dictionary<string, object> { ["project_id"] = projectId, ["intent"] = intent };
        var result = await SendAsync<TaskMovePreviewResponse>(HttpMethod.Post, "managed_move.preview_task_move", request, token)
            .ConfigureAwait(false);
        if (result.ValidUntil <= 0 || !ProfileDigest.IsMatch(result.PreviewToken ?? "") ||
            result.SummaryTaskIds is null || result.SummaryTaskIds.Any(id => !visible.Contains(id) || id == taskId) ||
            result.SummaryTaskIds.Distinct(StringComparer.Ordinal).Count() != result.SummaryTaskIds.Length ||
            !MatchesMovePositions(result.Positions, visible, intent))
            throw new ExchangeException(502, "invalid_task_move_preview");
        return new TaskMovePreview(intent, result.ValidUntil, result.PreviewToken!, result.Positions!, result.SummaryTaskIds);
    }

    public static string PrepareManagedTaskMove(TaskMovePreview preview, IReadOnlyList<DurationScheduleChange> summaryChanges) =>
        PrepareManagedTaskMove(preview, summaryChanges, null);

    public static string PrepareManagedTaskMove(TaskMovePreview preview, IReadOnlyList<DurationScheduleChange> summaryChanges,
        IReadOnlyList<TaskMoveSummaryProgress>? summaryProgress)
    {
        if (preview is null)
            throw new ArgumentNullException(nameof(preview));
        if (!ValidSummaryChanges(summaryChanges) || summaryChanges.Any(row => !preview.SummaryTaskIds.Contains(row.TaskId)))
            throw new ArgumentException("The candidate has an invalid summary change outside the preview.", nameof(summaryChanges));
        if (!ValidSummaryProgress(summaryProgress) ||
            summaryProgress?.Any(row => !preview.SummaryTaskIds.Contains(row.TaskId)) == true)
            throw new ArgumentException("The candidate has invalid summary progress outside the preview.", nameof(summaryProgress));
        return JsonSerializer.Serialize(new TaskMoveCommand
        {
            Intent = preview.Intent, PreviewToken = preview.PreviewToken, ValidUntil = preview.ValidUntil,
            SummaryChanges = summaryChanges,
            SummaryProgress = summaryProgress is { Count: > 0 } ? summaryProgress : null,
        }, Json);
    }

    public async Task<BatchReceipt> ApplyManagedTaskMoveAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadMoveCommand(projectId, planId, batchId, frozenCommand);
        var request = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed_move.apply_task_move", request, token)
            .ConfigureAwait(false);
        return ConfirmTaskMoveReceipt(receipt, command, frozenCommand);
    }

    public async Task<BatchReceipt?> GetManagedTaskMoveReceiptAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadMoveCommand(projectId, planId, batchId, frozenCommand);
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : ConfirmTaskMoveReceipt(receipt, command, frozenCommand);
    }

    private static bool MatchesMovePositions(TaskMovePosition[]? positions, HashSet<string> remaining, TaskMoveIntent intent)
    {
        if (positions is null || positions.Length != remaining.Count || positions.Length > 5000)
            return false;
        var ancestors = new List<string>();
        for (var index = 0; index < positions.Length; index++)
        {
            var row = positions[index];
            if (row is null || !remaining.Remove(row.TaskId) || row.RowId != index + 1 ||
                row.OutlineLevel < 1 || row.OutlineLevel > ancestors.Count + 1 || row.Wbs is null)
                return false;
            var parentDepth = row.OutlineLevel - 1;
            var parent = parentDepth == 0 ? null : ancestors[parentDepth - 1];
            if (row.ParentTaskId != parent)
                return false;
            ancestors.RemoveRange(parentDepth, ancestors.Count - parentDepth);
            ancestors.Add(row.TaskId);
        }
        var moved = positions.Single(row => row.TaskId == intent.TaskId);
        var next = positions.Skip(moved.RowId).FirstOrDefault(row => row.OutlineLevel <= moved.OutlineLevel);
        return moved.ParentTaskId == intent.ParentTaskId &&
            (next?.ParentTaskId == moved.ParentTaskId ? next?.TaskId : null) == intent.BeforeTaskId;
    }

    private static bool ValidSummaryChanges(IReadOnlyList<DurationScheduleChange>? changes) =>
        changes is { Count: <= 5000 } &&
        changes.All(row => row is not null && CatalogSnapshot.ValidValue(row.TaskId) &&
            ValidPeriod(row.Start, row.Finish, allowBlank: false) && row.DurationMinutes is >= 0 &&
            row.PercentComplete is not (< 0 or > 100)) &&
        changes.Select(row => row.TaskId).Distinct(StringComparer.Ordinal).Count() == changes.Count;

    private static bool ValidSummaryProgress(IReadOnlyList<TaskMoveSummaryProgress>? progress) => progress is null ||
        progress.Count <= 5000 && progress.All(row => row is not null && CatalogSnapshot.ValidValue(row.TaskId) &&
            row.ActualWorkMinutes >= 0 && row.ActualWorkMinutes <= row.WorkMinutes &&
            row.PercentWorkComplete is >= 0 and <= 100 &&
            ValidPeriod(row.ActualStart, row.ActualFinish ?? row.ActualStart, allowBlank: true)) &&
        progress.Select(row => row.TaskId).Distinct(StringComparer.Ordinal).Count() == progress.Count;

    internal static TaskMoveCommand ReadMoveCommand(string projectId, Guid planId, Guid batchId, string frozenCommand)
    {
        if (!CatalogSnapshot.ValidValue(projectId))
            throw new ArgumentException("A project ID is required.", nameof(projectId));
        var command = JsonSerializer.Deserialize<TaskMoveCommand>(frozenCommand, Json);
        if (command?.Intent is not { } intent || command.ValidUntil <= 0 || !ProfileDigest.IsMatch(command.PreviewToken ?? "") ||
            !ValidSummaryChanges(command.SummaryChanges) || !ValidSummaryProgress(command.SummaryProgress))
            throw new ArgumentException("A complete frozen task move is required.", nameof(frozenCommand));
        ValidateMoveIntent(intent, planId, batchId);
        return command;
    }

    private static void ValidateMoveIntent(TaskMoveIntent intent, Guid planId, Guid batchId)
    {
        if (intent.SchemaVersion != SchemaVersion || intent.PlanId != planId || planId == Guid.Empty ||
            intent.BatchId != batchId || batchId == Guid.Empty || intent.ScheduleRevisionId == Guid.Empty ||
            !CatalogSnapshot.ValidValue(intent.SiteId) || !CatalogSnapshot.ValidValue(intent.UserId) ||
            !ProfileIdentifier.IsMatch(intent.ProfileId ?? "") || intent.ProfileVersion < 1 ||
            !ProfileDigest.IsMatch(intent.ProfileHash ?? "") || !ProfileDigest.IsMatch(intent.BaseRevision ?? "") ||
            !CatalogSnapshot.ValidValue(intent.TaskId) || intent.TaskId == intent.ParentTaskId || intent.TaskId == intent.BeforeTaskId ||
            (intent.ParentTaskId is not null && !CatalogSnapshot.ValidValue(intent.ParentTaskId)) ||
            (intent.BeforeTaskId is not null && !CatalogSnapshot.ValidValue(intent.BeforeTaskId)))
            throw new ArgumentException("The task move does not match the managed plan and batch.");
    }

    internal static BatchReceipt ConfirmTaskMoveReceipt(BatchReceipt receipt, TaskMoveCommand command, string frozenCommand)
    {
        var intent = command.Intent;
        CheckManagedReceipt(receipt, intent.BatchId, frozenCommand);
        if (receipt.Applied != 1 || receipt.Assignment is not null || receipt.CreatedTask is not null ||
            receipt.Deletion is not null || !ProfileDigest.IsMatch(receipt.Revision) || receipt.Revision == intent.BaseRevision ||
            receipt.ScheduleRevisionId is not { } revision || revision == Guid.Empty || revision == intent.ScheduleRevisionId)
            throw new ExchangeException(409, "task_move_receipt_mismatch");
        return receipt;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskMoveIntent
    {
        [JsonRequired]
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
        [JsonRequired]
        public string? ParentTaskId { get; set; }
        [JsonRequired]
        public string? BeforeTaskId { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class TaskMovePreviewResponse
    {
        public long ValidUntil { get; set; }
        public string? PreviewToken { get; set; }
        public TaskMovePosition[]? Positions { get; set; }
        public string[]? SummaryTaskIds { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskMoveCommand
    {
        public TaskMoveIntent Intent { get; set; } = null!;
        public long ValidUntil { get; set; }
        public string PreviewToken { get; set; } = "";
        public IReadOnlyList<DurationScheduleChange> SummaryChanges { get; set; } = null!;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<TaskMoveSummaryProgress>? SummaryProgress { get; set; }
    }
}
