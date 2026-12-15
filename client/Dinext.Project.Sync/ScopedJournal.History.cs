using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed partial class ScopedJournal
{
    internal SavedTitleHistoryAction AvailableSavedTitleHistoryAction(PlanCheckpoint checkpoint)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var plan = ReadPlan(connection, transaction);
        if (plan.Pending is not null || !plan.Checkpoint.Matches(checkpoint) || LastDraft(connection, transaction) is not null)
            return SavedTitleHistoryAction.None;
        return ReadSavedTitleHistory(ReadEdits(connection, transaction), checkpoint).Action;
    }

    internal (PlanCheckpoint Checkpoint, PendingSavedTitleHistory Transition) StageSavedTitleHistory(Guid sessionId,
        PlanCheckpoint checkpoint, string observedFingerprint, SavedTitleHistoryAction action, OfflineSnapshot snapshot,
        Guid generation, DateTimeOffset serverTime, VerifiedServerClock clock,
        Func<JournalEdit[], JournalEdit[], SavedTitleHistoryUpdate[]> prepare) =>
        Write((connection, transaction) =>
        {
            EnsureSavedDocument(connection, transaction, checkpoint);
            if (observedFingerprint != checkpoint.Fingerprint)
                throw new JournalException("checkpoint_mismatch");
            ValidateActiveManagedAuthority(connection, transaction, snapshot, serverTime, generation, clock);
            var edits = ReadEdits(connection, transaction);
            var (available, source) = ReadSavedTitleHistory(edits, checkpoint);
            if (available != action)
                throw new JournalException(action == SavedTitleHistoryAction.Undo ? "title_undo_unavailable" : "title_redo_unavailable");
            var sourceId = source[0].TitleCommandId;
            var updates = prepare(source, edits.Where(edit => edit.TitleCommandId != sourceId).ToArray());
            EnsureFresh(snapshot, clock.UtcNowForAnchor(serverTime));

            var expected = new PlanCheckpoint(Guid.NewGuid(), updates.Last().AfterFingerprint);
            var transition = new PendingSavedTitleHistory(action, source.Select(edit => edit.Change.OpId).ToArray(),
                generation, serverTime, snapshot, updates);
            Execute(connection, transaction, """
                INSERT INTO title_history_transitions (scope, checkpoint_id, payload, state)
                VALUES ($scope, $checkpointId, $payload, 'staged');
                UPDATE plans SET pending_checkpoint = $checkpoint, pending_session = $session WHERE scope = $scope
                """, ("$checkpointId", Id(expected.Id)), ("$payload", Pack(transition)),
                ("$checkpoint", Pack(expected)), ("$session", Id(sessionId)));
            return (expected, transition);
        });

    private static (SavedTitleHistoryAction Action, JournalEdit[] Source) ReadSavedTitleHistory(
        IReadOnlyList<JournalEdit> edits, PlanCheckpoint checkpoint)
    {
        var latest = edits.LastOrDefault(edit =>
            edit.State is EditState.Saved or EditState.Undone or EditState.Queued or EditState.Acknowledged);
        if (latest?.TitleCommandId is not { } commandId || latest.State is not (EditState.Saved or EditState.Undone))
            return (SavedTitleHistoryAction.None, Array.Empty<JournalEdit>());
        var source = edits.Where(edit => edit.TitleCommandId == commandId).ToArray();
        if (source.Any(edit => edit.State != latest.State || edit.BatchId is not null))
            return (SavedTitleHistoryAction.None, Array.Empty<JournalEdit>());
        return latest.State switch
        {
            EditState.Saved when source.Last().ExpectedAfterFingerprint == checkpoint.Fingerprint =>
                (SavedTitleHistoryAction.Undo, source),
            EditState.Undone when source[0].BeforeFingerprint == checkpoint.Fingerprint =>
                (SavedTitleHistoryAction.Redo, source),
            _ => (SavedTitleHistoryAction.None, Array.Empty<JournalEdit>()),
        };
    }

    private void ConfirmSavedTitleHistory(SqliteConnection connection, SqliteTransaction transaction,
        PlanCheckpoint checkpoint, Guid session)
    {
        using var command = Command(connection, transaction, """
            SELECT payload FROM title_history_transitions WHERE scope = $scope AND checkpoint_id = $id AND state = 'staged'
            """, ("$id", Id(checkpoint.Id)));
        if (command.ExecuteScalar() is not string payload)
            return;

        var transition = Unpack<PendingSavedTitleHistory>(payload);
        VerifyStagedManagedAuthority(connection, transaction, transition.Snapshot, transition.Generation, transition.ServerTime);
        var plan = ReadPlan(connection, transaction);
        var (available, source) = ReadSavedTitleHistory(ReadEdits(connection, transaction), plan.Checkpoint);
        if (available == SavedTitleHistoryAction.None || available != transition.Action ||
            !source.Select(edit => edit.Change.OpId).SequenceEqual(transition.SourceOperationIds))
            throw new JournalException("reconciliation_required");

        var commandId = source[0].TitleCommandId!.Value;
        var redo = transition.Action == SavedTitleHistoryAction.Redo;
        if (Execute(connection, transaction, """
            UPDATE edits SET state = $to
            WHERE scope = $scope AND title_command_id = $id AND state = $from AND batch_id IS NULL
            """, ("$id", Id(commandId)), ("$from", redo ? EditState.Undone : EditState.Saved),
            ("$to", redo ? EditState.Retired : EditState.Undone)) != source.Length)
            throw new JournalException("reconciliation_required");

        if (redo)
        {
            var replacementCommandId = Guid.NewGuid();
            foreach (var update in transition.Updates)
                InsertEdit(connection, transaction, session, update.Replacement ?? throw new JournalException("journal_corrupt"),
                    update.BeforeFingerprint, update.AfterFingerprint, transition.Snapshot, EditState.Saved, replacementCommandId);
        }
        Execute(connection, transaction, """
            UPDATE title_history_transitions SET state = 'applied' WHERE scope = $scope AND checkpoint_id = $id
            """, ("$id", Id(checkpoint.Id)));
    }

    private void CloseRedoOnSavedTitles(SqliteConnection connection, SqliteTransaction transaction, Guid session) =>
        Execute(connection, transaction, """
            UPDATE edits SET state = $retired WHERE scope = $scope AND state = $undone
              AND EXISTS (SELECT 1 FROM edits WHERE scope = $scope AND session_id = $session AND state = $applied
                          AND title_command_id IS NOT NULL)
            """, ("$retired", EditState.Retired), ("$undone", EditState.Undone),
            ("$session", Id(session)), ("$applied", EditState.Applied));

    private int AbandonSavedTitleHistory(SqliteConnection connection, SqliteTransaction transaction, Guid checkpointId) =>
        Execute(connection, transaction, """
            UPDATE title_history_transitions SET state = 'abandoned'
            WHERE scope = $scope AND checkpoint_id = $id AND state = 'staged'
            """, ("$id", Id(checkpointId)));

    private void EnsureNoPendingSavedTitleHistory(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT 1 FROM title_history_transitions WHERE scope = $scope AND state = 'staged'
            """);
        if (command.ExecuteScalar() is not null)
            throw new JournalException("save_pending");
    }

    private const string SavedTitleHistoryMigration = """
        ALTER TABLE edits ADD COLUMN title_command_id TEXT;
        CREATE TABLE title_history_transitions (
            scope TEXT NOT NULL REFERENCES plans(scope),
            checkpoint_id TEXT NOT NULL,
            payload TEXT NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('staged', 'applied', 'abandoned')),
            PRIMARY KEY (scope, checkpoint_id)
        );
        CREATE UNIQUE INDEX staged_saved_title_history ON title_history_transitions (scope) WHERE state = 'staged';
        PRAGMA user_version = 4;
        """;
}
