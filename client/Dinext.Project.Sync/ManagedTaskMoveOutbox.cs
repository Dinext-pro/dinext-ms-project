using System;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed class ManagedTaskMoveOutbox
{
    private readonly ScopedJournal journal;
    private readonly ExchangeClient client;
    private readonly Func<CancellationToken, Task>? authorizeSend;

    public ManagedTaskMoveOutbox(ScopedJournal journal, ExchangeClient client,
        Func<CancellationToken, Task>? authorizeSend = null)
    {
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.authorizeSend = authorizeSend;
    }

    public async Task<BatchReceipt> SendAsync(CancellationToken token = default)
    {
        var move = journal.ReadPendingTaskMove() ?? throw new JournalException("task_move_missing");
        if (move.ConflictCode is not null)
            throw new JournalException("task_move_conflict_pending");
        var request = move.RequestJson ?? throw new JournalException("task_move_candidate_missing");
        var project = journal.Scope.ProjectId;
        var plan = journal.ManagedPlanId;
        if (move.Receipt is { } confirmed)
        {
            var command = ExchangeClient.ReadMoveCommand(project, plan, move.BatchId, request);
            return ExchangeClient.ConfirmTaskMoveReceipt(confirmed, command, request);
        }

        BatchReceipt? receipt = null;
        if (move.State == TaskMoveState.Submitted)
            receipt = await client.GetManagedTaskMoveReceiptAsync(project, plan, move.BatchId, request, token).ConfigureAwait(false);
        if (receipt is null)
        {
            if (authorizeSend is not null)
                await authorizeSend(token).ConfigureAwait(false);
            var first = journal.MarkTaskMoveSubmitted(move.BatchId);
            try
            {
                receipt = await client.ApplyManagedTaskMoveAsync(project, plan, move.BatchId, request, token).ConfigureAwait(false);
            }
            catch (ExchangeException error) when (ConfirmedRejection(error, first))
            {
                journal.RecordTaskMoveConflict(move.BatchId, error.Code);
                throw;
            }
        }
        journal.RecordTaskMoveReceipt(move.BatchId, receipt);
        return receipt;
    }

    private static bool ConfirmedRejection(ExchangeException error, bool first)
    {
        if (!error.HasServerCode)
            return false;
        // The server checks expiry inside the write scope, where it also rechecks the receipt.
        if (error.StatusCode == 409 && error.Code == "preview_expired")
            return true;
        return first && ((error.StatusCode == 409 && error.Code is "stale_revision" or "stale_schedule_revision" or
            "preview_changed" or "policy_changed" or "move_native_projection_changed") ||
            (error.StatusCode == 403 && error.Code is "task_move_disabled" or "task_not_editable" or "native_write_forbidden") ||
            (error.StatusCode == 422 && error.Code is "move_schedule_unverified" or "task_move_invalid_parent" or "native_write_rejected"));
    }
}
