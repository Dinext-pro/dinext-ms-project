using System;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public enum TaskCreationState { Prepared, CandidateSaved, Submitted, ReceiptStored, Completed, Discarded }

public sealed class TaskCreationEntry
{
    public Guid BatchId { get; }
    public Guid ClientTaskId { get; }
    public string Title { get; }
    public TaskCreationState State { get; }
    public PlanCheckpoint OriginalCheckpoint { get; }
    public string OriginalSha256 { get; }
    public int? TaskUid { get; }
    public string? CandidateSha256 { get; }
    public string? RequestJson { get; }
    public BatchReceipt? Receipt { get; }
    public PlanCheckpoint? ConfirmedCheckpoint { get; }
    public string? ConfirmedSha256 { get; }

    internal TaskCreationEntry(Guid batchId, Guid clientTaskId, string title, TaskCreationState state,
        PlanCheckpoint originalCheckpoint, string originalSha256, int? taskUid, string? candidateSha256,
        string? requestJson, BatchReceipt? receipt, PlanCheckpoint? confirmedCheckpoint, string? confirmedSha256)
    {
        BatchId = batchId;
        ClientTaskId = clientTaskId;
        Title = title;
        State = state;
        OriginalCheckpoint = originalCheckpoint;
        OriginalSha256 = originalSha256;
        TaskUid = taskUid;
        CandidateSha256 = candidateSha256;
        RequestJson = requestJson;
        Receipt = receipt;
        ConfirmedCheckpoint = confirmedCheckpoint;
        ConfirmedSha256 = confirmedSha256;
    }
}

public sealed partial class ScopedJournal
{
    public TaskCreationEntry? ReadPendingTaskCreation()
    {
        using var connection = Open();
        return ReadTaskCreation(connection, null, null);
    }

    public TaskCreationEntry? ReadTaskCreation(Guid batchId)
    {
        using var connection = Open();
        return ReadTaskCreation(connection, null, batchId);
    }

    public void BeginTaskCreation(Guid batchId, Guid clientTaskId, string title, PlanCheckpoint original,
        string originalSha256)
    {
        if (batchId == Guid.Empty || clientTaskId == Guid.Empty || batchId == clientTaskId ||
            !CatalogSnapshot.ValidValue(title))
            throw new ArgumentException("A batch, new task identity, and valid title are required.");
        RequireSha256(originalSha256);
        Write((connection, transaction) =>
        {
            RequireSavedStructureSource(connection, transaction, original, "task_creation_edits_pending");
            var inserted = Execute(connection, transaction, """
                INSERT INTO task_creations (scope, batch_id, client_task_id, title, state, original_checkpoint, original_sha256)
                VALUES ($scope, $id, $clientTask, $title, $state, $original, $sha)
                ON CONFLICT DO NOTHING
                """, ("$id", Id(batchId)), ("$clientTask", Id(clientTaskId)), ("$title", title),
                ("$state", TaskCreationState.Prepared), ("$original", Pack(original)), ("$sha", originalSha256));
            if (inserted != 1)
                throw new JournalException("batch_key_conflict");
            return true;
        });
    }

    public void SaveTaskCreationCandidate(Guid batchId, string sha256, string frozenRequest)
    {
        RequireSha256(sha256);
        var command = ExchangeClient.ReadCreationCommand(Scope.ProjectId, ManagedPlanId, batchId, frozenRequest);
        Write((connection, transaction) =>
        {
            var pending = RequireTaskCreation(connection, transaction, batchId);
            if (pending.CandidateSha256 == sha256 && pending.RequestJson == frozenRequest &&
                pending.State is TaskCreationState.CandidateSaved or TaskCreationState.Submitted or TaskCreationState.ReceiptStored)
                return true;
            if (pending.State != TaskCreationState.Prepared || pending.OriginalSha256 == sha256 ||
                command.Intent.SiteId != Scope.Site || command.Intent.UserId != Scope.User ||
                pending.ClientTaskId != command.Intent.ClientTaskId || pending.Title != command.Intent.Title)
                throw new JournalException("task_creation_candidate_changed");
            Execute(connection, transaction, """
                UPDATE task_creations SET task_uid = $uid, candidate_sha256 = $sha, request_json = $request, state = $state
                WHERE scope = $scope AND batch_id = $id
                """, ("$uid", command.Intent.TaskUid), ("$sha", sha256), ("$request", frozenRequest),
                ("$state", TaskCreationState.CandidateSaved), ("$id", Id(batchId)));
            return true;
        });
    }

    public bool MarkTaskCreationSubmitted(Guid batchId) => Write((connection, transaction) =>
    {
        var pending = RequireTaskCreation(connection, transaction, batchId);
        if (pending.State == TaskCreationState.Submitted)
            return false;
        if (pending.State != TaskCreationState.CandidateSaved)
            throw new JournalException("task_creation_candidate_missing");
        SetTaskCreationState(connection, transaction, batchId, TaskCreationState.Submitted);
        return true;
    });

    public void RecordTaskCreationReceipt(Guid batchId, BatchReceipt receipt) => Write((connection, transaction) =>
    {
        var pending = RequireTaskCreation(connection, transaction, batchId);
        var request = pending.RequestJson ?? throw new JournalException("task_creation_candidate_missing");
        var command = ExchangeClient.ReadCreationCommand(Scope.ProjectId, ManagedPlanId, batchId, request);
        ExchangeClient.ConfirmCreationReceipt(receipt, command, request);
        if (pending.Receipt is { } previous && Pack(previous) == Pack(receipt))
            return true;
        if (pending.State != TaskCreationState.Submitted)
            throw new JournalException("task_creation_receipt_changed");
        Execute(connection, transaction, """
            UPDATE task_creations SET receipt_json = $receipt, state = $state WHERE scope = $scope AND batch_id = $id
            """, ("$receipt", Pack(receipt)), ("$state", TaskCreationState.ReceiptStored), ("$id", Id(batchId)));
        return true;
    });

    // The confirmed file has the Task ID from the receipt and its own durable document checkpoint.
    public void SaveConfirmedTaskCreationCandidate(Guid batchId, PlanCheckpoint checkpoint, string sha256)
    {
        RequireSha256(sha256);
        Write((connection, transaction) =>
        {
            var pending = RequireTaskCreation(connection, transaction, batchId);
            if (pending.ConfirmedCheckpoint?.Matches(checkpoint) == true && pending.ConfirmedSha256 == sha256)
                return true;
            if (pending.State != TaskCreationState.ReceiptStored || pending.ConfirmedCheckpoint is not null)
                throw new JournalException("task_creation_confirmation_changed");
            if (pending.OriginalCheckpoint.Id == checkpoint.Id || pending.OriginalCheckpoint.Fingerprint == checkpoint.Fingerprint ||
                pending.OriginalSha256 == sha256 || pending.CandidateSha256 == sha256)
                throw new JournalException("checkpoint_mismatch");
            Execute(connection, transaction, """
                UPDATE task_creations SET confirmed_checkpoint = $checkpoint, confirmed_sha256 = $sha
                WHERE scope = $scope AND batch_id = $id
                """, ("$checkpoint", Pack(checkpoint)), ("$sha", sha256), ("$id", Id(batchId)));
            return true;
        });
    }

    public void CompleteTaskCreation(Guid batchId, PlanCheckpoint observed) => Write((connection, transaction) =>
    {
        var pending = RequireTaskCreation(connection, transaction, batchId);
        if (pending.State is not (TaskCreationState.ReceiptStored or TaskCreationState.Completed) || pending.Receipt is null)
            throw new JournalException("task_creation_receipt_missing");
        if (pending.ConfirmedCheckpoint?.Matches(observed) != true)
            throw new JournalException("checkpoint_mismatch");
        if (pending.State == TaskCreationState.Completed)
            return true;
        CommitStructuralCheckpoint(connection, transaction, pending.OriginalCheckpoint, observed);
        SetTaskCreationState(connection, transaction, batchId, TaskCreationState.Completed);
        return true;
    });

    public void DiscardTaskCreation(Guid batchId) => DiscardTaskCreation(batchId, serverRejected: false);

    internal void DiscardRejectedTaskCreation(Guid batchId) => DiscardTaskCreation(batchId, serverRejected: true);

    private void DiscardTaskCreation(Guid batchId, bool serverRejected) => Write((connection, transaction) =>
    {
        var pending = RequireTaskCreation(connection, transaction, batchId);
        if (pending.State == TaskCreationState.Discarded)
            return true;
        if (!(pending.State is TaskCreationState.Prepared or TaskCreationState.CandidateSaved ||
            serverRejected && pending.State == TaskCreationState.Submitted))
            throw new JournalException("task_creation_outcome_unknown");
        SetTaskCreationState(connection, transaction, batchId, TaskCreationState.Discarded);
        return true;
    });

    private TaskCreationEntry RequireTaskCreation(SqliteConnection connection, SqliteTransaction transaction, Guid batchId) =>
        ReadTaskCreation(connection, transaction, batchId) ?? throw new JournalException("task_creation_missing");

    private TaskCreationEntry? ReadTaskCreation(SqliteConnection connection, SqliteTransaction? transaction, Guid? batchId)
    {
        using var command = Command(connection, transaction, """
            SELECT batch_id, client_task_id, title, state, original_checkpoint, original_sha256,
                task_uid, candidate_sha256, request_json, receipt_json, confirmed_checkpoint, confirmed_sha256
            FROM task_creations WHERE scope = $scope AND
                (($id IS NULL AND state < $completed) OR batch_id = $id)
            """, ("$id", batchId is { } id ? Id(id) : null), ("$completed", TaskCreationState.Completed));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new TaskCreationEntry(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2),
            (TaskCreationState)reader.GetInt32(3), Unpack<PlanCheckpoint>(reader.GetString(4)), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : Unpack<BatchReceipt>(reader.GetString(9)),
            reader.IsDBNull(10) ? null : Unpack<PlanCheckpoint>(reader.GetString(10)),
            reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private void SetTaskCreationState(SqliteConnection connection, SqliteTransaction transaction, Guid batchId,
        TaskCreationState state) => Execute(connection, transaction,
        "UPDATE task_creations SET state = $state WHERE scope = $scope AND batch_id = $id",
        ("$state", state), ("$id", Id(batchId)));

    private const string TaskCreationMigration = """
        CREATE TABLE task_creations (
            scope TEXT NOT NULL REFERENCES plans(scope),
            batch_id TEXT NOT NULL,
            client_task_id TEXT NOT NULL,
            title TEXT NOT NULL,
            state INTEGER NOT NULL CHECK (state BETWEEN 0 AND 5),
            original_checkpoint TEXT NOT NULL,
            original_sha256 TEXT NOT NULL,
            task_uid INTEGER CHECK (task_uid > 0),
            candidate_sha256 TEXT,
            request_json TEXT,
            receipt_json TEXT,
            confirmed_checkpoint TEXT,
            confirmed_sha256 TEXT,
            PRIMARY KEY (scope, batch_id),
            UNIQUE (scope, client_task_id)
        );
        CREATE UNIQUE INDEX pending_task_creation ON task_creations (scope) WHERE state < 4;
        PRAGMA user_version = 7;
        """;
}
