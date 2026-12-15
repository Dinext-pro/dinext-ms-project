using System;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public enum DurationChangeState { Prepared, CandidateSaved, Submitted, ReceiptStored, Completed, Discarded }

public sealed class DurationChange
{
    public Guid BatchId { get; }
    public DurationChangeState State { get; }
    public PlanCheckpoint OriginalCheckpoint { get; }
    public string OriginalSha256 { get; }
    public PlanCheckpoint? CandidateCheckpoint { get; }
    public string? CandidateSha256 { get; }
    public string? RequestJson { get; }
    public BatchReceipt? Receipt { get; }
    public string? ConflictCode { get; }
    public DurationConflictResolution? Resolution { get; }

    internal DurationChange(Guid batchId, DurationChangeState state, PlanCheckpoint originalCheckpoint,
        string originalSha256, PlanCheckpoint? candidateCheckpoint, string? candidateSha256, string? requestJson,
        BatchReceipt? receipt, string? conflictCode, DurationConflictResolution? resolution)
    {
        BatchId = batchId;
        State = state;
        OriginalCheckpoint = originalCheckpoint;
        OriginalSha256 = originalSha256;
        CandidateCheckpoint = candidateCheckpoint;
        CandidateSha256 = candidateSha256;
        RequestJson = requestJson;
        Receipt = receipt;
        ConflictCode = conflictCode;
        Resolution = resolution;
    }
}

public sealed partial class ScopedJournal
{
    public DurationChange? ReadPendingDurationChange()
    {
        using var connection = Open();
        return ReadDurationChange(connection, null, null);
    }

    public void BeginDurationChange(Guid batchId, PlanCheckpoint original, string originalSha256)
    {
        if (batchId == Guid.Empty)
            throw new ArgumentException("A batch ID is required.", nameof(batchId));
        RequireSha256(originalSha256);
        Write((connection, transaction) =>
        {
            RequireSavedStructureSource(connection, transaction, original, "duration_edits_pending");
            var inserted = Execute(connection, transaction, """
                INSERT INTO duration_changes (scope, batch_id, state, original_checkpoint, original_sha256)
                VALUES ($scope, $id, $state, $original, $hash) ON CONFLICT DO NOTHING
                """, ("$id", Id(batchId)), ("$state", DurationChangeState.Prepared),
                ("$original", Pack(original)), ("$hash", originalSha256));
            if (inserted != 1)
                throw new JournalException("batch_key_conflict");
            return true;
        });
    }

    public void SaveDurationCandidate(Guid batchId, PlanCheckpoint candidate, string digest, string request)
    {
        RequireSha256(digest);
        var intent = ExchangeClient.ReadDurationIntent(Scope.ProjectId, ManagedPlanId, batchId, request);
        if (intent.SiteId != Scope.Site || intent.UserId != Scope.User)
            throw new ArgumentException("The duration command belongs to another user or site.", nameof(request));
        Write((connection, transaction) =>
        {
            var pending = RequireDurationChange(connection, transaction, batchId);
            if (pending.CandidateCheckpoint?.Matches(candidate) == true && pending.CandidateSha256 == digest &&
                pending.RequestJson == request)
                return true;
            if (pending.State != DurationChangeState.Prepared || candidate.Id == pending.OriginalCheckpoint.Id ||
                candidate.Fingerprint == pending.OriginalCheckpoint.Fingerprint || digest == pending.OriginalSha256)
                throw new JournalException("duration_candidate_changed");
            Execute(connection, transaction, """
                UPDATE duration_changes SET candidate_checkpoint = $candidate, candidate_sha256 = $hash,
                    request_json = $request, state = $state WHERE scope = $scope AND batch_id = $id
                """, ("$candidate", Pack(candidate)), ("$hash", digest), ("$request", request),
                ("$state", DurationChangeState.CandidateSaved), ("$id", Id(batchId)));
            return true;
        });
    }

    internal bool MarkDurationSubmitted(Guid batchId) => Write((connection, transaction) =>
    {
        var pending = RequireDurationChange(connection, transaction, batchId);
        if (pending.ConflictCode is not null)
            throw new JournalException("duration_conflict_pending");
        if (pending.State == DurationChangeState.Submitted)
            return false;
        if (pending.State != DurationChangeState.CandidateSaved)
            throw new JournalException("duration_candidate_missing");
        SetDurationState(connection, transaction, batchId, DurationChangeState.Submitted);
        return true;
    });

    internal void RecordDurationConflict(Guid batchId, string code) => Write((connection, transaction) =>
    {
        var pending = RequireDurationChange(connection, transaction, batchId);
        if (pending.State != DurationChangeState.Submitted || pending.Receipt is not null ||
            (pending.ConflictCode is not null && pending.ConflictCode != code))
            throw new JournalException("duration_outcome_changed");
        return Execute(connection, transaction, """
            UPDATE duration_changes SET conflict_code = $code WHERE scope = $scope AND batch_id = $id
            """, ("$code", code), ("$id", Id(batchId)));
    });

    internal void RecordDurationReceipt(Guid batchId, BatchReceipt receipt) => Write((connection, transaction) =>
    {
        var pending = RequireDurationChange(connection, transaction, batchId);
        var request = pending.RequestJson ?? throw new JournalException("duration_candidate_missing");
        var intent = ExchangeClient.ReadDurationIntent(Scope.ProjectId, ManagedPlanId, batchId, request);
        ExchangeClient.ConfirmDurationReceipt(receipt, intent, request);
        if (pending.Receipt is { } existing && Pack(existing) == Pack(receipt))
            return true;
        if (pending.State != DurationChangeState.Submitted || pending.ConflictCode is not null)
            throw new JournalException("duration_outcome_changed");
        Execute(connection, transaction, """
            UPDATE duration_changes SET receipt_json = $receipt, state = $state WHERE scope = $scope AND batch_id = $id
            """, ("$receipt", Pack(receipt)), ("$state", DurationChangeState.ReceiptStored), ("$id", Id(batchId)));
        return true;
    });

    public void CompleteDurationChange(Guid batchId, PlanCheckpoint observed) => Write((connection, transaction) =>
    {
        var pending = RequireDurationChange(connection, transaction, batchId);
        if (pending.State is not (DurationChangeState.ReceiptStored or DurationChangeState.Completed) || pending.Receipt is null)
            throw new JournalException("duration_receipt_missing");
        if (pending.CandidateCheckpoint?.Matches(observed) != true)
            throw new JournalException("checkpoint_mismatch");
        if (pending.State == DurationChangeState.Completed)
            return true;
        CommitStructuralCheckpoint(connection, transaction, pending.OriginalCheckpoint, observed);
        SetDurationState(connection, transaction, batchId, DurationChangeState.Completed);
        return true;
    });

    public void DiscardDurationChange(Guid batchId) => Write((connection, transaction) =>
    {
        var pending = RequireDurationChange(connection, transaction, batchId);
        if (pending.State == DurationChangeState.Discarded)
            return true;
        if (pending.Resolution is not null)
            throw new JournalException("duration_resolution_pending");
        if (pending.State is not (DurationChangeState.Prepared or DurationChangeState.CandidateSaved) &&
            !(pending.State == DurationChangeState.Submitted && pending.ConflictCode is not null))
            throw new JournalException("duration_outcome_unknown");
        SetDurationState(connection, transaction, batchId, DurationChangeState.Discarded);
        return true;
    });

    private DurationChange RequireDurationChange(SqliteConnection connection, SqliteTransaction transaction, Guid batchId) =>
        ReadDurationChange(connection, transaction, batchId) ?? throw new JournalException("duration_change_missing");

    private DurationChange? ReadDurationChange(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        using var command = Command(connection, transaction, """
            SELECT batch_id, state, original_checkpoint, original_sha256, candidate_checkpoint, candidate_sha256,
                request_json, receipt_json, conflict_code, resolution_json
            FROM duration_changes WHERE scope = $scope AND (($id IS NULL AND state < $completed) OR batch_id = $id)
            """, ("$id", batchId is { } id ? Id(id) : null), ("$completed", DurationChangeState.Completed));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        return new DurationChange(Guid.Parse(reader.GetString(0)), (DurationChangeState)reader.GetInt32(1),
            Unpack<PlanCheckpoint>(reader.GetString(2)), reader.GetString(3),
            Optional(4) is { } candidate ? Unpack<PlanCheckpoint>(candidate) : null, Optional(5), Optional(6),
            Optional(7) is { } receipt ? Unpack<BatchReceipt>(receipt) : null, Optional(8),
            Optional(9) is { } resolution ? Unpack<DurationConflictResolution>(resolution) : null);
    }

    private void SetDurationState(SqliteConnection connection, SqliteTransaction transaction, Guid batchId,
        DurationChangeState state) => Execute(connection, transaction,
        "UPDATE duration_changes SET state = $state WHERE scope = $scope AND batch_id = $id",
        ("$state", state), ("$id", Id(batchId)));

    private const string DurationChangeMigration = """
        CREATE TABLE duration_changes (
            scope TEXT NOT NULL REFERENCES plans(scope),
            batch_id TEXT NOT NULL,
            state INTEGER NOT NULL CHECK (state BETWEEN 0 AND 5),
            original_checkpoint TEXT NOT NULL,
            original_sha256 TEXT NOT NULL,
            candidate_checkpoint TEXT,
            candidate_sha256 TEXT,
            request_json TEXT,
            receipt_json TEXT,
            conflict_code TEXT,
            PRIMARY KEY (scope, batch_id)
        );
        CREATE UNIQUE INDEX pending_duration_change ON duration_changes (scope) WHERE state < 4;
        PRAGMA user_version = 12;
        """;
}
