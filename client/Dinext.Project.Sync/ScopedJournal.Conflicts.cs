using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed partial class ScopedJournal
{
    internal T ReadTitleConflict<T>(Guid rejectedId, PlanCheckpoint checkpoint, OfflineSnapshot snapshot,
        Guid generation, DateTimeOffset serverTime, VerifiedServerClock clock,
        Func<FrozenBatch, IReadOnlyList<JournalEdit>, T> read)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        EnsureConflictCheckpoint(connection, transaction, checkpoint);
        ValidateActiveManagedAuthority(connection, transaction, snapshot, serverTime, generation, clock);
        var (rejected, edits) = ReadConflictInputs(connection, transaction, rejectedId);
        return read(rejected, edits);
    }

    internal (PlanCheckpoint Checkpoint, PendingTitleConflict Resolution) StageTitleConflict(
        Guid sessionId, Guid rejectedId, PlanCheckpoint checkpoint, OfflineSnapshot snapshot,
        Guid generation, DateTimeOffset serverTime, VerifiedServerClock clock,
        Func<FrozenBatch, IReadOnlyList<JournalEdit>, PendingTitleConflict> prepare) =>
        Write((connection, transaction) =>
        {
            EnsureConflictCheckpoint(connection, transaction, checkpoint);
            ValidateActiveManagedAuthority(connection, transaction, snapshot, serverTime, generation, clock);
            var (rejected, edits) = ReadConflictInputs(connection, transaction, rejectedId);
            var resolution = prepare(rejected, edits);
            if (resolution.ReplacementBatchId is { } id && ReadBatch(connection, transaction, id) is not null)
                throw new JournalException("batch_key_conflict");
            EnsureFresh(snapshot, clock.UtcNowForAnchor(serverTime));

            var expected = new PlanCheckpoint(Guid.NewGuid(), resolution.Updates.Last().AfterFingerprint);
            Execute(connection, transaction, """
                INSERT INTO title_conflict_resolutions (scope, checkpoint_id, payload, state)
                VALUES ($scope, $checkpointId, $payload, 'staged');
                UPDATE plans SET pending_checkpoint = $checkpoint, pending_session = $session WHERE scope = $scope
                """, ("$checkpointId", Id(expected.Id)), ("$payload", Pack(resolution)),
                ("$checkpoint", Pack(expected)), ("$session", Id(sessionId)));
            return (expected, resolution);
        });

    private void EnsureConflictCheckpoint(SqliteConnection connection, SqliteTransaction transaction, PlanCheckpoint checkpoint)
    {
        var plan = ReadPlan(connection, transaction);
        EnsureNoPendingSave(plan);
        if (!plan.Checkpoint.Matches(checkpoint))
            throw new JournalException("checkpoint_mismatch");
        if (LastDraft(connection, transaction) is not null)
            throw new JournalException("unsaved_edits");
    }

    private (FrozenBatch Rejected, IReadOnlyList<JournalEdit> Edits) ReadConflictInputs(
        SqliteConnection connection, SqliteTransaction transaction, Guid rejectedId)
    {
        var rejected = ReadBatch(connection, transaction, null);
        if (rejected is null || rejected.BatchId != rejectedId || rejected.State != BatchState.Conflict ||
            rejected.ConflictCode is not ("stale_revision" or "stale_task") || rejected.ReceiptJson is not null)
            throw new JournalException("batch_resolution_forbidden");

        var edits = ReadEdits(connection, transaction);
        var attached = edits.Where(edit => edit.BatchId == rejectedId && edit.State == EditState.Queued).ToArray();
        if (attached.Length == 0 || attached.Length != rejected.OperationIds.Count ||
            !new HashSet<Guid>(attached.Select(edit => edit.Change.OpId)).SetEquals(rejected.OperationIds))
            throw new JournalException("batch_resolution_forbidden");
        var taskIds = new HashSet<string>(attached.Select(edit => edit.Change.EntityId), StringComparer.Ordinal);
        var related = edits.Where(edit => taskIds.Contains(edit.Change.EntityId) &&
            edit.State is EditState.Prepared or EditState.Applied or EditState.Saved or EditState.Queued).ToArray();
        if (related.Any(edit => !(edit.State == EditState.Queued && edit.BatchId == rejectedId) &&
            !(edit.State == EditState.Saved && edit.BatchId is null)))
            throw new JournalException("reconciliation_required");
        return (rejected, related);
    }

    private void ConfirmTitleConflictSave(SqliteConnection connection, SqliteTransaction transaction,
        PlanCheckpoint checkpoint, Guid session)
    {
        using var command = Command(connection, transaction, """
            SELECT payload FROM title_conflict_resolutions
            WHERE scope = $scope AND checkpoint_id = $id AND state = 'staged'
            """, ("$id", Id(checkpoint.Id)));
        if (command.ExecuteScalar() is not string payload)
            return;

        var resolution = Unpack<PendingTitleConflict>(payload);
        // Recovery may finalize an already persisted save after the clock's lifetime.
        // A recorded revocation or different accepted snapshot still blocks promotion.
        var authority = ReadSnapshotAuthority(connection, transaction);
        if (authority.Generation != resolution.Generation)
            throw new JournalException("snapshot_invalidated");
        if (authority.ServerTime != resolution.ServerTime ||
            ReadSnapshot(connection, transaction)?.Matches(resolution.Snapshot) != true)
            throw new JournalException("snapshot_changed");

        var (rejected, edits) = ReadConflictInputs(connection, transaction, resolution.RejectedBatchId);
        if (!edits.Where(edit => edit.State == EditState.Saved).Select(edit => edit.Change.OpId)
            .SequenceEqual(resolution.LaterSavedOperationIds))
            throw new JournalException("conflict_preview_changed");
        foreach (var update in resolution.Updates)
        {
            if (update.Change is { } change)
                InsertEdit(connection, transaction, session, change, update.BeforeFingerprint, update.AfterFingerprint,
                    resolution.Snapshot, EditState.Saved);
        }

        if (Execute(connection, transaction, """
            UPDATE edits SET state = $retired WHERE scope = $scope AND batch_id = $batch AND state = $queued
            """, ("$retired", EditState.Retired), ("$batch", Id(rejected.BatchId)), ("$queued", EditState.Queued))
            != rejected.OperationIds.Count)
            throw new JournalException("batch_resolution_forbidden");
        foreach (var opId in resolution.LaterSavedOperationIds)
        {
            if (Execute(connection, transaction, """
                UPDATE edits SET state = $retired WHERE scope = $scope AND op_id = $op AND state = $saved
                """, ("$retired", EditState.Retired), ("$op", Id(opId)), ("$saved", EditState.Saved)) != 1)
                throw new JournalException("conflict_preview_changed");
        }

        if (resolution.ReplacementBatchId is { } replacementId)
        {
            var operations = resolution.Updates.Where(update => update.Change is not null)
                .Select(update => update.Change!.OpId).ToArray();
            InsertBatch(connection, transaction, replacementId, operations, resolution.ReplacementRequest!, rejected.BatchId);
        }
        Execute(connection, transaction, """
            UPDATE title_conflict_resolutions SET state = 'applied' WHERE scope = $scope AND checkpoint_id = $id
            """, ("$id", Id(checkpoint.Id)));
    }

    private int AbandonTitleConflictSave(SqliteConnection connection, SqliteTransaction transaction, Guid checkpointId) =>
        Execute(connection, transaction, """
            UPDATE title_conflict_resolutions SET state = 'abandoned'
            WHERE scope = $scope AND checkpoint_id = $id AND state = 'staged'
            """, ("$id", Id(checkpointId)));

    private const string TitleConflictMigration = """
        CREATE TABLE title_conflict_resolutions (
            scope TEXT NOT NULL REFERENCES plans(scope),
            checkpoint_id TEXT NOT NULL,
            payload TEXT NOT NULL,
            state TEXT NOT NULL,
            PRIMARY KEY (scope, checkpoint_id)
        );
        PRAGMA user_version = 3;
        """;
}
