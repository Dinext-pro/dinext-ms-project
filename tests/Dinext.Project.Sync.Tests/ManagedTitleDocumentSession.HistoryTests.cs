using System.Security.Cryptography;
using System.Text.Json;
using Dinext.Project.Protocol;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed partial class ManagedTitleDocumentSessionTests
{
    [Fact]
    [Trait("CaseId", "U09")]
    public void UndoRemovesTheWholeSavedRangeFromDeliveryAndRedoUsesOnlyNewOperations()
    {
        var document = NewRangeDocument();
        var original = document.Capture().Fingerprint;
        var (session, workflow) = Open(document);
        Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
        Assert.Equal(3, session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]));
        Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
        AssertCode("unsaved_edits", () => session.UndoSavedTitles());
        var saved = session.Save();
        var originalIds = Journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();

        Assert.Equal(SavedTitleHistoryAction.Undo, session.AvailableSavedTitleHistoryAction());
        Assert.Equal(3, session.UndoSavedTitles());
        Assert.Equal(original, document.Reopen().Capture().Fingerprint);
        Assert.NotEqual(saved.Id, session.Checkpoint.Id);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Undone, edit.State));
        Assert.Null(workflow.FreezeNextSaved(Guid.NewGuid()));
        AssertCode("edit_not_saved", () => workflow.FreezeSaved(Guid.NewGuid(), originalIds));
        AssertCode("title_undo_unavailable", () => session.UndoSavedTitles());

        // The same original base remains authoritative, but the redo must use the current policy.
        _snapshot.EffectiveProfile.RulesVersion = new string('c', 64);
        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        var reopened = document.Reopen();
        (session, workflow) = Open(reopened);
        Assert.Equal(SavedTitleHistoryAction.Redo, session.AvailableSavedTitleHistoryAction());
        Assert.Equal(3, session.RedoSavedTitles());
        Assert.Equal(saved.Fingerprint, reopened.Reopen().Capture().Fingerprint);
        Assert.Equal(SavedTitleHistoryAction.Undo, session.AvailableSavedTitleHistoryAction());
        var edits = Journal.ReadEdits();
        Assert.Equal(originalIds, edits.Take(3).Select(edit => edit.Change.OpId));
        Assert.All(edits.Take(3), edit => Assert.Equal(EditState.Retired, edit.State));
        Assert.All(edits.Skip(3), edit =>
        {
            Assert.Equal(EditState.Saved, edit.State);
            Assert.Equal(_snapshot.EffectiveProfile.RulesVersion, edit.Snapshot.RulesVersion);
            Assert.DoesNotContain(edit.Change.OpId, originalIds);
        });
        var batch = Assert.IsType<FrozenBatch>(workflow.FreezeNextSaved(Guid.NewGuid()));
        Assert.Equal(edits.Skip(3).Select(edit => edit.Change.OpId), batch.OperationIds);
        Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
    }

    [Theory]
    [Trait("CaseId", "U09")]
    [InlineData(false, "value_not_allowed")]
    [InlineData(true, "unknown_catalog_value")]
    public void RedoRejectingTheMiddleRowLeavesTheMppAndQueueUntouched(bool useCatalog, string expectedCode)
    {
        var document = NewRangeDocument();
        _snapshot.EffectiveProfile.Profile.Rules =
        [
            new() { Id = "allowed-title", Field = "task.caption", Operator = "oneOf", Version = 1,
                Severity = "block", Parameters = JsonSerializer.SerializeToElement(new
                {
                    values = new[] { "Original", "Another task", "Third task", "A", "B", "C" },
                }) },
        ];
        if (useCatalog)
        {
            _snapshot.EffectiveProfile.Profile.Mappings[0].Transform =
                JsonSerializer.SerializeToElement(new { id = "lookupByCode", version = 1, catalog = "catalog.titles" });
            _snapshot.EffectiveProfile.Catalogs = new Dictionary<string, CatalogSnapshot>
            {
                ["catalog.titles"] = TitleCatalog("Original", "Another task", "Third task", "A", "B", "C"),
            };
        }
        var (session, _) = Open(document);
        session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]);
        session.Save();
        var operationIds = Journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();

        if (useCatalog)
        {
            _snapshot.EffectiveProfile.Catalogs = new Dictionary<string, CatalogSnapshot>
            {
                ["catalog.titles"] = TitleCatalog("Original", "Another task", "Third task", "A", "C"),
            };
        }
        else
        {
            _snapshot.EffectiveProfile.Profile.Rules[0].Parameters =
                JsonSerializer.SerializeToElement(new { values = new[] { "Original", "Another task", "Third task", "A", "C" } });
            _snapshot.EffectiveProfile.RulesVersion = new string('c', 64);
        }
        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        (session, var workflow) = Open(document);
        Assert.Equal(3, session.UndoSavedTitles());
        var baseline = session.Checkpoint;
        document.BeforeRename = () => throw new InvalidOperationException("Rejected redo reached the native model.");

        var error = Assert.Throws<JournalException>(() => session.RedoSavedTitles());

        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(2, error.Row);
        Assert.Equal(baseline.Id, document.PersistedCheckpoint.Id);
        Assert.Equal(baseline.Fingerprint, document.Capture().Fingerprint);
        Assert.Equal(operationIds, Journal.ReadEdits().Select(edit => edit.Change.OpId));
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Undone, edit.State));
        Assert.Null(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    [Theory]
    [Trait("CaseId", "U09")]
    [InlineData(false)]
    [InlineData(true)]
    public void FreezeAndUndoCannotBothWin(bool freezeFirst)
    {
        var document = NewRangeDocument();
        var (session, workflow) = Open(document);
        session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]);
        var saved = session.Save();

        if (freezeFirst)
        {
            var one = Journal.ReadEdits().First().Change.OpId;
            var frozen = workflow.FreezeSaved(Guid.NewGuid(), [one]);
            document.BeforeRename = () => throw new InvalidOperationException("A partially frozen command reached the native model.");

            Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
            AssertCode("title_undo_unavailable", () => session.UndoSavedTitles());
            Assert.Equal(saved.Id, document.PersistedCheckpoint.Id);
            Assert.Equal(frozen.BatchId, Journal.ReadOpenBatch()?.BatchId);
            Assert.Equal([EditState.Queued, EditState.Saved, EditState.Saved], Journal.ReadEdits().Select(edit => edit.State));
            return;
        }

        // This callback runs after staging is committed, while the next native checkpoint is being saved.
        document.BeforeSave = () => AssertCode("save_pending", () => workflow.FreezeNextSaved(Guid.NewGuid()));
        Assert.Equal(3, session.UndoSavedTitles());
        Assert.Null(Journal.ReadOpenBatch());
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Undone, edit.State));
    }

    [Fact]
    [Trait("CaseId", "U09")]
    public void ResolvingTheFirstRowOfAFrozenRangeDoesNotMakeTheRemainingRowsASeparateCommand()
    {
        var document = NewRangeDocument();
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]);
        var saved = session.Save();
        var first = journal.ReadEdits().First();
        var batch = workflow.FreezeSaved(Guid.NewGuid(), [first.Change.OpId]);
        journal.RecordConflict(batch.BatchId, "stale_task");

        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        _snapshot.Snapshot.Revision = "revision-after-conflict";
        _snapshot.Snapshot.Tasks[0].Version = "current-task-version";
        _snapshot.Snapshot.Tasks[0].Title = "A";
        var current = Accept(journal);
        var conflict = session.PreviewConflict(current, batch.BatchId);
        Assert.Null(session.ResolveConflict(current, conflict, [new("T1", TitleConflictResolution.UseServer)]));
        Assert.Equal(saved.Fingerprint, session.Checkpoint.Fingerprint);
        Assert.Equal([EditState.Retired, EditState.Saved, EditState.Saved], journal.ReadEdits().Select(edit => edit.State));
        document.BeforeRename = () => throw new InvalidOperationException("Part of a retired command reached the native model.");

        Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
        AssertCode("title_undo_unavailable", () => session.UndoSavedTitles());
        Assert.Equal(saved.Fingerprint, document.Reopen().Capture().Fingerprint);
    }

    [Theory]
    [Trait("CaseId", "U09")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedHistoryRestartsFromThePersistedCheckpointWithoutDuplicatingOperations(bool redo, bool reachedDisk)
    {
        var document = NewRangeDocument();
        var original = document.Capture().Fingerprint;
        var (session, _) = Open(document);
        session.RenameMany([new("T1", "A"), new("T2", "B"), new("T3", "C")]);
        var renamed = session.Save();
        if (redo)
            session.UndoSavedTitles();
        void Interrupt() => throw new IOException("simulated interruption during a native history save");
        if (reachedDisk)
            document.AfterSave = Interrupt;
        else
            document.BeforeSave = Interrupt;

        Assert.Throws<IOException>(() => { if (redo) session.RedoSavedTitles(); else session.UndoSavedTitles(); });
        Assert.Equal(SavedTitleHistoryAction.None, session.AvailableSavedTitleHistoryAction());
        AssertCode("recovery_required", () => session.Save());
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(redo ? EditState.Undone : EditState.Saved, edit.State));

        var reopened = document.Reopen();
        (session, _) = Open(reopened);
        Assert.Equal(reachedDisk ? RecoveryResult.SaveCompleted : RecoveryResult.UnsavedDiscarded, session.Recovery);
        Assert.Equal(reachedDisk == redo ? renamed.Fingerprint : original, reopened.Capture().Fingerprint);
        if (!reachedDisk)
            Assert.Equal(3, redo ? session.RedoSavedTitles() : session.UndoSavedTitles());

        (session, var workflow) = Open(reopened.Reopen());
        Assert.Equal(RecoveryResult.Unchanged, session.Recovery);
        Assert.Equal(redo ? SavedTitleHistoryAction.Undo : SavedTitleHistoryAction.Redo, session.AvailableSavedTitleHistoryAction());
        Assert.Equal(redo ? 6 : 3, Journal.ReadEdits().Count);
        if (redo)
            Assert.Equal(3, Assert.IsType<FrozenBatch>(workflow.FreezeNextSaved(Guid.NewGuid())).OperationIds.Count);
        else
            Assert.Null(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    [Fact]
    [Trait("CaseId", "U09")]
    public void RevokingTheSnapshotDuringTheUndoSaveLeavesOriginalOperationsForReconciliation()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Revised");
        session.Save();
        document.AfterSave = () => Journal.InvalidateSnapshot();

        AssertCode("snapshot_invalidated", () => session.UndoSavedTitles());
        Assert.Equal("Original", document.Reopen().Title);
        AssertCode("reconciliation_required", () => Open(document.Reopen()));
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
        Assert.Null(Journal.ReadOpenBatch());
    }

    [Fact]
    [Trait("CaseId", "U09")]
    public void UndoAndANewSavedTitlePreserveAnAcknowledgedBatchAndAnotherScope()
    {
        var document = NewRangeDocument();
        var (session, workflow) = Open(document);
        session.Rename("T1", "Published");
        session.Save();
        var sent = Assert.IsType<FrozenBatch>(workflow.FreezeNextSaved(Guid.NewGuid()));
        var receipt = JsonSerializer.Serialize(new { batchId = sent.BatchId });
        Journal.RecordReceipt(sent.BatchId, receipt);
        Journal.ConfirmReceiptApplied(sent.BatchId);
        AssertCode("title_undo_unavailable", () => session.UndoSavedTitles());

        var originalUser = _snapshot.UserId;
        _snapshot.UserId = "other-user";
        var other = Journal;
        var otherDocument = TestDocument.Create(Path.Combine(_directory, "other.json"));
        var (otherSession, _) = Open(otherDocument, journal: other);
        otherSession.Rename("T1", "Other user's pending title");
        otherSession.Save();
        var otherId = Assert.Single(other.ReadEdits()).Change.OpId;
        _snapshot.UserId = originalUser;

        session.RenameMany([new("T2", "B"), new("T3", "C")]);
        session.Save();
        Assert.Equal(2, session.UndoSavedTitles());
        Assert.Equal("Published", document.Reopen().Title);
        session.Rename("T3", "New branch");
        session.Save();

        AssertCode("title_redo_unavailable", () => session.RedoSavedTitles());
        var edits = Journal.ReadEdits();
        Assert.Equal([EditState.Acknowledged, EditState.Retired, EditState.Retired, EditState.Saved],
            edits.Select(edit => edit.State));
        Assert.Equal(sent.OperationIds[0], edits[0].Change.OpId);
        Assert.Equal(BatchState.Acknowledged, Journal.ReadBatch(sent.BatchId)?.State);
        Assert.Equal(receipt, Journal.ReadBatch(sent.BatchId)?.ReceiptJson);
        var otherEdit = Assert.Single(other.ReadEdits());
        Assert.Equal(otherId, otherEdit.Change.OpId);
        Assert.Equal(EditState.Saved, otherEdit.State);
    }

    [Fact]
    [Trait("CaseId", "U09")]
    public void UndoRestoresThePriorSavedTitleAndDeliversOnlyThatEarlierChange()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        session.Rename("T1", "Earlier");
        session.Save();
        var earlier = Assert.Single(Journal.ReadEdits()).Change.OpId;
        session.RenameMany([new("T1", "Later"), new("T2", "Later also")]);
        session.Save();

        Assert.Equal(2, session.UndoSavedTitles());
        Assert.Equal("Earlier", document.Reopen().Title);
        Assert.Equal([EditState.Saved, EditState.Undone, EditState.Undone], Journal.ReadEdits().Select(edit => edit.State));
        var batch = Assert.IsType<FrozenBatch>(workflow.FreezeNextSaved(Guid.NewGuid()));
        Assert.Equal(earlier, Assert.Single(batch.OperationIds));
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("Earlier", operation.GetProperty("title").GetString());
    }

    [Fact]
    [Trait("CaseId", "U09")]
    public void UndoRejectsAnUnjournaledNativeChangeBeforeApplyingTheOldCommand()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Revised");
        var checkpoint = session.Save();
        document.Rename("T2", "Changed outside the journal");
        document.BeforeRename = () => throw new InvalidOperationException("Unexpected undo setter.");

        AssertCode("checkpoint_mismatch", () => session.UndoSavedTitles());

        Assert.Equal("Revised", document.Title);
        Assert.Equal(checkpoint.Id, document.PersistedCheckpoint.Id);
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    [Trait("CaseId", "O09")]
    public void FailedHistoryStagingNeverTouchesTheNativeModelOrCancelsTheSavedOperations()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        session.Rename("T1", "Revised");
        var checkpoint = session.Save();
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_directory, "journal.sqlite")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER test_cannot_mark_native_save BEFORE UPDATE OF pending_checkpoint ON plans
            BEGIN SELECT RAISE(ABORT, 'simulated unavailable journal write'); END
            """;
        command.ExecuteNonQuery();
        document.BeforeRename = () => throw new InvalidOperationException("The journal failed before a native setter.");

        Assert.Throws<SqliteException>(() => session.UndoSavedTitles());

        Assert.Equal("Revised", document.Reopen().Title);
        Assert.Equal(checkpoint.Id, document.PersistedCheckpoint.Id);
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
        Assert.Equal(SavedTitleHistoryAction.Undo, session.AvailableSavedTitleHistoryAction());
        Assert.NotNull(workflow.FreezeNextSaved(Guid.NewGuid()));
    }

    private static CatalogSnapshot TitleCatalog(params string[] titles) =>
        new()
        {
            Version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                titles.Select(title => new { code = title, id = title })))).ToLowerInvariant(),
            Entries = titles.Select(title => new CatalogEntry { Id = title, Code = title }).ToArray(),
        };
}
