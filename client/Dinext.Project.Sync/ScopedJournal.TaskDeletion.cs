using System;
using System.Linq;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public enum TaskDeletionState { Prepared, CandidateSaved, Submitted, ReceiptStored, Completed, Discarded }

public sealed class TaskDeletionEntry
{
    public Guid BatchId { get; }
    public int TaskUid { get; }
    public string TaskId { get; }
    public TaskDeletionState State { get; }
    public PlanCheckpoint OriginalCheckpoint { get; }
    public string OriginalSha256 { get; }
    public string RequestJson { get; }
    public PlanCheckpoint? CandidateCheckpoint { get; }
    public string? CandidateSha256 { get; }
    public BatchReceipt? Receipt { get; }

    internal TaskDeletionEntry(Guid batchId, int taskUid, string taskId, TaskDeletionState state, PlanCheckpoint original,
        string originalSha256, string requestJson, PlanCheckpoint? candidate, string? candidateSha256, BatchReceipt? receipt)
    {
        BatchId = batchId;
        TaskUid = taskUid;
        TaskId = taskId;
        State = state;
        OriginalCheckpoint = original;
        OriginalSha256 = originalSha256;
        RequestJson = requestJson;
        CandidateCheckpoint = candidate;
        CandidateSha256 = candidateSha256;
        Receipt = receipt;
    }
}

public sealed partial class ScopedJournal
{
    public TaskDeletionEntry? ReadPendingTaskDeletion()
    {
        using var connection = Open();
        return ReadTaskDeletion(connection, null, null);
    }

    public TaskDeletionEntry? ReadTaskDeletion(Guid batchId)
    {
        using var connection = Open();
        return ReadTaskDeletion(connection, null, batchId);
    }

    public void BeginTaskDeletion(Guid batchId, int taskUid, PlanCheckpoint original, string originalSha256,
        string requestJson)
    {
        if (taskUid <= 0)
            throw new ArgumentOutOfRangeException(nameof(taskUid));
        RequireSha256(originalSha256);
        var command = ExchangeClient.ReadDeletionCommand(Scope.ProjectId, ManagedPlanId, batchId, requestJson);
        Write((connection, transaction) =>
        {
            RequireSavedStructureSource(connection, transaction, original, "task_deletion_edits_pending");
            if (ReadTaskDeletion(connection, transaction, batchId) is not null)
                throw new JournalException("batch_key_conflict");
            return Execute(connection, transaction, """
                INSERT INTO task_deletions (scope, batch_id, task_uid, task_id, state,
                    original_checkpoint, original_sha256, request_json)
                VALUES ($scope, $id, $uid, $task, $state, $original, $sha, $request)
                """, ("$id", Id(batchId)), ("$uid", taskUid), ("$task", command.Intent.TaskId),
                ("$state", TaskDeletionState.Prepared), ("$original", Pack(original)), ("$sha", originalSha256),
                ("$request", requestJson));
        });
    }

    public void SaveTaskDeletionCandidate(Guid batchId, PlanCheckpoint checkpoint, string sha256)
    {
        RequireSha256(sha256);
        Write((connection, transaction) =>
        {
            var pending = RequireTaskDeletion(connection, transaction, batchId);
            if (pending.CandidateCheckpoint?.Matches(checkpoint) == true && pending.CandidateSha256 == sha256 &&
                pending.State is TaskDeletionState.CandidateSaved or TaskDeletionState.Submitted or TaskDeletionState.ReceiptStored)
                return true;
            if (pending.State != TaskDeletionState.Prepared)
                throw new JournalException("task_deletion_candidate_changed");
            if (pending.OriginalCheckpoint.Id == checkpoint.Id || pending.OriginalCheckpoint.Fingerprint == checkpoint.Fingerprint ||
                pending.OriginalSha256 == sha256)
                throw new JournalException("checkpoint_mismatch");
            Execute(connection, transaction, """
                UPDATE task_deletions SET candidate_checkpoint = $checkpoint, candidate_sha256 = $sha, state = $state
                WHERE scope = $scope AND batch_id = $id
                """, ("$checkpoint", Pack(checkpoint)), ("$sha", sha256), ("$state", TaskDeletionState.CandidateSaved),
                ("$id", Id(batchId)));
            return true;
        });
    }

    public bool MarkTaskDeletionSubmitted(Guid batchId) => Write((connection, transaction) =>
    {
        var pending = RequireTaskDeletion(connection, transaction, batchId);
        if (pending.State == TaskDeletionState.Submitted)
            return false;
        if (pending.State != TaskDeletionState.CandidateSaved)
            throw new JournalException("task_deletion_candidate_missing");
        SetTaskDeletionState(connection, transaction, batchId, TaskDeletionState.Submitted);
        return true;
    });

    public void RecordTaskDeletionReceipt(Guid batchId, BatchReceipt receipt) => Write((connection, transaction) =>
    {
        var pending = RequireTaskDeletion(connection, transaction, batchId);
        var command = ExchangeClient.ReadDeletionCommand(Scope.ProjectId, ManagedPlanId, batchId, pending.RequestJson);
        ExchangeClient.ConfirmDeletionReceipt(receipt, command, pending.RequestJson);
        if (pending.Receipt is { } previous && Pack(previous) == Pack(receipt))
            return true;
        if (pending.State != TaskDeletionState.Submitted)
            throw new JournalException("task_deletion_receipt_changed");
        Execute(connection, transaction, """
            UPDATE task_deletions SET receipt_json = $receipt, state = $state WHERE scope = $scope AND batch_id = $id
            """, ("$receipt", Pack(receipt)), ("$state", TaskDeletionState.ReceiptStored), ("$id", Id(batchId)));
        return true;
    });

    // The owning Project session must have installed and read back the verified candidate and its new mapping.
    public void CompleteTaskDeletion(Guid batchId, PlanCheckpoint observed) => Write((connection, transaction) =>
    {
        var pending = RequireTaskDeletion(connection, transaction, batchId);
        if (pending.State is not (TaskDeletionState.ReceiptStored or TaskDeletionState.Completed))
            throw new JournalException("task_deletion_receipt_missing");
        if (pending.CandidateCheckpoint?.Matches(observed) != true)
            throw new JournalException("checkpoint_mismatch");
        if (pending.State == TaskDeletionState.Completed)
            return true;
        CommitStructuralCheckpoint(connection, transaction, pending.OriginalCheckpoint, observed);
        SetTaskDeletionState(connection, transaction, batchId, TaskDeletionState.Completed);
        return true;
    });

    private void CommitStructuralCheckpoint(SqliteConnection connection, SqliteTransaction transaction,
        PlanCheckpoint original, PlanCheckpoint observed)
    {
        if (!ReadPlan(connection, transaction).Checkpoint.Matches(original))
            throw new JournalException("checkpoint_mismatch");

        var authority = ReadSnapshotAuthority(connection, transaction);
        WriteSnapshotAuthority(connection, transaction, Guid.NewGuid(), authority.ServerTime);
        Execute(connection, transaction, """
            DELETE FROM snapshots WHERE scope = $scope;
            UPDATE edits SET state = $retired WHERE scope = $scope AND state = $undone;
            UPDATE plans SET checkpoint = $checkpoint WHERE scope = $scope
            """, ("$undone", EditState.Undone), ("$retired", EditState.Retired), ("$checkpoint", Pack(observed)));
    }

    public void DiscardTaskDeletion(Guid batchId) => DiscardTaskDeletion(batchId, serverRejected: false);

    internal void DiscardRejectedTaskDeletion(Guid batchId) => DiscardTaskDeletion(batchId, serverRejected: true);

    private void DiscardTaskDeletion(Guid batchId, bool serverRejected) => Write((connection, transaction) =>
    {
        var pending = RequireTaskDeletion(connection, transaction, batchId);
        if (pending.State == TaskDeletionState.Discarded)
            return true;
        if (!(pending.State is TaskDeletionState.Prepared or TaskDeletionState.CandidateSaved ||
            serverRejected && pending.State == TaskDeletionState.Submitted))
            throw new JournalException("task_deletion_outcome_unknown");
        SetTaskDeletionState(connection, transaction, batchId, TaskDeletionState.Discarded);
        return true;
    });

    internal Guid ManagedPlanId => Guid.Parse(Scope.PlanId);

    private static void RequireSha256(string value)
    {
        if (value is null || value.Length != 64 || value.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("A SHA-256 file digest is required.", nameof(value));
    }

    private void RequireSavedStructureSource(SqliteConnection connection, SqliteTransaction transaction,
        PlanCheckpoint original, string pendingEditsCode)
    {
        EnsureSavedDocument(connection, transaction, original);
        if (ReadBatch(connection, transaction, null) is not null ||
            ReadEdits(connection, transaction).Any(edit => edit.State is EditState.Saved or EditState.Queued))
            throw new JournalException(pendingEditsCode);
    }

    private void EnsureNoPendingStructure(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (ReadTaskDeletion(connection, transaction, null) is not null)
            throw new JournalException("task_deletion_pending");
        if (ReadTaskCreation(connection, transaction, null) is not null)
            throw new JournalException("task_creation_pending");
        if (ReadAssignment(connection, transaction, null) is not null)
            throw new JournalException("assignment_pending");
        if (ReadDurationChange(connection, transaction, null) is not null)
            throw new JournalException("duration_change_pending");
        if (ReadTaskMove(connection, transaction, null) is not null)
            throw new JournalException("task_move_pending");
    }

    private TaskDeletionEntry RequireTaskDeletion(SqliteConnection connection, SqliteTransaction transaction, Guid batchId) =>
        ReadTaskDeletion(connection, transaction, batchId) ?? throw new JournalException("task_deletion_missing");

    private TaskDeletionEntry? ReadTaskDeletion(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        using var command = Command(connection, transaction, """
            SELECT batch_id, task_uid, task_id, state, original_checkpoint, original_sha256, request_json,
                candidate_checkpoint, candidate_sha256, receipt_json
            FROM task_deletions WHERE scope = $scope AND
                (($id IS NULL AND state < $completed) OR batch_id = $id)
            """, ("$id", batchId is { } id ? Id(id) : null), ("$completed", TaskDeletionState.Completed));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new TaskDeletionEntry(Guid.Parse(reader.GetString(0)), reader.GetInt32(1), reader.GetString(2),
            (TaskDeletionState)reader.GetInt32(3), Unpack<PlanCheckpoint>(reader.GetString(4)), reader.GetString(5),
            reader.GetString(6), reader.IsDBNull(7) ? null : Unpack<PlanCheckpoint>(reader.GetString(7)),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : Unpack<BatchReceipt>(reader.GetString(9)));
    }

    private void SetTaskDeletionState(SqliteConnection connection, SqliteTransaction transaction, Guid batchId,
        TaskDeletionState state) => Execute(connection, transaction,
        "UPDATE task_deletions SET state = $state WHERE scope = $scope AND batch_id = $id",
        ("$state", state), ("$id", Id(batchId)));

    private const string TaskDeletionMigration = """
        CREATE TABLE task_deletions (
            scope TEXT NOT NULL REFERENCES plans(scope),
            batch_id TEXT NOT NULL,
            task_uid INTEGER NOT NULL CHECK (task_uid > 0),
            task_id TEXT NOT NULL,
            state INTEGER NOT NULL CHECK (state BETWEEN 0 AND 5),
            original_checkpoint TEXT NOT NULL,
            original_sha256 TEXT NOT NULL,
            request_json TEXT NOT NULL,
            candidate_checkpoint TEXT,
            candidate_sha256 TEXT,
            receipt_json TEXT,
            PRIMARY KEY (scope, batch_id)
        );
        CREATE UNIQUE INDEX pending_task_deletion ON task_deletions (scope) WHERE state < 4;
        PRAGMA user_version = 6;
        """;
}
