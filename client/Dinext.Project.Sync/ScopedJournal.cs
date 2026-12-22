using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dinext.Project.Sync;

public sealed partial class ScopedJournal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _scope;
    private readonly string _connectionString;
    internal PlanScope Scope { get; }

    public ScopedJournal(string databasePath, PlanScope scope)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _scope = Scope.Key;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            ForeignKeys = true,
            Pooling = false,
        }.ToString();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var version = connection.CreateCommand();
        version.Transaction = transaction;
        version.CommandText = "PRAGMA user_version";
        var storedVersion = Convert.ToInt32(version.ExecuteScalar());
        if (storedVersion == 0)
        {
            Execute(connection, transaction, Schema);
            storedVersion = 1;
        }
        if (storedVersion == 1)
        {
            Execute(connection, transaction, SnapshotAuthorityMigration);
            storedVersion = 2;
        }
        if (storedVersion == 2)
        {
            Execute(connection, transaction, TitleConflictMigration);
            storedVersion = 3;
        }
        if (storedVersion == 3)
        {
            Execute(connection, transaction, SavedTitleHistoryMigration);
            storedVersion = 4;
        }
        if (storedVersion == 4)
        {
            Execute(connection, transaction, TaskTypeActivationMigration);
            storedVersion = 5;
        }
        if (storedVersion == 5)
        {
            Execute(connection, transaction, TaskDeletionMigration);
            storedVersion = 6;
        }
        if (storedVersion == 6)
        {
            Execute(connection, transaction, TaskCreationMigration);
            storedVersion = 7;
        }
        if (storedVersion == 7)
        {
            Execute(connection, transaction, AssignmentMigration);
            storedVersion = 8;
        }
        if (storedVersion == 8)
        {
            Execute(connection, transaction, AssignmentCapacityMigration);
            storedVersion = 9;
        }
        if (storedVersion == 9)
        {
            Execute(connection, transaction, OfflineAssignmentMigration);
            storedVersion = 10;
        }
        if (storedVersion == 10)
        {
            Execute(connection, transaction, AssignmentConflictMigration);
            storedVersion = 11;
        }
        if (storedVersion == 11)
        {
            Execute(connection, transaction, DurationChangeMigration);
            storedVersion = 12;
        }
        if (storedVersion == 12)
        {
            Execute(connection, transaction, DurationConflictMigration);
            storedVersion = 13;
        }
        if (storedVersion == 13)
        {
            Execute(connection, transaction, AssignmentResolutionSourceMigration);
            storedVersion = 14;
        }
        if (storedVersion == 14)
        {
            Execute(connection, transaction, TaskMoveMigration);
            storedVersion = 15;
        }
        if (storedVersion != 15)
            throw new JournalException("journal_schema_unsupported");
        transaction.Commit();
    }

    internal bool IsForScope(PlanScope scope) => _scope == scope.Key;

    public bool IsInitialized
    {
        get
        {
            using var connection = Open();
            using var command = Command(connection, null, "SELECT 1 FROM plans WHERE scope = $scope");
            return command.ExecuteScalar() is not null;
        }
    }

    public void Initialize(PlanCheckpoint checkpoint) => Write((connection, transaction) =>
    {
        InsertPlanIfMissing(connection, transaction, checkpoint);
        if (!ReadPlan(connection, transaction).Checkpoint.Matches(checkpoint))
            throw new JournalException("checkpoint_mismatch");
        return true;
    });

    private bool InsertPlanIfMissing(SqliteConnection connection, SqliteTransaction transaction, PlanCheckpoint checkpoint) =>
        Execute(connection, transaction, """
            INSERT INTO plans (scope, checkpoint) VALUES ($scope, $checkpoint) ON CONFLICT(scope) DO NOTHING
            """, ("$checkpoint", Pack(checkpoint))) == 1;

    public void StoreSnapshot(OfflineSnapshot snapshot)
    {
        EnsureCompatibleSnapshot(snapshot);
        Write((connection, transaction) =>
        {
            if (snapshot.EditableTaskIds is not null || ReadSnapshotAuthority(connection, transaction).ServerTime is not null)
                throw new JournalException("managed_workflow_required");
            return WriteSnapshot(connection, transaction, snapshot);
        });
    }

    internal Guid SnapshotGeneration()
    {
        using var connection = Open();
        return ReadSnapshotAuthority(connection, null).Generation;
    }

    internal void StoreManagedSnapshot(OfflineSnapshot snapshot, VerifiedServerClock clock, DateTimeOffset serverTime, Guid generation)
    {
        EnsureCompatibleSnapshot(snapshot);
        Write((connection, transaction) =>
        {
            var authority = ReadSnapshotAuthority(connection, transaction);
            var current = ReadSnapshot(connection, transaction);
            if (authority.Generation != generation ||
                (current is null && authority.ServerTime is { } watermark && serverTime <= watermark))
                throw new JournalException("snapshot_invalidated");
            if (current is not null && (current.ValidFrom > snapshot.ValidFrom ||
                (authority.ServerTime is { } previous && serverTime < previous)))
                throw new JournalException("snapshot_changed");
            EnsureFresh(snapshot, clock.UtcNowForAnchor(serverTime));
            WriteSnapshot(connection, transaction, snapshot);
            return WriteSnapshotAuthority(connection, transaction, generation, serverTime);
        });
    }

    public void InvalidateSnapshot() => Write((connection, transaction) =>
    {
        var authority = ReadSnapshotAuthority(connection, transaction);
        WriteSnapshotAuthority(connection, transaction, Guid.NewGuid(), authority.ServerTime);
        return Execute(connection, transaction, "DELETE FROM snapshots WHERE scope = $scope");
    });

    private int WriteSnapshot(SqliteConnection connection, SqliteTransaction transaction, OfflineSnapshot snapshot) =>
        Execute(connection, transaction, """
            INSERT INTO snapshots (scope, payload) VALUES ($scope, $payload)
            ON CONFLICT(scope) DO UPDATE SET payload = excluded.payload
            """, ("$payload", Pack(snapshot)));

    private int WriteSnapshotAuthority(SqliteConnection connection, SqliteTransaction transaction, Guid generation,
        DateTimeOffset? serverTime) =>
        Execute(connection, transaction, """
            INSERT INTO snapshot_authorities (scope, generation, server_time) VALUES ($scope, $generation, $time)
            ON CONFLICT(scope) DO UPDATE SET generation = excluded.generation, server_time = excluded.server_time
            """, ("$generation", Id(generation)), ("$time", serverTime is { } time ? Pack(time) : null));

    private (Guid Generation, DateTimeOffset? ServerTime) ReadSnapshotAuthority(SqliteConnection connection,
        SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "SELECT generation, server_time FROM snapshot_authorities WHERE scope = $scope");
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : Unpack<DateTimeOffset>(reader.GetString(1)))
            : (Guid.Empty, null);
    }

    public OfflineSnapshot? ReadSnapshot()
    {
        using var connection = Open();
        return ReadSnapshot(connection, null);
    }

    public IReadOnlyList<JournalEdit> ReadEdits()
    {
        using var connection = Open();
        return ReadEdits(connection, null);
    }

    private IReadOnlyList<JournalEdit> ReadEdits(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT edits.payload, edits.snapshot, edits.state, edits.batch_id,
                   edits.before_fingerprint, edits.after_fingerprint, batches.state, edits.title_command_id
            FROM edits
            LEFT JOIN batches ON batches.scope = edits.scope AND batches.batch_id = edits.batch_id
            WHERE edits.scope = $scope ORDER BY edits.sequence
            """);
        using var reader = command.ExecuteReader();
        var edits = new List<JournalEdit>();
        while (reader.Read())
            edits.Add(ParseEdit(reader, reader.IsDBNull(6) ? null : (BatchState)reader.GetInt32(6),
                reader.IsDBNull(7) ? null : Guid.Parse(reader.GetString(7))));
        return edits.AsReadOnly();
    }

    public void Prepare(Guid sessionId, LocalChange change, string beforeFingerprint, string expectedAfterFingerprint,
        DateTimeOffset? verifiedServerTime) =>
        Prepare(sessionId, (connection, transaction) => ValidatePolicy(connection, transaction, verifiedServerTime),
            (_, _) => new[] { (change, beforeFingerprint, expectedAfterFingerprint) });

    internal Guid[] PrepareManagedTitles(Guid sessionId, VerifiedServerClock clock, OfflineSnapshot expectedSnapshot,
        Guid generation, DateTimeOffset serverTime,
        Func<IReadOnlyList<JournalEdit>, IReadOnlyList<(LocalChange Change, string Before, string After)>> createEdits) =>
        Prepare(sessionId, (connection, transaction) =>
        {
            ValidateActiveManagedAuthority(connection, transaction, expectedSnapshot, serverTime, generation, clock);
            return expectedSnapshot;
        }, (connection, transaction) => createEdits(ReadEdits(connection, transaction)), Guid.NewGuid());

    private Guid[] Prepare(Guid sessionId, Func<SqliteConnection, SqliteTransaction, OfflineSnapshot> validateAuthority,
        Func<SqliteConnection, SqliteTransaction, IReadOnlyList<(LocalChange Change, string Before, string After)>> createEdits,
        Guid? titleCommandId = null)
    {
        JournalValue.Required(sessionId, nameof(sessionId));
        return Write((connection, transaction) =>
        {
            var plan = ReadPlan(connection, transaction);
            EnsureNoPendingSave(plan);
            EnsureNoPendingStructure(connection, transaction);
            var policy = validateAuthority(connection, transaction);
            var last = LastDraft(connection, transaction);
            if (last is { } draft)
            {
                if (draft.SessionId != sessionId)
                    throw new JournalException("session_conflict");
                if (draft.State != EditState.Applied)
                    throw new JournalException("edit_not_applied");
            }
            var fingerprint = last?.AfterFingerprint ?? plan.Checkpoint.Fingerprint;
            var edits = createEdits(connection, transaction);
            foreach (var (change, before, after) in edits)
            {
                JournalValue.Required(before, nameof(before));
                JournalValue.Required(after, nameof(after));
                CheckFields(policy, change);
                if (before != fingerprint)
                    throw new JournalException("checkpoint_mismatch");
                InsertEdit(connection, transaction, sessionId, change, before, after, policy, EditState.Prepared, titleCommandId);
                fingerprint = after;
            }
            return edits.Select(edit => edit.Change.OpId).ToArray();
        });
    }

    private void InsertEdit(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, LocalChange change,
        string beforeFingerprint, string afterFingerprint, OfflineSnapshot snapshot, EditState state, Guid? titleCommandId = null)
    {
        if (Execute(connection, transaction, """
            INSERT INTO edits (scope, op_id, session_id, before_fingerprint, after_fingerprint, payload, snapshot, state, title_command_id)
            VALUES ($scope, $op, $session, $before, $after, $payload, $snapshot, $state, $titleCommand)
            ON CONFLICT(scope, op_id) DO NOTHING
            """, ("$op", Id(change.OpId)), ("$session", Id(sessionId)), ("$before", beforeFingerprint),
            ("$after", afterFingerprint), ("$payload", Pack(change)), ("$snapshot", Pack(snapshot)), ("$state", state),
            ("$titleCommand", titleCommandId is { } commandId ? Id(commandId) : null)) != 1)
            throw new JournalException("operation_exists");
    }

    public void MarkApplied(Guid sessionId, Guid opId, string observedAfterFingerprint) => Write((connection, transaction) =>
    {
        EnsureNoPendingSave(ReadPlan(connection, transaction));
        using var command = Command(connection, transaction, """
            SELECT session_id, after_fingerprint, state FROM edits WHERE scope = $scope AND op_id = $op
            """, ("$op", Id(opId)));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new JournalException("edit_missing");
        if (reader.GetString(0) != Id(sessionId))
            throw new JournalException("session_conflict");
        if (reader.GetString(1) != observedAfterFingerprint)
            throw new JournalException("checkpoint_mismatch");
        var state = (EditState)reader.GetInt32(2);
        if (state is not (EditState.Prepared or EditState.Applied))
            throw new JournalException("edit_transition_invalid");
        reader.Close();
        return Execute(connection, transaction, """
            UPDATE edits SET state = $applied WHERE scope = $scope AND op_id = $op
            """, ("$applied", EditState.Applied), ("$op", Id(opId)));
    });

    public PlanCheckpoint BeginSave(Guid sessionId, string observedFingerprint) => Write((connection, transaction) =>
    {
        EnsureNoPendingStructure(connection, transaction);
        var plan = ReadPlan(connection, transaction);
        if (plan.Pending is { } pending)
        {
            if (plan.PendingSession != sessionId)
                throw new JournalException("session_conflict");
            if (pending.Fingerprint != observedFingerprint)
                throw new JournalException("checkpoint_mismatch");
            return pending;
        }

        if (LastDraft(connection, transaction) is not { } draft)
        {
            if (plan.Checkpoint.Fingerprint != observedFingerprint)
                throw new JournalException("checkpoint_mismatch");
            return plan.Checkpoint;
        }
        if (draft.SessionId != sessionId)
            throw new JournalException("session_conflict");
        if (draft.State != EditState.Applied)
            throw new JournalException("edit_not_applied");
        if (draft.AfterFingerprint != observedFingerprint)
            throw new JournalException("checkpoint_mismatch");

        var checkpoint = new PlanCheckpoint(Guid.NewGuid(), observedFingerprint);
        RecordPendingCheckpoint(connection, transaction, sessionId, checkpoint);
        return checkpoint;
    });

    internal PlanCheckpoint? BeginTaskTypeActivation(Guid sessionId, PlanCheckpoint current, string typedFingerprint,
        OfflineSnapshot authority, OfflineSnapshot typedAuthority, Guid generation, DateTimeOffset serverTime,
        VerifiedServerClock clock) =>
        Write<PlanCheckpoint?>((connection, transaction) =>
        {
            EnsureSavedDocument(connection, transaction, current);
            ValidateActiveManagedAuthority(connection, transaction, authority, serverTime, generation, clock);
            if (ReadEdits(connection, transaction).Any(edit => edit.State is EditState.Saved or EditState.Queued or EditState.Undone))
                return null;
            var checkpoint = new PlanCheckpoint(Guid.NewGuid(), typedFingerprint);
            RecordPendingCheckpoint(connection, transaction, sessionId, checkpoint);
            var activation = new TaskTypeActivation(authority, typedAuthority, generation, serverTime);
            Execute(connection, transaction, "UPDATE plans SET pending_type_activation = $activation WHERE scope = $scope",
                ("$activation", Pack(activation)));
            return checkpoint;
        });

    public bool RecoverTaskTypeActivation(PlanCheckpoint persistedCheckpoint) => Write((connection, transaction) =>
    {
        var plan = ReadPlan(connection, transaction);
        if (plan.Pending?.Matches(persistedCheckpoint) != true || ReadTaskTypeActivation(connection, transaction) is null)
            return false;
        ConfirmSave(connection, transaction, persistedCheckpoint, plan.PendingSession!.Value);
        return true;
    });

    private TaskTypeActivation? ReadTaskTypeActivation(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, "SELECT pending_type_activation FROM plans WHERE scope = $scope");
        return command.ExecuteScalar() is string payload ? Unpack<TaskTypeActivation>(payload) : null;
    }

    private void RecordPendingCheckpoint(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId,
        PlanCheckpoint checkpoint) =>
        Execute(connection, transaction, """
            UPDATE plans SET pending_checkpoint = $checkpoint, pending_session = $session WHERE scope = $scope
            """, ("$checkpoint", Pack(checkpoint)), ("$session", Id(sessionId)));

    public void CompleteSave(Guid sessionId, PlanCheckpoint persistedCheckpoint) => Write((connection, transaction) =>
    {
        var plan = ReadPlan(connection, transaction);
        if (plan.Pending is null && plan.Checkpoint.Matches(persistedCheckpoint))
            return true;
        if (plan.Pending is null || !plan.Pending.Matches(persistedCheckpoint))
            throw new JournalException("checkpoint_mismatch");
        if (plan.PendingSession != sessionId)
            throw new JournalException("session_conflict");
        ConfirmSave(connection, transaction, persistedCheckpoint, sessionId);
        return true;
    });

    // The caller must hold the managed file open exclusively and read the checkpoint from disk.
    public RecoveryResult Recover(PlanCheckpoint persistedCheckpoint) => Recover(persistedCheckpoint, initializeIfMissing: false);

    internal RecoveryResult InitializeOrRecover(PlanCheckpoint persistedCheckpoint, bool promoteActivationAuthority) =>
        Recover(persistedCheckpoint, initializeIfMissing: true, promoteActivationAuthority);

    private RecoveryResult Recover(PlanCheckpoint persistedCheckpoint, bool initializeIfMissing, bool promoteActivationAuthority = true) =>
        Write((connection, transaction) =>
    {
        var assignment = ReadAssignment(connection, transaction, null);
        var duration = ReadDurationChange(connection, transaction, null);
        var move = ReadTaskMove(connection, transaction, null);
        var stagedSource = assignment is { QueuedOffline: true, State: AssignmentState.CandidateSaved or AssignmentState.Submitted }
            ? assignment.OriginalCheckpoint
            : duration is { State: DurationChangeState.CandidateSaved or DurationChangeState.Submitted }
                ? duration.OriginalCheckpoint
                : move is { State: TaskMoveState.CandidateSaved or TaskMoveState.Submitted } ? move.OriginalCheckpoint : null;
        if (stagedSource is not null)
        {
            var saved = ReadPlan(connection, transaction);
            // Only structural recovery can install a saved candidate.
            return saved.Pending is null && stagedSource.Matches(persistedCheckpoint) &&
                saved.Checkpoint.Matches(persistedCheckpoint) && LastDraft(connection, transaction) is null
                ? RecoveryResult.Unchanged : RecoveryResult.ReconciliationRequired;
        }
        EnsureNoPendingStructure(connection, transaction);
        if (initializeIfMissing && InsertPlanIfMissing(connection, transaction, persistedCheckpoint))
            return RecoveryResult.Unchanged;

        var plan = ReadPlan(connection, transaction);
        if (plan.Pending is { } pending && pending.Matches(persistedCheckpoint))
        {
            try
            {
                ConfirmSave(connection, transaction, pending, plan.PendingSession!.Value, promoteActivationAuthority);
                return RecoveryResult.SaveCompleted;
            }
            catch (JournalException error) when (error.Code is "snapshot_invalidated" or "snapshot_changed")
            {
                // Keep the existing queue until the persisted document and authority can be reconciled.
                return RecoveryResult.ReconciliationRequired;
            }
        }
        if (!plan.Checkpoint.Matches(persistedCheckpoint))
            return RecoveryResult.ReconciliationRequired;

        var discarded = DiscardDraft(connection, transaction, null);
        if (plan.Pending is { } abandoned)
        {
            discarded += AbandonTitleConflictSave(connection, transaction, abandoned.Id);
            discarded += AbandonSavedTitleHistory(connection, transaction, abandoned.Id);
        }
        ClearPendingSave(connection, transaction);
        return discarded == 0 ? RecoveryResult.Unchanged : RecoveryResult.UnsavedDiscarded;
    });

    public int DiscardUnsaved(Guid sessionId) => Write((connection, transaction) =>
    {
        EnsureNoPendingSave(ReadPlan(connection, transaction));
        return DiscardDraft(connection, transaction, sessionId);
    });

    private (PlanCheckpoint Checkpoint, PlanCheckpoint? Pending, Guid? PendingSession) ReadPlan(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT checkpoint, pending_checkpoint, pending_session FROM plans WHERE scope = $scope
            """);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new JournalException("plan_unbound");
        return (Unpack<PlanCheckpoint>(reader.GetString(0)),
            reader.IsDBNull(1) ? null : Unpack<PlanCheckpoint>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)));
    }

    private (Guid SessionId, EditState State, string AfterFingerprint)? LastDraft(
        SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT session_id, state, after_fingerprint FROM edits
            WHERE scope = $scope AND state IN ($prepared, $applied) ORDER BY sequence DESC LIMIT 1
            """, ("$prepared", EditState.Prepared), ("$applied", EditState.Applied));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (Guid.Parse(reader.GetString(0)), (EditState)reader.GetInt32(1), reader.GetString(2)) : null;
    }

    private static void EnsureNoPendingSave((PlanCheckpoint Checkpoint, PlanCheckpoint? Pending, Guid? PendingSession) plan)
    {
        if (plan.Pending is not null)
            throw new JournalException("save_pending");
    }

    private void EnsureSavedDocument(SqliteConnection connection, SqliteTransaction transaction, PlanCheckpoint checkpoint)
    {
        EnsureNoPendingStructure(connection, transaction);
        var plan = ReadPlan(connection, transaction);
        EnsureNoPendingSave(plan);
        if (!plan.Checkpoint.Matches(checkpoint))
            throw new JournalException("checkpoint_mismatch");
        if (LastDraft(connection, transaction) is not null)
            throw new JournalException("unsaved_edits");
    }

    private void ConfirmSave(SqliteConnection connection, SqliteTransaction transaction, PlanCheckpoint checkpoint, Guid session,
        bool promoteActivationAuthority = true)
    {
        ConfirmTitleConflictSave(connection, transaction, checkpoint, session);
        ConfirmSavedTitleHistory(connection, transaction, checkpoint, session);
        if (promoteActivationAuthority && ReadTaskTypeActivation(connection, transaction) is { } activation)
        {
            var authority = ReadSnapshotAuthority(connection, transaction);
            if (authority.Generation == activation.Generation && authority.ServerTime == activation.ServerTime &&
                ReadSnapshot(connection, transaction)?.Matches(activation.Previous) == true)
                WriteSnapshot(connection, transaction, activation.Typed);
        }
        CloseRedoOnSavedTitles(connection, transaction, session);
        Execute(connection, transaction, """
            UPDATE edits SET state = $saved WHERE scope = $scope AND session_id = $session AND state = $applied;
            UPDATE plans SET checkpoint = $checkpoint, pending_checkpoint = NULL, pending_session = NULL,
                pending_type_activation = NULL WHERE scope = $scope
            """, ("$saved", EditState.Saved), ("$session", Id(session)), ("$applied", EditState.Applied),
            ("$checkpoint", Pack(checkpoint)));
    }

    private void ClearPendingSave(SqliteConnection connection, SqliteTransaction transaction) =>
        Execute(connection, transaction,
            "UPDATE plans SET pending_checkpoint = NULL, pending_session = NULL, pending_type_activation = NULL WHERE scope = $scope");

    private int DiscardDraft(SqliteConnection connection, SqliteTransaction transaction, Guid? session) =>
        Execute(connection, transaction, """
            UPDATE edits SET state = $discarded WHERE scope = $scope AND state IN ($prepared, $applied)
              AND ($session IS NULL OR session_id = $session)
            """, ("$discarded", EditState.Discarded), ("$prepared", EditState.Prepared), ("$applied", EditState.Applied),
            ("$session", session is { } id ? Id(id) : null));

    private OfflineSnapshot? ReadSnapshot(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "SELECT payload FROM snapshots WHERE scope = $scope");
        return command.ExecuteScalar() is string payload ? Unpack<OfflineSnapshot>(payload) : null;
    }

    private OfflineSnapshot ValidatePolicy(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset? time,
        OfflineSnapshot? expectedSnapshot = null)
    {
        var snapshot = ReadSnapshot(connection, transaction) ?? throw new JournalException("snapshot_missing");
        EnsureCompatibleSnapshot(snapshot);
        if (snapshot.EditableTaskIds is not null && expectedSnapshot is null)
            throw new JournalException("managed_workflow_required");
        if (expectedSnapshot is not null && !snapshot.Matches(expectedSnapshot))
            throw new JournalException("snapshot_changed");
        EnsureFresh(snapshot, time);
        return snapshot;
    }

    internal static void EnsureFresh(OfflineSnapshot snapshot, DateTimeOffset? time)
    {
        if (!time.HasValue)
            throw new JournalException("clock_unverified");
        if (time.Value < snapshot.ValidFrom)
            throw new JournalException("snapshot_not_yet_valid");
        if (time.Value >= snapshot.ValidUntil)
            throw new JournalException("snapshot_expired");
    }

    private void EnsureCompatibleSnapshot(OfflineSnapshot snapshot)
    {
        if (snapshot.Scope.Key != _scope)
            throw new JournalException("snapshot_scope_mismatch");
        if (!snapshot.Complete)
            throw new JournalException("snapshot_incomplete");
        if (snapshot.SchemaVersion != 1)
            throw new JournalException("snapshot_schema_unsupported");
    }

    private static void CheckFields(OfflineSnapshot policy, LocalChange change)
    {
        foreach (var field in change.Fields)
        {
            var taskGrants = policy.TaskGrantsFor(field.FieldKey);
            if (!policy.EditableFields.Contains(field.FieldKey, StringComparer.Ordinal) ||
                (taskGrants is not null &&
                 (change.EntityType != "Task" || !taskGrants.Contains(change.EntityId, StringComparer.Ordinal))))
                throw new JournalException("offline_edit_forbidden");
        }
    }

    private static JournalEdit ParseEdit(SqliteDataReader reader, BatchState? batchState = null, Guid? titleCommandId = null) =>
        new(Unpack<LocalChange>(reader.GetString(0)), Unpack<OfflineSnapshot>(reader.GetString(1)),
            (EditState)reader.GetInt32(2), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)),
            reader.GetString(4), reader.GetString(5), batchState, titleCommandId);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous = FULL";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var result = action(connection, transaction);
        transaction.Commit();
        return result;
    }

    private int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$scope", _scope);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value is Enum number ? (object)Convert.ToInt32(number) : value ?? DBNull.Value);
        return command;
    }

    private static string Id(Guid value) => value.ToString("D");
    private static string Pack<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Unpack<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new JournalException("journal_corrupt");

    private sealed class TaskTypeActivation
    {
        public OfflineSnapshot Previous { get; }
        public OfflineSnapshot Typed { get; }
        public Guid Generation { get; }
        public DateTimeOffset ServerTime { get; }

        public TaskTypeActivation(OfflineSnapshot previous, OfflineSnapshot typed, Guid generation, DateTimeOffset serverTime)
        {
            Previous = previous;
            Typed = typed;
            Generation = generation;
            ServerTime = serverTime;
        }
    }

    private const string TaskTypeActivationMigration = """
        ALTER TABLE plans ADD COLUMN pending_type_activation TEXT;
        PRAGMA user_version = 5;
        """;

    private const string SnapshotAuthorityMigration = """
        CREATE TABLE snapshot_authorities (
            scope TEXT PRIMARY KEY,
            generation TEXT NOT NULL,
            server_time TEXT
        );
        INSERT INTO snapshot_authorities (scope, generation, server_time)
        SELECT scope, '00000000-0000-0000-0000-000000000000', json_quote(json_extract(payload, '$.validFrom'))
        FROM snapshots WHERE json_type(payload, '$.editableTaskIds') = 'array';
        ALTER TABLE batches ADD COLUMN rejected_batch_id TEXT;
        PRAGMA user_version = 2;
        """;

    private const string Schema = """
        CREATE TABLE plans (
            scope TEXT PRIMARY KEY,
            checkpoint TEXT NOT NULL,
            pending_checkpoint TEXT,
            pending_session TEXT
        );
        CREATE TABLE snapshots (
            scope TEXT PRIMARY KEY REFERENCES plans(scope),
            payload TEXT NOT NULL
        );
        CREATE TABLE batches (
            scope TEXT NOT NULL REFERENCES plans(scope),
            batch_id TEXT NOT NULL,
            state INTEGER NOT NULL,
            operation_ids TEXT NOT NULL,
            request_json TEXT NOT NULL,
            receipt_json TEXT,
            conflict_code TEXT,
            PRIMARY KEY (scope, batch_id)
        );
        CREATE TABLE edits (
            sequence INTEGER PRIMARY KEY,
            scope TEXT NOT NULL REFERENCES plans(scope),
            op_id TEXT NOT NULL,
            session_id TEXT NOT NULL,
            before_fingerprint TEXT NOT NULL,
            after_fingerprint TEXT NOT NULL,
            payload TEXT NOT NULL,
            snapshot TEXT NOT NULL,
            state INTEGER NOT NULL,
            batch_id TEXT,
            UNIQUE (scope, op_id),
            FOREIGN KEY (scope, batch_id) REFERENCES batches(scope, batch_id)
        );
        CREATE INDEX edits_scope_state ON edits (scope, state, sequence);
        CREATE INDEX edits_scope_batch ON edits (scope, batch_id);
        PRAGMA user_version = 1;
        """;
}
