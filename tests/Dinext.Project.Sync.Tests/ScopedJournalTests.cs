using Dinext.Project.Sync;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedJournalTests : IDisposable
{
    private static readonly DateTimeOffset ValidFrom = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
    private static readonly DateTimeOffset ValidUntil = ValidFrom.AddHours(1);
    private static readonly PlanScope Scope = new("https://planning.example.test", "manager@example.test", "P1", "plan-1");
    private static readonly ProfileStamp Profile = new("operations", 2, 1, new string('a', 64));
    private static readonly PlanCheckpoint Initial = new(Guid.NewGuid(), "original");
    private readonly string _directory = Directory.CreateTempSubdirectory("dinext-project-journal-").FullName;
    private readonly Guid _session = Guid.NewGuid();
    private string Database => Path.Combine(_directory, "journal.sqlite");
    private ScopedJournal Journal => new(Database, Scope);

    [Fact]
    public void RequiresFreshCompleteSnapshotAndTrustedTimeBeforePreparing()
    {
        var journal = Journal;
        journal.Initialize(Initial);
        var change = Change();
        AssertCode("snapshot_missing", () => Prepare(journal, change, ValidFrom));
        AssertCode("snapshot_incomplete", () => journal.StoreSnapshot(Snapshot(complete: false)));
        AssertCode("snapshot_schema_unsupported", () => journal.StoreSnapshot(Snapshot(schemaVersion: 2)));
        journal.StoreSnapshot(Snapshot());
        AssertCode("clock_unverified", () => Prepare(journal, change, null));
        AssertCode("snapshot_not_yet_valid", () => Prepare(journal, change, ValidFrom.AddTicks(-1)));
        AssertCode("snapshot_expired", () => Prepare(journal, change, ValidUntil));
        AssertCode("offline_edit_forbidden", () => Prepare(journal, Change(field: "task.secret"), ValidFrom));
        Assert.Empty(journal.ReadEdits());

        Prepare(journal, change, ValidFrom);
        Assert.Equal(EditState.Prepared, Assert.Single(journal.ReadEdits()).State);
    }

    [Fact]
    public void IncompleteRefreshCannotReplaceCompletePolicyAndRevocationRetainsQueue()
    {
        var journal = Journal;
        Initialize(journal);
        Save(journal);
        AssertCode("snapshot_incomplete", () => journal.StoreSnapshot(Snapshot(complete: false)));
        Assert.True(journal.ReadSnapshot()?.Complete);
        journal.InvalidateSnapshot();
        AssertCode("snapshot_missing", () => Prepare(journal, Change(), ValidFrom, before: "changed"));
        Assert.Equal(EditState.Saved, Assert.Single(journal.ReadEdits()).State);
    }

    [Fact]
    public void ScopeIncludesSiteUserProjectAndPlan()
    {
        var first = Journal;
        Initialize(first);
        var change = Save(first);
        var original = Assert.Single(first.ReadEdits());
        Assert.Equal(change.OpId, original.Change.OpId);

        PlanScope[] otherScopes =
        [
            new("https://other.example.test", Scope.User, Scope.ProjectId, Scope.PlanId),
            new(Scope.Site, "reader@example.test", Scope.ProjectId, Scope.PlanId),
            new(Scope.Site, Scope.User, "P2", Scope.PlanId),
            new(Scope.Site, Scope.User, Scope.ProjectId, "plan-2"),
        ];
        foreach (var otherScope in otherScopes)
        {
            var other = new ScopedJournal(Database, otherScope);
            other.Initialize(Initial);
            Assert.Null(other.ReadSnapshot());
            Assert.Empty(other.ReadEdits());
            Assert.Null(other.ReadBatch(Guid.NewGuid()));
            AssertCode("snapshot_scope_mismatch", () => other.StoreSnapshot(Snapshot()));
            AssertCode("edit_missing", () => other.MarkApplied(_session, change.OpId, "changed"));
        }
    }

    [Fact]
    public void ClosingWithoutSavingKeepsPreviouslySavedChanges()
    {
        var journal = Journal;
        Initialize(journal);
        var first = Save(journal);
        var second = Change();
        Prepare(journal, second, ValidFrom, before: "changed", after: "unsaved");
        journal.MarkApplied(_session, second.OpId, "unsaved");
        Assert.Equal(1, journal.DiscardUnsaved(_session));

        var reloaded = Journal.ReadEdits();
        Assert.Equal([EditState.Saved, EditState.Discarded], reloaded.Select(edit => edit.State));
        Assert.Equal(first.OpId, reloaded[0].Change.OpId);
        Assert.Equal(second.OpId, reloaded[1].Change.OpId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    public void UpgradingLegacyJournalPreservesSnapshotEditsAndFrozenReceipt(int version)
    {
        var journal = Journal;
        Initialize(journal);
        var saved = Save(journal);
        var batchId = Guid.NewGuid();
        var request = Request(batchId, saved.OpId);
        journal.FreezeBatch(batchId, [saved.OpId], request, ValidFrom);
        var receipt = $"{{\"batchId\":\"{batchId:D}\"}}";
        journal.RecordReceipt(batchId, receipt);

        using (var connection = new SqliteConnection($"Data Source={Database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {version}";
            command.ExecuteNonQuery();
            command.CommandText = "DROP TABLE task_moves";
            command.ExecuteNonQuery();
            if (version < 13)
            {
                command.CommandText = version == 12
                    ? "ALTER TABLE duration_changes DROP COLUMN resolution_json"
                    : "DROP TABLE duration_changes";
                command.ExecuteNonQuery();
            }
            if (version < 8)
            {
                command.CommandText = "DROP TABLE assignment_changes";
                command.ExecuteNonQuery();
            }
            else if (version < 14)
            {
                command.CommandText = "ALTER TABLE assignment_changes DROP COLUMN source_conflict_batch_id";
                command.ExecuteNonQuery();
                if (version < 11)
                {
                    command.CommandText = "ALTER TABLE assignment_changes DROP COLUMN conflict_code";
                    command.ExecuteNonQuery();
                }
                if (version < 10)
                {
                    command.CommandText = "ALTER TABLE assignment_changes DROP COLUMN queued_offline";
                    command.ExecuteNonQuery();
                }
                if (version == 8)
                {
                    command.CommandText = "ALTER TABLE assignment_changes DROP COLUMN capacity_checked";
                    command.ExecuteNonQuery();
                }
            }
            if (version < 7)
            {
                command.CommandText = "DROP TABLE task_creations";
                command.ExecuteNonQuery();
            }
            if (version < 6)
            {
                command.CommandText = "DROP TABLE task_deletions";
                command.ExecuteNonQuery();
            }
            if (version < 5)
            {
                command.CommandText = "ALTER TABLE plans DROP COLUMN pending_type_activation";
                command.ExecuteNonQuery();
            }
            if (version < 4)
            {
                command.CommandText = """
                    DROP TABLE title_history_transitions;
                    ALTER TABLE edits DROP COLUMN title_command_id;
                    """;
                command.ExecuteNonQuery();
            }
            if (version < 3)
            {
                command.CommandText = "DROP TABLE title_conflict_resolutions";
                command.ExecuteNonQuery();
            }
            if (version == 1)
            {
                command.CommandText = """
                    DROP TABLE snapshot_authorities;
                    UPDATE snapshots SET payload = json_remove(payload, '$.editableTaskIds');
                    UPDATE edits SET snapshot = json_remove(snapshot, '$.editableTaskIds');
                    ALTER TABLE batches DROP COLUMN rejected_batch_id;
                    """;
                command.ExecuteNonQuery();
            }
        }

        var upgraded = Journal;
        Assert.Null(upgraded.ReadSnapshot()?.EditableTaskIds);
        Assert.Equal(saved.OpId, Assert.Single(upgraded.ReadEdits()).Change.OpId);
        Assert.Equal(EditState.Queued, Assert.Single(upgraded.ReadEdits()).State);
        Assert.Equal(request, upgraded.ReadBatch(batchId)?.RequestJson);
        Assert.Equal(receipt, upgraded.ReadBatch(batchId)?.ReceiptJson);
        using var reopened = new SqliteConnection($"Data Source={Database};Pooling=False");
        reopened.Open();
        using var takeVersion = reopened.CreateCommand();
        takeVersion.CommandText = "PRAGMA user_version";
        Assert.Equal(15L, takeVersion.ExecuteScalar());
    }

    [Fact]
    public void RecoveryConfirmsSaveWhenFileContainsPendingCheckpoint()
    {
        var journal = Journal;
        Initialize(journal);
        var change = Change();
        Prepare(journal, change, ValidFrom);
        journal.MarkApplied(_session, change.OpId, "changed");
        var pending = journal.BeginSave(_session, "changed");
        Assert.Equal(EditState.Applied, Assert.Single(journal.ReadEdits()).State);

        Assert.Equal(RecoveryResult.SaveCompleted, Journal.Recover(pending));
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(pending));
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RecoveryDiscardsOnlyUnconfirmedChangesWhenOriginalFilePersists(bool applied, bool beganSave)
    {
        var journal = Journal;
        Initialize(journal);
        var change = Change();
        Prepare(journal, change, ValidFrom);
        if (applied)
            journal.MarkApplied(_session, change.OpId, "changed");
        if (beganSave)
            journal.BeginSave(_session, "changed");

        Assert.Equal(RecoveryResult.UnsavedDiscarded, Journal.Recover(Initial));
        Assert.Equal(EditState.Discarded, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void RecoveryRequiresReconciliationForMismatchedFileAndPreservesWork()
    {
        var journal = Journal;
        Initialize(journal);
        Save(journal);
        var change = Change();
        Prepare(journal, change, ValidFrom, before: "changed", after: "newer");
        journal.MarkApplied(_session, change.OpId, "newer");
        var pending = journal.BeginSave(_session, "newer");

        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(Initial));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(new PlanCheckpoint(pending.Id, "tampered")));
        var edits = Journal.ReadEdits();
        Assert.Equal([EditState.Saved, EditState.Applied], edits.Select(edit => edit.State));
        Assert.Equal("changed", edits[1].BeforeFingerprint);
        Assert.Equal("newer", edits[1].ExpectedAfterFingerprint);
        Assert.Equal(RecoveryResult.SaveCompleted, Journal.Recover(pending));
    }

    [Fact]
    public void FrozenBatchAndReceiptSurviveRestartAndRejectKeyReuse()
    {
        var journal = Journal;
        Initialize(journal);
        var change = Save(journal);
        var batchId = Guid.NewGuid();
        var request = Request(batchId, change.OpId);
        journal.FreezeBatch(batchId, [change.OpId], request, ValidFrom);

        var reopened = Journal;
        Assert.Equal(request, reopened.FreezeBatch(batchId, [change.OpId], request, ValidFrom).RequestJson);
        AssertCode("batch_key_conflict", () => reopened.FreezeBatch(batchId, [change.OpId], request + "\n", ValidFrom));
        var second = Save(reopened, "changed", "newer");
        var anotherBatch = Guid.NewGuid();
        AssertCode("batch_pending", () => reopened.FreezeBatch(anotherBatch, [second.OpId], Request(anotherBatch, second.OpId), ValidFrom));
        var receipt = $"{{\"batchId\":\"{batchId:D}\",\"revision\":\"rev-2\"}}";
        reopened.RecordReceipt(batchId, receipt);

        Assert.Equal(receipt, Journal.ReadOpenBatch()?.ReceiptJson);
        Assert.Equal(BatchState.ReceiptStored, Journal.ReadBatch(batchId)?.State);
        Assert.Equal(EditState.Queued, Journal.ReadEdits()[0].State);
        Journal.ConfirmReceiptApplied(batchId);
        Journal.RecordReceipt(batchId, receipt);
        Journal.ConfirmReceiptApplied(batchId);
        Assert.Equal(BatchState.Acknowledged, Journal.ReadBatch(batchId)?.State);
        Assert.Equal([EditState.Acknowledged, EditState.Saved], Journal.ReadEdits().Select(edit => edit.State));
        Assert.Null(Journal.ReadOpenBatch());
    }

    [Fact]
    public void PolicyChangesAndBusinessConflictsPreserveOriginalIntent()
    {
        var journal = Journal;
        Initialize(journal);
        var change = Save(journal, change: Change(field: "task.workZone", original: "\"N\"", proposed: "null"));
        var batchId = Guid.NewGuid();
        journal.StoreSnapshot(Snapshot(profile: new ProfileStamp("operations", 3, 1, new string('b', 64))));
        AssertCode("policy_changed", () => journal.FreezeBatch(batchId, [change.OpId], Request(batchId, change.OpId), ValidFrom));
        journal.StoreSnapshot(Snapshot(rulesVersion: "rules-13"));
        AssertCode("policy_changed", () => journal.FreezeBatch(batchId, [change.OpId], Request(batchId, change.OpId), ValidFrom));
        journal.StoreSnapshot(Snapshot(catalogVersion: "zones-8"));
        AssertCode("policy_changed", () => journal.FreezeBatch(batchId, [change.OpId], Request(batchId, change.OpId), ValidFrom));
        journal.StoreSnapshot(Snapshot());
        journal.FreezeBatch(batchId, [change.OpId], Request(batchId, change.OpId), ValidFrom);
        journal.RecordConflict(batchId, "stale_revision");

        var reopened = Journal;
        var batch = Assert.IsType<FrozenBatch>(reopened.ReadOpenBatch());
        Assert.Equal(BatchState.Conflict, batch.State);
        Assert.Equal("stale_revision", batch.ConflictCode);
        var edit = Assert.Single(reopened.ReadEdits());
        Assert.Equal(EditState.Queued, edit.State);
        Assert.Equal(2, edit.Snapshot.Profile.ProfileVersion);
        Assert.Equal(Profile.ProfileHash, edit.Snapshot.Profile.ProfileHash);
        Assert.Equal("rules-12", edit.Snapshot.RulesVersion);
        Assert.Equal("zones-7", edit.Snapshot.CatalogVersions["workZones"]);
        Assert.Equal("task.workZone", edit.Change.Fields[0].FieldKey);
        Assert.Equal("\"N\"", edit.Change.Fields[0].OriginalJson);
        Assert.Equal("null", edit.Change.Fields[0].ProposedJson);
        AssertCode("batch_transition_invalid", () => reopened.RecordReceipt(batchId, $"{{\"batchId\":\"{batchId:D}\"}}"));
    }

    [Fact]
    public void MalformedBatchOrWrongReceiptDoesNotChangeDurableState()
    {
        var journal = Journal;
        Initialize(journal);
        var change = Save(journal);
        var batchId = Guid.NewGuid();
        AssertCode("batch_request_mismatch", () =>
            journal.FreezeBatch(batchId, [change.OpId], Request(batchId, Guid.NewGuid()), ValidFrom));
        Assert.Null(Journal.ReadOpenBatch());
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);

        journal.FreezeBatch(batchId, [change.OpId], Request(batchId, change.OpId), ValidFrom);
        AssertCode("receipt_mismatch", () => journal.RecordReceipt(batchId, $"{{\"batchId\":\"{Guid.NewGuid():D}\"}}"));
        Assert.Equal(BatchState.Pending, Journal.ReadOpenBatch()?.State);
    }

    [Fact]
    public void ClockNeedsAnAuthenticatedTimeAnchorAfterInvalidation()
    {
        var clock = new VerifiedServerClock();
        Assert.Null(clock.UtcNow);
        clock.SetServerTime(ValidFrom);
        Assert.InRange(clock.UtcNow!.Value, ValidFrom, ValidFrom.AddMinutes(1));
        clock.Invalidate();
        Assert.Null(clock.UtcNow);
    }

    [Fact]
    public void AnotherSessionCannotMixUnconfirmedEdits()
    {
        var journal = Journal;
        Initialize(journal);
        var change = Change();
        Prepare(journal, change, ValidFrom);
        var anotherSession = Guid.NewGuid();
        AssertCode("session_conflict", () => journal.Prepare(anotherSession, Change(), "original", "changed", ValidFrom));
        AssertCode("session_conflict", () => journal.MarkApplied(anotherSession, change.OpId, "changed"));
        AssertCode("checkpoint_mismatch", () => journal.MarkApplied(_session, change.OpId, "wrong"));
        Assert.Equal(EditState.Prepared, Assert.Single(journal.ReadEdits()).State);
        journal.MarkApplied(_session, change.OpId, "changed");
        AssertCode("checkpoint_mismatch", () => journal.BeginSave(_session, "wrong"));
    }

    private void Initialize(ScopedJournal journal)
    {
        journal.Initialize(Initial);
        journal.StoreSnapshot(Snapshot());
    }

    private LocalChange Save(ScopedJournal journal, string before = "original", string after = "changed", LocalChange? change = null)
    {
        change ??= Change();
        Prepare(journal, change, ValidFrom, before, after);
        journal.MarkApplied(_session, change.OpId, after);
        var pending = journal.BeginSave(_session, after);
        journal.CompleteSave(_session, pending);
        return change;
    }

    private void Prepare(ScopedJournal journal, LocalChange change, DateTimeOffset? time, string before = "original", string after = "changed") =>
        journal.Prepare(_session, change, before, after, time);

    private static OfflineSnapshot Snapshot(bool complete = true, int schemaVersion = 1, ProfileStamp? profile = null,
        string rulesVersion = "rules-12", string catalogVersion = "zones-7") =>
        new(Scope, schemaVersion, "rev-1", rulesVersion, profile ?? Profile, ValidFrom, ValidUntil, complete,
            ["task.title", "task.workZone"], new Dictionary<string, string> { ["workZones"] = catalogVersion });

    private static LocalChange Change(string field = "task.title", string? original = null, string proposed = "\"New\"") =>
        new(Guid.NewGuid(), "Task", "T1", "v1", [new FieldChange(field, original, proposed)]);

    private static string Request(Guid batchId, Guid opId) =>
        $"{{\"batchId\":\"{batchId:D}\",\"planId\":\"{Scope.PlanId}\",\"baseRevision\":\"rev-1\",\"rulesVersion\":\"rules-12\",\"operations\":[{{\"opId\":\"{opId:D}\"}}]}}";

    private static void AssertCode(string code, Action action) => Assert.Equal(code, Assert.Throws<JournalException>(action).Code);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
