using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

public sealed partial class ExchangeClient
{
    public async Task VerifyManagedIdentityAsync(string projectId, Guid planId, string siteId, string userId,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || planId == Guid.Empty ||
            string.IsNullOrWhiteSpace(siteId) || string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("A project, bound plan, site and user are required.");
        var path = "managed.identity?project_id=" + Encode(projectId) + "&plan_id=" + planId.ToString("D");
        var identity = await SendAsync<ManagedPlanIdentity>(HttpMethod.Get, path, null, token).ConfigureAwait(false);
        if (identity.ProjectId != projectId || identity.PlanId != planId || identity.SiteId != siteId || identity.UserId != userId)
            throw new ExchangeException(409, "plan_identity_mismatch");
    }

    public async Task<string> PrepareManagedTaskDeletionAsync(ManagedPlanSnapshot plan, string taskId, Guid batchId,
        CancellationToken token = default)
    {
        if (plan?.Snapshot is null || string.IsNullOrWhiteSpace(taskId) || batchId == Guid.Empty)
            throw new ArgumentException("A managed snapshot, task and batch are required.");
        var projectId = plan.Snapshot.ProjectId;
        ValidateManagedSnapshot(plan, projectId, plan.PlanId);
        var profile = plan.EffectiveProfile;
        if (!plan.CanWriteProject || !profile.Profile.AllowTaskDeletion)
            throw new ExchangeException(403, "task_deletion_disabled");
        var task = plan.Snapshot.Tasks.SingleOrDefault(row => row.TaskId == taskId);
        if (task is null)
            throw new ArgumentException("The selected task is missing from the managed snapshot.", nameof(taskId));
        var intent = new TaskDeletionIntent
        {
            PlanId = plan.PlanId, ProfileId = profile.ProfileId, ProfileVersion = profile.ProfileVersion,
            ProfileHash = profile.ProfileHash, BaseRevision = plan.Snapshot.Revision, TaskId = taskId,
            ExpectedVersion = task.Version, BatchId = batchId,
        };
        var request = new Dictionary<string, object> { ["project_id"] = projectId, ["intent"] = intent };
        var preview = await SendAsync<TaskDeletionPreview>(HttpMethod.Post, "managed_structure.preview_task_deletion",
            request, token).ConfigureAwait(false);
        if (preview.Deletion is not { } deletion || preview.ValidUntil <= 0 ||
            !ProfileDigest.IsMatch(preview.PreviewToken ?? "") || string.IsNullOrWhiteSpace(deletion.Creation) ||
            deletion.TaskId != intent.TaskId || deletion.PreviousVersion != intent.ExpectedVersion)
        {
            throw new ExchangeException(502, "invalid_deletion_preview");
        }
        return JsonSerializer.Serialize(new TaskDeletionCommand
        {
            Intent = intent, Creation = deletion.Creation, ValidUntil = preview.ValidUntil, PreviewToken = preview.PreviewToken!,
        }, Json);
    }

    public async Task<BatchReceipt> ApplyManagedTaskDeletionAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadDeletionCommand(projectId, planId, batchId, frozenCommand);
        var request = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed_structure.apply_task_deletion", request,
            token).ConfigureAwait(false);
        return ConfirmDeletionReceipt(receipt, command, frozenCommand);
    }

    public async Task<BatchReceipt?> GetManagedTaskDeletionReceiptAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadDeletionCommand(projectId, planId, batchId, frozenCommand);
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : ConfirmDeletionReceipt(receipt, command, frozenCommand);
    }

    internal static TaskDeletionCommand ReadDeletionCommand(string projectId, Guid planId, Guid batchId, string frozenCommand)
    {
        if (string.IsNullOrWhiteSpace(projectId) || planId == Guid.Empty || batchId == Guid.Empty)
            throw new ArgumentException("Project, plan and batch IDs are required.");
        var command = JsonSerializer.Deserialize<TaskDeletionCommand>(frozenCommand, Json);
        if (command?.Intent is not { } intent || intent.PlanId != planId || intent.BatchId != batchId ||
            string.IsNullOrWhiteSpace(command.Creation) || string.IsNullOrWhiteSpace(intent.TaskId) ||
            string.IsNullOrWhiteSpace(intent.ExpectedVersion) || command.ValidUntil <= 0 ||
            !ProfileDigest.IsMatch(command.PreviewToken ?? ""))
        {
            throw new ArgumentException("The frozen deletion does not match the requested plan and batch.", nameof(frozenCommand));
        }
        return command;
    }

    internal static BatchReceipt ConfirmDeletionReceipt(BatchReceipt receipt, TaskDeletionCommand command, string frozenCommand)
    {
        CheckManagedReceipt(receipt, command.Intent.BatchId, frozenCommand);
        if (receipt.Applied != 1 || !ProfileDigest.IsMatch(receipt.Revision) || receipt.Revision == command.Intent.BaseRevision ||
            receipt.CreatedTask is not null || receipt.Deletion is not { } deleted || deleted.Creation != command.Creation ||
            deleted.TaskId != command.Intent.TaskId || deleted.PreviousVersion != command.Intent.ExpectedVersion)
        {
            throw new ExchangeException(409, "deletion_receipt_mismatch");
        }
        return receipt;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskDeletionIntent
    {
        public Guid PlanId { get; set; }
        public string ProfileId { get; set; } = "";
        public int ProfileVersion { get; set; }
        public string ProfileHash { get; set; } = "";
        public string BaseRevision { get; set; } = "";
        public string TaskId { get; set; } = "";
        public string ExpectedVersion { get; set; } = "";
        public Guid BatchId { get; set; }
    }

    private sealed class TaskDeletionPreview
    {
        public DeletedTask? Deletion { get; set; }
        public long ValidUntil { get; set; }
        public string? PreviewToken { get; set; }
    }

    private sealed class ManagedPlanIdentity
    {
        public string? ProjectId { get; set; }
        public Guid PlanId { get; set; }
        public string? SiteId { get; set; }
        public string? UserId { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskDeletionCommand
    {
        public TaskDeletionIntent Intent { get; set; } = null!;
        public string Creation { get; set; } = "";
        public long ValidUntil { get; set; }
        public string PreviewToken { get; set; } = "";
    }
}
