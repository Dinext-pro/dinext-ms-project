using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

public sealed partial class ExchangeClient
{
    public async Task<string> PrepareManagedTaskCreationAsync(ManagedPlanSnapshot plan, int taskUid, Guid clientTaskId,
        string title, Guid batchId, CancellationToken token = default)
    {
        if (plan?.Snapshot is null || taskUid <= 0 || clientTaskId == Guid.Empty || batchId == Guid.Empty ||
            clientTaskId == batchId || !CatalogSnapshot.ValidValue(title))
            throw new ArgumentException("A managed plan, new task identity, and valid title are required.");
        var projectId = plan.Snapshot.ProjectId;
        ValidateManagedSnapshot(plan, projectId, plan.PlanId);
        var profile = plan.EffectiveProfile;
        if (!plan.CanWriteProject || !profile.Profile.AllowTaskCreation)
            throw new ExchangeException(403, "task_creation_disabled");

        var intent = new TaskCreationIntent
        {
            PlanId = plan.PlanId, ProfileId = profile.ProfileId, ProfileVersion = profile.ProfileVersion,
            ProfileHash = profile.ProfileHash, BaseRevision = plan.Snapshot.Revision, BatchId = batchId,
            ClientTaskId = clientTaskId, TaskUid = taskUid, Title = title,
            SiteId = plan.SiteId, UserId = plan.UserId,
        };
        var request = new Dictionary<string, object> { ["project_id"] = projectId, ["intent"] = intent };
        var preview = await SendAsync<TaskCreationPreview>(HttpMethod.Post, "managed_creation.preview_task_creation",
            request, token).ConfigureAwait(false);
        if (preview.ValidUntil <= 0 || !ProfileDigest.IsMatch(preview.PreviewToken ?? ""))
            throw new ExchangeException(502, "invalid_creation_preview");
        return JsonSerializer.Serialize(new TaskCreationCommand
        {
            Intent = intent, ValidUntil = preview.ValidUntil, PreviewToken = preview.PreviewToken!,
        }, Json);
    }

    public async Task<BatchReceipt> ApplyManagedTaskCreationAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadCreationCommand(projectId, planId, batchId, frozenCommand);
        var request = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed_creation.apply_task_creation",
            request, token).ConfigureAwait(false);
        return ConfirmCreationReceipt(receipt, command, frozenCommand);
    }

    public async Task<BatchReceipt?> GetManagedTaskCreationReceiptAsync(string projectId, Guid planId, Guid batchId,
        string frozenCommand, CancellationToken token = default)
    {
        var command = ReadCreationCommand(projectId, planId, batchId, frozenCommand);
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : ConfirmCreationReceipt(receipt, command, frozenCommand);
    }

    internal static TaskCreationCommand ReadCreationCommand(string projectId, Guid planId, Guid batchId, string frozenCommand)
    {
        if (string.IsNullOrWhiteSpace(projectId) || planId == Guid.Empty || batchId == Guid.Empty)
            throw new ArgumentException("Project, plan and batch IDs are required.");
        var command = JsonSerializer.Deserialize<TaskCreationCommand>(frozenCommand, Json);
        if (command?.Intent is not { } intent || intent.PlanId != planId || intent.BatchId != batchId ||
            intent.TaskUid <= 0 || intent.ClientTaskId == Guid.Empty || intent.ClientTaskId == batchId ||
            string.IsNullOrWhiteSpace(intent.SiteId) || string.IsNullOrWhiteSpace(intent.UserId) ||
            !CatalogSnapshot.ValidValue(intent.Title) || !ProfileDigest.IsMatch(intent.BaseRevision) ||
            command.ValidUntil <= 0 || !ProfileDigest.IsMatch(command.PreviewToken ?? ""))
            throw new ArgumentException("The frozen task creation does not match the plan and batch.", nameof(frozenCommand));
        return command;
    }

    internal static BatchReceipt ConfirmCreationReceipt(BatchReceipt receipt, TaskCreationCommand command, string frozenCommand)
    {
        var intent = command.Intent;
        CheckManagedReceipt(receipt, intent.BatchId, frozenCommand);
        if (receipt.Applied != 1 || !ProfileDigest.IsMatch(receipt.Revision) || receipt.Revision == intent.BaseRevision ||
            receipt.Deletion is not null || receipt.CreatedTask is not { } created ||
            created.TaskUid != intent.TaskUid || created.ClientTaskId != intent.ClientTaskId ||
            !CatalogSnapshot.ValidValue(created.TaskId) || !CatalogSnapshot.ValidValue(created.Creation) ||
            !CatalogSnapshot.ValidValue(created.Version))
            throw new ExchangeException(409, "creation_receipt_mismatch");
        return receipt;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskCreationIntent
    {
        public Guid PlanId { get; set; }
        public string ProfileId { get; set; } = "";
        public int ProfileVersion { get; set; }
        public string ProfileHash { get; set; } = "";
        public string BaseRevision { get; set; } = "";
        public Guid BatchId { get; set; }
        public Guid ClientTaskId { get; set; }
        public int TaskUid { get; set; }
        public string Title { get; set; } = "";
        public string SiteId { get; set; } = "";
        public string UserId { get; set; } = "";
    }

    private sealed class TaskCreationPreview
    {
        public long ValidUntil { get; set; }
        public string? PreviewToken { get; set; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class TaskCreationCommand
    {
        public TaskCreationIntent Intent { get; set; } = null!;
        public long ValidUntil { get; set; }
        public string PreviewToken { get; set; } = "";
    }
}
