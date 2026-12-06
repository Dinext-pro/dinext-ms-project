using System;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed class ManagedAssignmentOutbox
{
    private readonly ScopedJournal _journal;
    private readonly ExchangeClient _client;
    private readonly Func<CancellationToken, Task> _authorizeSend;

    public ManagedAssignmentOutbox(ScopedJournal journal, ExchangeClient client,
        Func<CancellationToken, Task>? authorizeSend = null)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _authorizeSend = authorizeSend ?? (_ => Task.CompletedTask);
    }

    public async Task<BatchReceipt> SendAsync(CancellationToken token = default)
    {
        var pending = _journal.ReadPendingAssignment() ?? throw new JournalException("assignment_missing");
        var request = pending.RequestJson ?? throw new JournalException("assignment_candidate_missing");
        var projectId = _journal.Scope.ProjectId;
        var planId = _journal.ManagedPlanId;
        if (pending.Receipt is { } stored)
        {
            var intent = ExchangeClient.ReadAssignmentIntent(projectId, planId, pending.BatchId, request);
            return ExchangeClient.ConfirmAssignmentReceipt(stored, intent, request);
        }

        BatchReceipt? receipt = null;
        if (pending.State == AssignmentState.Submitted)
            receipt = await _client.GetManagedAssignmentReceiptAsync(projectId, planId, pending.BatchId, request, token)
                .ConfigureAwait(false);
        if (receipt is null)
        {
            await _authorizeSend(token).ConfigureAwait(false);
            var firstSubmission = _journal.MarkAssignmentSubmitted(pending.BatchId);
            try
            {
                receipt = await _client.ApplyManagedAssignmentAsync(projectId, planId, pending.BatchId, request, token)
                    .ConfigureAwait(false);
            }
            catch (ExchangeException error) when (firstSubmission && RejectedWithoutWrite(error))
            {
                _journal.DiscardRejectedAssignment(pending.BatchId);
                throw;
            }
        }
        _journal.RecordAssignmentReceipt(pending.BatchId, receipt);
        return receipt;
    }

    private static bool RejectedWithoutWrite(ExchangeException error) => error.HasServerCode &&
        ((error.StatusCode == 409 && error.Code is "stale_revision" or "stale_project" or "stale_schedule_revision" or
            "policy_changed" or "assignment_task_mismatch" or "assignment_worker_unbound" or "assignment_already_present") ||
         (error.StatusCode == 403 && error.Code is "assignment_command_disabled" or "native_write_forbidden") ||
         (error.StatusCode == 422 && error.Code is "native_write_rejected" or "assignment_schedule_unsupported" or
            "assignment_period_outside_task" or "assignment_period_unverified"));
}
