using System;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public enum TaskMoveState { Prepared, CandidateSaved, Submitted, ReceiptStored, Completed, Discarded }

public sealed class TaskMoveEntry
{
    internal TaskMoveEntry(Guid batchId, TaskMoveState state, PlanCheckpoint original, string originalSha256,
        PlanCheckpoint? candidate, string? candidateSha256, string? command, BatchReceipt? receipt, string? conflictCode)
    {
        BatchId = batchId;
        State = state;
        OriginalCheckpoint = original;
        OriginalSha256 = originalSha256;
        CandidateCheckpoint = candidate;
        CandidateSha256 = candidateSha256;
        RequestJson = command;
        Receipt = receipt;
        ConflictCode = conflictCode;
    }

    public Guid BatchId { get; }
    public TaskMoveState State { get; }
    public PlanCheckpoint OriginalCheckpoint { get; }
    public string OriginalSha256 { get; }
    public PlanCheckpoint? CandidateCheckpoint { get; }
    public string? CandidateSha256 { get; }
    public string? RequestJson { get; }
    public BatchReceipt? Receipt { get; }
    public string? ConflictCode { get; }
}

public sealed partial class ScopedJournal
{
    public TaskMoveEntry? ReadPendingTaskMove()
    {
        using var connection = Open();
        return ReadTaskMove(connection, null, null);
    }

    public void BeginTaskMove(Guid batchId, PlanCheckpoint original, string originalSha256)
    {
        JournalValue.Required(batchId, nameof(batchId));
        RequireSha256(originalSha256);
        Write((connection, transaction) =>
        {
            RequireSavedStructureSource(connection, transaction, original, "task_move_edits_pending");
            var inserted = Execute(connection, transaction, """
                INSERT INTO task_moves (scope, batch_id, state, original_checkpoint, original_sha256)
                VALUES ($scope, $id, $state, $original, $hash) ON CONFLICT DO NOTHING
                """, ("$id", Id(batchId)), ("$state", TaskMoveState.Prepared),
                ("$original", Pack(original)), ("$hash", originalSha256));
            if (inserted != 1)
                throw new JournalException("batch_key_conflict");
            return true;
        });
    }

    public void SaveTaskMoveCandidate(Guid batchId, PlanCheckpoint candidate, string candidateSha256, string command)
    {
        RequireSha256(candidateSha256);
        var intent = ExchangeClient.ReadMoveCommand(Scope.ProjectId, ManagedPlanId, batchId, command).Intent;
        if (intent.SiteId != Scope.Site || intent.UserId != Scope.User)
            throw new ArgumentException("The task move belongs to another site or user.", nameof(command));
        Write((connection, transaction) =>
        {
            var move = RequireTaskMove(connection, transaction, batchId);
            if (move.CandidateCheckpoint?.Matches(candidate) == true && move.CandidateSha256 == candidateSha256 &&
                move.RequestJson == command && move.State is TaskMoveState.CandidateSaved or TaskMoveState.Submitted or TaskMoveState.ReceiptStored)
                return true;
            if (move.State != TaskMoveState.Prepared || candidate.Id == move.OriginalCheckpoint.Id ||
                candidate.Fingerprint == move.OriginalCheckpoint.Fingerprint || candidateSha256 == move.OriginalSha256)
                throw new JournalException("task_move_candidate_changed");
            return Execute(connection, transaction, """
                UPDATE task_moves SET state = $state, candidate_checkpoint = $candidate, candidate_sha256 = $hash,
                    request_json = $request WHERE scope = $scope AND batch_id = $id
                """, ("$state", TaskMoveState.CandidateSaved), ("$candidate", Pack(candidate)),
                ("$hash", candidateSha256), ("$request", command), ("$id", Id(batchId))) == 1;
        });
    }

    internal bool MarkTaskMoveSubmitted(Guid batchId) => Write((connection, transaction) =>
    {
        var move = RequireTaskMove(connection, transaction, batchId);
        if (move.ConflictCode is not null)
            throw new JournalException("task_move_conflict_pending");
        if (move.State == TaskMoveState.Submitted)
            return false;
        if (move.State != TaskMoveState.CandidateSaved)
            throw new JournalException("task_move_candidate_missing");
        SetTaskMoveState(connection, transaction, batchId, TaskMoveState.Submitted);
        return true;
    });

    internal void RecordTaskMoveConflict(Guid batchId, string code) => Write((connection, transaction) =>
    {
        var move = RequireTaskMove(connection, transaction, batchId);
        if (move.State != TaskMoveState.Submitted || move.Receipt is not null ||
            (move.ConflictCode is not null && move.ConflictCode != code))
            throw new JournalException("task_move_outcome_changed");
        return Execute(connection, transaction, """
            UPDATE task_moves SET conflict_code = $code WHERE scope = $scope AND batch_id = $id
            """, ("$code", code), ("$id", Id(batchId)));
    });

    internal void RecordTaskMoveReceipt(Guid batchId, BatchReceipt receipt) => Write((connection, transaction) =>
    {
        var move = RequireTaskMove(connection, transaction, batchId);
        var request = move.RequestJson ?? throw new JournalException("task_move_candidate_missing");
        var command = ExchangeClient.ReadMoveCommand(Scope.ProjectId, ManagedPlanId, batchId, request);
        ExchangeClient.ConfirmTaskMoveReceipt(receipt, command, request);
        if (move.Receipt is { } previous && Pack(previous) == Pack(receipt))
            return true;
        if (move.State != TaskMoveState.Submitted || move.ConflictCode is not null)
            throw new JournalException("task_move_outcome_changed");
        return Execute(connection, transaction, """
            UPDATE task_moves SET state = $state, receipt_json = $receipt WHERE scope = $scope AND batch_id = $id
            """, ("$state", TaskMoveState.ReceiptStored), ("$receipt", Pack(receipt)), ("$id", Id(batchId))) == 1;
    });

    public void CompleteTaskMove(Guid batchId, PlanCheckpoint observed) => Write((connection, transaction) =>
    {
        var move = RequireTaskMove(connection, transaction, batchId);
        if (move.State is not (TaskMoveState.ReceiptStored or TaskMoveState.Completed) || move.Receipt is null)
            throw new JournalException("task_move_receipt_missing");
        if (move.CandidateCheckpoint?.Matches(observed) != true)
            throw new JournalException("checkpoint_mismatch");
        if (move.State == TaskMoveState.Completed)
            return true;
        CommitStructuralCheckpoint(connection, transaction, move.OriginalCheckpoint, observed);
        SetTaskMoveState(connection, transaction, batchId, TaskMoveState.Completed);
        return true;
    });

    public void DiscardTaskMove(Guid batchId) => Write((connection, transaction) =>
    {
        var move = RequireTaskMove(connection, transaction, batchId);
        if (move.State == TaskMoveState.Discarded)
            return true;
        if (move.State is not (TaskMoveState.Prepared or TaskMoveState.CandidateSaved) &&
            !(move.State == TaskMoveState.Submitted && move.ConflictCode is not null))
            throw new JournalException("task_move_outcome_unknown");
        SetTaskMoveState(connection, transaction, batchId, TaskMoveState.Discarded);
        return true;
    });

    private TaskMoveEntry RequireTaskMove(SqliteConnection connection, SqliteTransaction transaction, Guid batchId) =>
        ReadTaskMove(connection, transaction, batchId) ?? throw new JournalException("task_move_missing");

    private TaskMoveEntry? ReadTaskMove(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        using var command = Command(connection, transaction, """
            SELECT batch_id, state, original_checkpoint, original_sha256, candidate_checkpoint, candidate_sha256,
                request_json, receipt_json, conflict_code
            FROM task_moves WHERE scope = $scope AND (($id IS NULL AND state < $completed) OR batch_id = $id)
            """, ("$id", batchId is { } id ? Id(id) : null), ("$completed", TaskMoveState.Completed));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        return new TaskMoveEntry(Guid.Parse(reader.GetString(0)), (TaskMoveState)reader.GetInt32(1),
            Unpack<PlanCheckpoint>(reader.GetString(2)), reader.GetString(3),
            Optional(4) is { } candidate ? Unpack<PlanCheckpoint>(candidate) : null, Optional(5), Optional(6),
            Optional(7) is { } receipt ? Unpack<BatchReceipt>(receipt) : null, Optional(8));
    }

    private void SetTaskMoveState(SqliteConnection connection, SqliteTransaction transaction, Guid batchId, TaskMoveState state) =>
        Execute(connection, transaction, "UPDATE task_moves SET state = $state WHERE scope = $scope AND batch_id = $id",
            ("$state", state), ("$id", Id(batchId)));

    private const string TaskMoveMigration = """
        CREATE TABLE task_moves (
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
        CREATE UNIQUE INDEX pending_task_move ON task_moves (scope) WHERE state < 4;
        PRAGMA user_version = 15;
        """;
}
