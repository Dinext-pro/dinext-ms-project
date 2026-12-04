using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public enum ManagedTitleDeliveryStatus
{
    NoBatch,
    ReceiptStored,
    AuthenticationRequired,
    AccessDenied,
    Deferred,
    Conflict,
}

public sealed class ManagedTitleDelivery
{
    public ManagedTitleDeliveryStatus Status { get; }
    public Guid? BatchId { get; }
    public string? Code { get; }
    public TimeSpan? RetryAfter { get; }

    internal ManagedTitleDelivery(ManagedTitleDeliveryStatus status, Guid? batchId = null, string? code = null,
        TimeSpan? retryAfter = null)
    {
        Status = status;
        BatchId = batchId;
        Code = code;
        RetryAfter = retryAfter;
    }
}

public sealed class ManagedTitleOutbox
{
    private readonly ScopedJournal _journal;
    private readonly ExchangeClient _client;
    private readonly PlanScope _scope;
    private readonly Guid _planId;

    /// <summary>Authorization must be the managed snapshot obtained with the same authenticated client.</summary>
    public ManagedTitleOutbox(ScopedJournal journal, ExchangeClient client, ManagedPlanSnapshot authorization)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        if (authorization is null)
            throw new ArgumentNullException(nameof(authorization));
        if (authorization.PlanId == Guid.Empty || authorization.Snapshot is null)
            throw new ArgumentException("A managed plan snapshot is required.", nameof(authorization));

        _planId = authorization.PlanId;
        _scope = new PlanScope(authorization.SiteId, authorization.UserId, authorization.Snapshot.ProjectId, _planId.ToString("D"));
        if (!_journal.IsForScope(_scope))
            throw new JournalException("managed_outbox_scope_mismatch");
    }

    /// <summary>Attempts one explicit delivery. A stored receipt remains open until confirmed after local application.</summary>
    public async Task<ManagedTitleDelivery> SendAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var batch = _journal.ReadOpenBatch();
        if (batch is null || batch.State != BatchState.Pending)
            return StoredOutcome(batch);

        var operationCount = CheckRequestScope(batch);
        var applying = false;
        try
        {
            // A pending package can already have reached the server, including after a crash.
            var receipt = await _client.GetManagedReceiptAsync(_scope.ProjectId, _planId, batch.BatchId, batch.RequestJson, token)
                .ConfigureAwait(false);
            if (receipt is null)
            {
                var current = _journal.ReadBatch(batch.BatchId);
                if (current?.State != BatchState.Pending)
                    return StoredOutcome(current);
                applying = true;
                receipt = await _client.ApplyManagedAsync(_scope.ProjectId, _planId, batch.BatchId, batch.RequestJson, token)
                    .ConfigureAwait(false);
            }
            if (receipt.Applied != operationCount)
                return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.Deferred, batch.BatchId, "invalid_receipt");

            _journal.RecordTitleReceipt(receipt);
            return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.ReceiptStored, batch.BatchId);
        }
        catch (ExchangeException error)
        {
            return HandleExchangeFailure(batch.BatchId, error, applying);
        }
        catch (HttpRequestException)
        {
            return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.Deferred, batch.BatchId, "transport_failed");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.Deferred, batch.BatchId, "transport_timeout");
        }
    }

    private int CheckRequestScope(FrozenBatch batch)
    {
        using var request = JsonDocument.Parse(batch.RequestJson);
        if (!ScopedJournal.PropertyStringMatches(request.RootElement, "siteId", _scope.Site) ||
            !ScopedJournal.PropertyStringMatches(request.RootElement, "userId", _scope.User))
            throw new JournalException("managed_batch_scope_mismatch");
        if (!request.RootElement.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array ||
            operations.GetArrayLength() < 1 || operations.GetArrayLength() > batch.OperationIds.Count)
            throw new JournalException("batch_request_mismatch");
        return operations.GetArrayLength();
    }

    private ManagedTitleDelivery HandleExchangeFailure(Guid batchId, ExchangeException error, bool applying)
    {
        // Only a definitive response to the apply request can authorize a new version of the batch.
        if ((error.Code is "stale_revision" or "stale_task") && (!applying || error.StatusCode != 409))
            return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.Deferred, batchId, error.Code, error.RetryAfter);
        if (error.Code == "receipt_payload_mismatch" || (error.HasServerCode && !string.IsNullOrWhiteSpace(error.Code) &&
            (error.StatusCode is 409 or 422 ||
             (error.StatusCode == 404 && error.Code is "profile_not_available" or "profile_version_missing"))))
        {
            _journal.RecordConflict(batchId, error.Code);
            return new ManagedTitleDelivery(ManagedTitleDeliveryStatus.Conflict, batchId, error.Code);
        }
        var status = error.StatusCode switch
        {
            401 => ManagedTitleDeliveryStatus.AuthenticationRequired,
            403 => ManagedTitleDeliveryStatus.AccessDenied,
            _ => ManagedTitleDeliveryStatus.Deferred,
        };
        return new ManagedTitleDelivery(status, batchId, error.Code, error.RetryAfter);
    }

    private static ManagedTitleDelivery StoredOutcome(FrozenBatch? batch) => batch?.State switch
    {
        BatchState.ReceiptStored => new(ManagedTitleDeliveryStatus.ReceiptStored, batch.BatchId),
        BatchState.Conflict => new(ManagedTitleDeliveryStatus.Conflict, batch.BatchId, batch.ConflictCode),
        _ => new(ManagedTitleDeliveryStatus.NoBatch),
    };
}
