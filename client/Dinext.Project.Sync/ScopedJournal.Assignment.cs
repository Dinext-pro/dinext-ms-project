using System;
using System.Collections.Generic;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public enum AssignmentState { Prepared, CandidateSaved, Submitted, ReceiptStored, Completed, Discarded }

public sealed class AssignmentEntry
{
    public Guid BatchId { get; }
    public AssignmentState State { get; }
    public PlanCheckpoint OriginalCheckpoint { get; }
    public string OriginalSha256 { get; }
    public PlanCheckpoint? CandidateCheckpoint { get; }
    public string? CandidateSha256 { get; }
    public string? RequestJson { get; }
    public BatchReceipt? Receipt { get; }
    public bool QueuedOffline { get; }
    public string? ConflictCode { get; }
    public Guid? SourceConflictBatchId { get; }

    internal AssignmentEntry(Guid batchId, AssignmentState state, PlanCheckpoint originalCheckpoint,
        string originalSha256, PlanCheckpoint? candidateCheckpoint, string? candidateSha256, string? requestJson,
        BatchReceipt? receipt, bool queuedOffline, string? conflictCode, Guid? sourceConflictBatchId)
    {
        BatchId = batchId;
        State = state;
        OriginalCheckpoint = originalCheckpoint;
        OriginalSha256 = originalSha256;
        CandidateCheckpoint = candidateCheckpoint;
        CandidateSha256 = candidateSha256;
        RequestJson = requestJson;
        Receipt = receipt;
        QueuedOffline = queuedOffline;
        ConflictCode = conflictCode;
        SourceConflictBatchId = sourceConflictBatchId;
    }
}

public sealed partial class ScopedJournal
{
    public AssignmentEntry? ReadPendingAssignment()
    {
        using var connection = Open();
        return ReadAssignment(connection, null, null);
    }

    public AssignmentEntry? ReadAssignment(Guid batchId)
    {
        using var connection = Open();
        return ReadAssignment(connection, null, batchId);
    }

    public IReadOnlyList<BatchReceipt> ReadAssignmentsAwaitingCapacity()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT receipt_json FROM assignment_changes
            WHERE scope = $scope AND state = $completed AND capacity_checked = 0 ORDER BY rowid
            """, ("$completed", AssignmentState.Completed));
        using var reader = command.ExecuteReader();
        var receipts = new List<BatchReceipt>();
        while (reader.Read())
            receipts.Add(Unpack<BatchReceipt>(reader.GetString(0)));
        return receipts;
    }

    public void CompleteAssignmentCapacityCheck(Guid batchId) => Write((connection, transaction) =>
    {
        var changed = Execute(connection, transaction, """
            UPDATE assignment_changes SET capacity_checked = 1
            WHERE scope = $scope AND batch_id = $id AND state = $completed
            """, ("$id", Id(batchId)), ("$completed", AssignmentState.Completed));
        if (changed != 1)
            throw new JournalException("assignment_receipt_missing");
        return true;
    });

    public void BeginAssignment(Guid batchId, PlanCheckpoint original, string originalSha256) =>
        BeginAssignment(batchId, original, originalSha256, queuedOffline: false);

    public void BeginAssignment(Guid batchId, PlanCheckpoint original, string originalSha256, bool queuedOffline)
    {
        if (batchId == Guid.Empty)
            throw new ArgumentException("A batch ID is required.", nameof(batchId));
        RequireSha256(originalSha256);
        Write((connection, transaction) =>
        {
            RequireSavedStructureSource(connection, transaction, original, "assignment_edits_pending");
            var inserted = Execute(connection, transaction, """
                INSERT INTO assignment_changes
                    (scope, batch_id, state, original_checkpoint, original_sha256, queued_offline)
                VALUES ($scope, $id, $state, $original, $sha, $queued)
                ON CONFLICT DO NOTHING
                """, ("$id", Id(batchId)), ("$state", AssignmentState.Prepared), ("$original", Pack(original)),
                ("$sha", originalSha256), ("$queued", queuedOffline));
            if (inserted != 1)
                throw new JournalException("batch_key_conflict");
            return true;
        });
    }

    public void SaveAssignmentCandidate(Guid batchId, PlanCheckpoint checkpoint, string sha256, string frozenRequest)
    {
        RequireSha256(sha256);
        var command = ExchangeClient.ReadAssignmentIntent(Scope.ProjectId, ManagedPlanId, batchId, frozenRequest);
        if (command.SiteId != Scope.Site || command.UserId != Scope.User)
            throw new ArgumentException("The assignment command belongs to another user or site.", nameof(frozenRequest));
        Write((connection, transaction) =>
        {
            var pending = RequireAssignment(connection, transaction, batchId);
            if (pending.QueuedOffline && command.ResourceBinding is null)
                throw new ArgumentException("The offline assignment requires a verified resource binding.", nameof(frozenRequest));
            if (pending.CandidateCheckpoint?.Matches(checkpoint) == true && pending.CandidateSha256 == sha256 &&
                pending.RequestJson == frozenRequest &&
                pending.State is AssignmentState.CandidateSaved or AssignmentState.Submitted or AssignmentState.ReceiptStored)
                return true;
            if (pending.State != AssignmentState.Prepared)
                throw new JournalException("assignment_candidate_changed");
            if (pending.OriginalCheckpoint.Id == checkpoint.Id ||
                pending.OriginalCheckpoint.Fingerprint == checkpoint.Fingerprint || pending.OriginalSha256 == sha256)
                throw new JournalException("checkpoint_mismatch");
            Execute(connection, transaction, """
                UPDATE assignment_changes SET candidate_checkpoint = $checkpoint, candidate_sha256 = $sha,
                    request_json = $request, state = $state WHERE scope = $scope AND batch_id = $id
                """, ("$checkpoint", Pack(checkpoint)), ("$sha", sha256), ("$request", frozenRequest),
                ("$state", AssignmentState.CandidateSaved), ("$id", Id(batchId)));
            return true;
        });
    }

    public bool MarkAssignmentSubmitted(Guid batchId) => Write((connection, transaction) =>
    {
        var pending = RequireAssignment(connection, transaction, batchId);
        if (pending.ConflictCode is not null)
            throw new JournalException("assignment_conflict_pending");
        if (pending.State == AssignmentState.Submitted)
            return false;
        if (pending.State != AssignmentState.CandidateSaved)
            throw new JournalException("assignment_candidate_missing");
        SetAssignmentState(connection, transaction, batchId, AssignmentState.Submitted);
        return true;
    });

    internal void RecordAssignmentConflict(Guid batchId, string code) => Write((connection, transaction) =>
    {
        var pending = RequireAssignment(connection, transaction, batchId);
        if (pending.State != AssignmentState.Submitted || !pending.QueuedOffline ||
            pending.ConflictCode is { } previous && previous != code)
            throw new JournalException("assignment_conflict_changed");
        Execute(connection, transaction, """
            UPDATE assignment_changes SET conflict_code = $code WHERE scope = $scope AND batch_id = $id
            """, ("$id", Id(batchId)), ("$code", code));
        if (pending.SourceConflictBatchId is { } sourceId)
        {
            SetAssignmentState(connection, transaction, batchId, AssignmentState.Discarded);
            var restored = Execute(connection, transaction, """
                UPDATE assignment_changes SET conflict_code = $code, state = $submitted
                WHERE scope = $scope AND batch_id = $id AND state = $discarded AND conflict_code IS NOT NULL
                    AND receipt_json IS NULL
                """, ("$id", Id(sourceId)), ("$code", code), ("$submitted", AssignmentState.Submitted),
                ("$discarded", AssignmentState.Discarded));
            if (restored != 1)
                throw new JournalException("assignment_conflict_changed");
        }
        return true;
    });

    public void ResolveAssignmentConflict(Guid rejectedBatchId, Guid batchId, PlanCheckpoint candidate,
        string candidateSha256, string frozenRequest)
    {
        RequireSha256(candidateSha256);
        var resolved = ExchangeClient.ReadAssignmentIntent(Scope.ProjectId, ManagedPlanId, batchId, frozenRequest);
        var decision = resolved.Resolution;
        if (decision is null || resolved.SiteId != Scope.Site || resolved.UserId != Scope.User || batchId == rejectedBatchId)
            throw new ArgumentException("The resolution must be a new command in the original scope.", nameof(frozenRequest));

        Write((connection, transaction) =>
        {
            var rejected = RequireAssignment(connection, transaction, rejectedBatchId);
            if (!rejected.QueuedOffline || rejected.ConflictCode is null || rejected.State != AssignmentState.Submitted ||
                rejected.RequestJson is null)
                throw new JournalException("assignment_conflict_changed");
            var original = ExchangeClient.ReadAssignmentIntent(Scope.ProjectId, ManagedPlanId, rejectedBatchId, rejected.RequestJson);
            if (resolved.TaskId != original.TaskId || resolved.RoleId != original.RoleId || resolved.OpId == original.OpId ||
                resolved.ResourceBinding != original.ResourceBinding || resolved.ScheduleRevisionId != original.ScheduleRevisionId ||
                resolved.Assignment.TaskUniqueId != original.Assignment.TaskUniqueId ||
                resolved.Assignment.ResourceUniqueId != original.Assignment.ResourceUniqueId ||
                (!decision.KeepCurrent && resolved.Assignment.WorkMinutes != original.Assignment.WorkMinutes))
                throw new JournalException("assignment_conflict_changed");

            var plan = ReadPlan(connection, transaction);
            EnsureNoPendingSave(plan);
            if (!plan.Checkpoint.Matches(rejected.OriginalCheckpoint) || candidate.Id == plan.Checkpoint.Id ||
                candidate.Fingerprint == plan.Checkpoint.Fingerprint || candidateSha256 == rejected.OriginalSha256)
                throw new JournalException("checkpoint_mismatch");

            SetAssignmentState(connection, transaction, rejectedBatchId, AssignmentState.Discarded);
            var inserted = Execute(connection, transaction, """
                INSERT INTO assignment_changes
                    (scope, batch_id, state, original_checkpoint, original_sha256, candidate_checkpoint,
                    candidate_sha256, request_json, queued_offline, source_conflict_batch_id)
                VALUES ($scope, $id, $state, $original, $originalSha, $candidate, $candidateSha, $request, 1, $source)
                ON CONFLICT DO NOTHING
                """, ("$id", Id(batchId)), ("$state", AssignmentState.CandidateSaved), ("$original", Pack(plan.Checkpoint)),
                ("$originalSha", rejected.OriginalSha256), ("$candidate", Pack(candidate)), ("$candidateSha", candidateSha256),
                ("$request", frozenRequest), ("$source", Id(rejectedBatchId)));
            if (inserted != 1)
                throw new JournalException("batch_key_conflict");
            return true;
        });
    }

    public void RecordAssignmentReceipt(Guid batchId, BatchReceipt receipt) => Write((connection, transaction) =>
    {
        var pending = RequireAssignment(connection, transaction, batchId);
        var request = pending.RequestJson ?? throw new JournalException("assignment_candidate_missing");
        var command = ExchangeClient.ReadAssignmentIntent(Scope.ProjectId, ManagedPlanId, batchId, request);
        ExchangeClient.ConfirmAssignmentReceipt(receipt, command, request);
        if (pending.Receipt is { } previous && Pack(previous) == Pack(receipt))
            return true;
        if (pending.State != AssignmentState.Submitted || pending.ConflictCode is not null)
            throw new JournalException("assignment_receipt_changed");
        Execute(connection, transaction, """
            UPDATE assignment_changes SET receipt_json = $receipt, state = $state WHERE scope = $scope AND batch_id = $id
            """, ("$receipt", Pack(receipt)), ("$state", AssignmentState.ReceiptStored), ("$id", Id(batchId)));
        return true;
    });

    public void CompleteAssignment(Guid batchId, PlanCheckpoint observed) => Write((connection, transaction) =>
    {
        var pending = RequireAssignment(connection, transaction, batchId);
        if (pending.State is not (AssignmentState.ReceiptStored or AssignmentState.Completed) || pending.Receipt is null)
            throw new JournalException("assignment_receipt_missing");
        if (pending.CandidateCheckpoint?.Matches(observed) != true)
            throw new JournalException("checkpoint_mismatch");
        if (pending.State == AssignmentState.Completed)
            return true;
        CommitStructuralCheckpoint(connection, transaction, pending.OriginalCheckpoint, observed);
        SetAssignmentState(connection, transaction, batchId, AssignmentState.Completed);
        return true;
    });

    public void DiscardAssignment(Guid batchId) => DiscardAssignment(batchId, serverRejected: false);

    internal void DiscardRejectedAssignment(Guid batchId) => DiscardAssignment(batchId, serverRejected: true);

    private void DiscardAssignment(Guid batchId, bool serverRejected) => Write((connection, transaction) =>
    {
        var pending = RequireAssignment(connection, transaction, batchId);
        if (pending.State == AssignmentState.Discarded)
            return true;
        if (!(pending.State is AssignmentState.Prepared or AssignmentState.CandidateSaved ||
            (serverRejected || pending.ConflictCode is not null) && pending.State == AssignmentState.Submitted))
            throw new JournalException("assignment_outcome_unknown");
        SetAssignmentState(connection, transaction, batchId, AssignmentState.Discarded);
        return true;
    });

    private AssignmentEntry RequireAssignment(SqliteConnection connection, SqliteTransaction transaction, Guid batchId) =>
        ReadAssignment(connection, transaction, batchId) ?? throw new JournalException("assignment_missing");

    private AssignmentEntry? ReadAssignment(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        using var command = Command(connection, transaction, """
            SELECT batch_id, state, original_checkpoint, original_sha256, candidate_checkpoint, candidate_sha256,
                request_json, receipt_json, queued_offline, conflict_code, source_conflict_batch_id
            FROM assignment_changes WHERE scope = $scope AND (($id IS NULL AND state < $completed) OR batch_id = $id)
            """, ("$id", batchId is { } id ? Id(id) : null), ("$completed", AssignmentState.Completed));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new AssignmentEntry(Guid.Parse(reader.GetString(0)), (AssignmentState)reader.GetInt32(1),
            Unpack<PlanCheckpoint>(reader.GetString(2)), reader.GetString(3),
            reader.IsDBNull(4) ? null : Unpack<PlanCheckpoint>(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : Unpack<BatchReceipt>(reader.GetString(7)), reader.GetBoolean(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : Guid.Parse(reader.GetString(10)));
    }

    private void SetAssignmentState(SqliteConnection connection, SqliteTransaction transaction, Guid batchId,
        AssignmentState state) => Execute(connection, transaction,
        "UPDATE assignment_changes SET state = $state WHERE scope = $scope AND batch_id = $id",
        ("$state", state), ("$id", Id(batchId)));

    private const string AssignmentMigration = """
        CREATE TABLE assignment_changes (
            scope TEXT NOT NULL REFERENCES plans(scope),
            batch_id TEXT NOT NULL,
            state INTEGER NOT NULL CHECK (state BETWEEN 0 AND 5),
            original_checkpoint TEXT NOT NULL,
            original_sha256 TEXT NOT NULL,
            candidate_checkpoint TEXT,
            candidate_sha256 TEXT,
            request_json TEXT,
            receipt_json TEXT,
            PRIMARY KEY (scope, batch_id)
        );
        CREATE UNIQUE INDEX pending_assignment ON assignment_changes (scope) WHERE state < 4;
        PRAGMA user_version = 8;
        """;

    private const string AssignmentCapacityMigration = """
        ALTER TABLE assignment_changes ADD COLUMN capacity_checked INTEGER NOT NULL DEFAULT 0 CHECK (capacity_checked IN (0, 1));
        PRAGMA user_version = 9;
        """;

    private const string OfflineAssignmentMigration = """
        ALTER TABLE assignment_changes ADD COLUMN queued_offline INTEGER NOT NULL DEFAULT 0 CHECK (queued_offline IN (0, 1));
        PRAGMA user_version = 10;
        """;

    private const string AssignmentConflictMigration = """
        ALTER TABLE assignment_changes ADD COLUMN conflict_code TEXT;
        PRAGMA user_version = 11;
        """;

    private const string AssignmentResolutionSourceMigration = """
        ALTER TABLE assignment_changes ADD COLUMN source_conflict_batch_id TEXT;
        PRAGMA user_version = 14;
        """;
}
