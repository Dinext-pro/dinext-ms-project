using System;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed class ManagedTaskDeletionOutbox
{
    private readonly ScopedJournal _journal;
    private readonly ExchangeClient _client;
    private readonly Func<CancellationToken, Task>? _authorizeSend;

    public ManagedTaskDeletionOutbox(ScopedJournal journal, ExchangeClient client,
        Func<CancellationToken, Task>? authorizeSend = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _authorizeSend = authorizeSend;
    }

    public async Task<BatchReceipt> SendAsync(CancellationToken token = default)
    {
        var pending = _journal.ReadPendingTaskDeletion() ?? throw new JournalException("task_deletion_missing");
        var projectId = _journal.Scope.ProjectId;
        var planId = _journal.TaskDeletionPlanId;
        if (pending.Receipt is { } recorded)
        {
            var command = ExchangeClient.ReadDeletionCommand(projectId, planId, pending.BatchId, pending.RequestJson);
            return ExchangeClient.ConfirmDeletionReceipt(recorded, command, pending.RequestJson);
        }

        BatchReceipt? receipt = null;
        if (pending.State == TaskDeletionState.Submitted)
            receipt = await _client.GetManagedTaskDeletionReceiptAsync(projectId, planId, pending.BatchId,
                pending.RequestJson, token).ConfigureAwait(false);
        if (receipt is null)
        {
            if (_authorizeSend is not null)
                await _authorizeSend(token).ConfigureAwait(false);
            var firstSubmission = _journal.MarkTaskDeletionSubmitted(pending.BatchId);
            try
            {
                receipt = await _client.ApplyManagedTaskDeletionAsync(projectId, planId, pending.BatchId,
                    pending.RequestJson, token).ConfigureAwait(false);
            }
            catch (ExchangeException error) when (RejectedAfterReceiptLookup(error) &&
                (firstSubmission || error.Code == "preview_expired"))
            {
                _journal.DiscardRejectedTaskDeletion(pending.BatchId);
                throw;
            }
        }
        _journal.RecordTaskDeletionReceipt(pending.BatchId, receipt);
        return receipt;
    }

    // After an unknown outcome, the locked expiry check also blocks an earlier POST still waiting to apply.
    private static bool RejectedAfterReceiptLookup(ExchangeException error) => error.HasServerCode &&
        ((error.StatusCode == 409 && error.Code is "stale_revision" or "stale_task" or "stale_project" or
            "policy_changed" or "preview_changed" or "preview_expired" or "task_deletion_protected" or
            "task_name_series_changed" or "task_name_series_unsupported") ||
         (error.StatusCode == 403 && error.Code is "task_not_deletable" or "native_write_forbidden" or
             "task_deletion_disabled") ||
         (error.StatusCode == 422 && error.Code == "native_write_rejected"));
}
