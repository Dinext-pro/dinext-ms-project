using System;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed class ManagedDurationOutbox
{
    private readonly ScopedJournal journal;
    private readonly ExchangeClient client;
    private readonly Func<CancellationToken, Task> authorize;

    public ManagedDurationOutbox(ScopedJournal journal, ExchangeClient client,
        Func<CancellationToken, Task>? authorize = null)
    {
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
        this.client = client ?? throw new ArgumentNullException(nameof(client));
        this.authorize = authorize ?? (_ => Task.CompletedTask);
    }

    public async Task<BatchReceipt> SendAsync(CancellationToken token = default)
    {
        var pending = journal.ReadPendingDurationChange() ?? throw new JournalException("duration_change_missing");
        if (pending.ConflictCode is not null)
            throw new JournalException("duration_conflict_pending");
        var request = pending.RequestJson ?? throw new JournalException("duration_candidate_missing");
        var project = journal.Scope.ProjectId;
        var plan = journal.ManagedPlanId;
        if (pending.Receipt is { } stored)
        {
            var intent = ExchangeClient.ReadDurationIntent(project, plan, pending.BatchId, request);
            return ExchangeClient.ConfirmDurationReceipt(stored, intent, request);
        }

        await authorize(token).ConfigureAwait(false);
        BatchReceipt? receipt = null;
        if (pending.State == DurationChangeState.Submitted)
            receipt = await client.GetManagedDurationReceiptAsync(project, plan, pending.BatchId, request, token).ConfigureAwait(false);
        if (receipt is null)
        {
            var firstSubmission = journal.MarkDurationSubmitted(pending.BatchId);
            try
            {
                receipt = await client.ApplyManagedDurationAsync(project, plan, pending.BatchId, request, token).ConfigureAwait(false);
            }
            catch (ExchangeException error) when (ConfirmedRejection(error, firstSubmission))
            {
                journal.RecordDurationConflict(pending.BatchId, error.Code);
                throw;
            }
        }
        journal.RecordDurationReceipt(pending.BatchId, receipt);
        return receipt;
    }

    private static bool ConfirmedRejection(ExchangeException error, bool firstSubmission) =>
        error.HasServerCode &&
        ((error.StatusCode == 409 && error.Code is "stale_revision" or "stale_schedule_revision" or "policy_changed") ||
         (firstSubmission && (error.StatusCode == 422 || error.StatusCode == 403 && error.Code is
             "duration_change_disabled" or "task_not_editable" or "native_write_forbidden")));
}
