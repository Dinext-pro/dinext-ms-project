using System;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed class ManagedTaskCreationOutbox
{
    private readonly ScopedJournal _journal;
    private readonly ExchangeClient _client;
    private readonly Func<CancellationToken, Task> _authorizeSend;

    public ManagedTaskCreationOutbox(ScopedJournal journal, ExchangeClient client,
        Func<CancellationToken, Task>? authorizeSend = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _authorizeSend = authorizeSend ?? (_ => Task.CompletedTask);
    }

    public async Task<BatchReceipt> SendAsync(CancellationToken token = default)
    {
        var pending = _journal.ReadPendingTaskCreation() ?? throw new JournalException("task_creation_missing");
        var request = pending.RequestJson ?? throw new JournalException("task_creation_candidate_missing");
        var projectId = _journal.Scope.ProjectId;
        var planId = _journal.ManagedPlanId;
        if (pending.Receipt is { } recorded)
        {
            var command = ExchangeClient.ReadCreationCommand(projectId, planId, pending.BatchId, request);
            return ExchangeClient.ConfirmCreationReceipt(recorded, command, request);
        }

        BatchReceipt? receipt = null;
        if (pending.State == TaskCreationState.Submitted)
            receipt = await _client.GetManagedTaskCreationReceiptAsync(projectId, planId, pending.BatchId, request, token)
                .ConfigureAwait(false);
        if (receipt is null)
        {
            await _authorizeSend(token).ConfigureAwait(false);
            var firstSubmission = _journal.MarkTaskCreationSubmitted(pending.BatchId);
            try
            {
                receipt = await _client.ApplyManagedTaskCreationAsync(projectId, planId, pending.BatchId, request, token)
                    .ConfigureAwait(false);
            }
            catch (ExchangeException error) when (RejectedAfterReceiptLookup(error) &&
                (firstSubmission || error.Code == "preview_expired"))
            {
                _journal.DiscardRejectedTaskCreation(pending.BatchId);
                throw;
            }
        }
        _journal.RecordTaskCreationReceipt(pending.BatchId, receipt);
        return receipt;
    }

    // A locked expiry also rules out an earlier POST that may still be waiting to apply.
    private static bool RejectedAfterReceiptLookup(ExchangeException error) => error.HasServerCode &&
        ((error.StatusCode == 409 && error.Code is "stale_revision" or "stale_project" or
            "policy_changed" or "preview_changed" or "preview_expired" or "operation_already_applied") ||
         (error.StatusCode == 403 && error.Code is "task_creation_disabled" or "task_creation_forbidden" or
             "native_write_forbidden") ||
         (error.StatusCode == 422 && error.Code == "native_write_rejected"));
}
