using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ManagedTitleDocumentSessionTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private readonly string _directory = Directory.CreateTempSubdirectory("dinext-managed-document-").FullName;
    private readonly ManagedPlanSnapshot _snapshot = new()
    {
        PlanId = Guid.NewGuid(), SiteId = "test.dinext", UserId = "manager", CanWriteProject = true,
        EditableTaskIds = ["T1", "T2"], ServerTime = Now, ValidFrom = Now, ValidUntil = Now.AddHours(1),
        Snapshot = new ProjectSnapshot
        {
            ProjectId = "P1", SchemaVersion = 1, Revision = "revision-1",
            Tasks =
            [
                new() { TaskId = "T1", Title = "Original", Version = "task-version" },
                new() { TaskId = "T2", Title = "Another task", Version = "other-task-version" },
            ],
        },
        EffectiveProfile = new EffectiveProfile
        {
            ProjectId = "P1", ProfileId = "operations", ProfileVersion = 1, TemplateVersion = 1,
            ProfileHash = new string('a', 64), RulesVersion = new string('b', 64),
            Profile = new ProfileDefinition
            {
                SchemaVersion = 1, Template = new() { Id = "managed-plan", Version = 1 },
                Mappings =
                [
                    new()
                    {
                        Key = "task.caption", Source = new() { Doctype = "Task", Field = "subject" },
                        Target = new() { Entity = "Task", Field = "pjTaskText7" }, Direction = "both",
                    },
                ],
            },
        },
    };

    private ScopedJournal Journal => new(Path.Combine(_directory, "journal.sqlite"), ManagedTitleWorkflow.ScopeFor(_snapshot));

    [Fact]
    public void CapturedTitlesAreUnaffectedByLaterNativeChanges()
    {
        var document = NewDocument();
        var captured = document.Capture();
        document.Rename("T1", "Revised");

        Assert.Equal("Original", captured.Titles["T1"]);
        Assert.Equal("Revised", document.Capture().Titles["T1"]);
    }

    [Theory]
    [InlineData(false, "Revised", "offline_edit_forbidden")]
    [InlineData(true, "", "invalid_title")]
    public void RejectedTitleNeverReachesNativeMutation(bool projectWriteGrant, string title, string code)
    {
        _snapshot.CanWriteProject = projectWriteGrant;
        if (!projectWriteGrant)
            _snapshot.EditableTaskIds = [];
        var document = NewDocument();
        var (session, _) = Open(document);

        AssertCode(code, () => session.Rename("T1", title));

        Assert.Equal("Original", document.Title);
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    public void TwoRenamesArePreparedBeforeNativeWritesAndBecomeSavedTogether()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        document.BeforeRename = () => Assert.Equal(EditState.Prepared, Journal.ReadEdits().Last().State);
        session.Rename("T1", "First");
        session.Rename("T1", "Final");
        var operations = Journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();
        document.BeforeSave = () => AssertCode("edit_not_saved", () => workflow.FreezeSaved(Guid.NewGuid(), operations));

        var saved = session.Save();

        Assert.Equal(saved.Id, document.PersistedCheckpoint.Id);
        Assert.Equal("Final", document.Reopen().Title);
        Assert.Collection(Journal.ReadEdits(),
            first => Assert.Equal(EditState.Saved, first.State),
            second => Assert.Equal(EditState.Saved, second.State));
        var batch = workflow.FreezeSaved(Guid.NewGuid(), operations);
        using var request = JsonDocument.Parse(batch.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("Final", operation.GetProperty("title").GetString());
    }

    [Fact]
    public void UnexpectedNativeMutationStopsTheSessionBeforeAnySave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        document.BeforeRename = () => document.Structure = "unplanned schedule change";

        AssertCode("checkpoint_mismatch", () => session.Rename("T1", "Proposed"));

        Assert.Equal(EditState.Prepared, Assert.Single(Journal.ReadEdits()).State);
        AssertCode("recovery_required", () => session.Save());
        Assert.Equal("Original", document.Reopen().Title);
    }

    [Fact]
    public void UnsanctionedChangeAfterRenameVetoesTheNativeSave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Proposed");
        document.Structure = "unplanned schedule change";

        AssertCode("checkpoint_mismatch", () => session.Save());

        Assert.Equal("Original", document.Reopen().Title);
        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void FailedSaveDiscardsOnlyTheUnsavedEditWhenTheOldFileIsReopened()
    {
        var document = NewDocument();
        var (session, workflow) = Open(document);
        session.Rename("T1", "Saved");
        session.Save();
        var saved = Assert.Single(Journal.ReadEdits()).Change.OpId;
        var batch = workflow.FreezeSaved(Guid.NewGuid(), [saved]);
        session.Rename("T1", "Unsaved");
        document.BeforeSave = () => throw new IOException("simulated disk failure");

        Assert.Throws<IOException>(() => session.Save());

        var reopened = Open(document.Reopen()).Session;
        Assert.Equal(RecoveryResult.UnsavedDiscarded, reopened.Recovery);
        Assert.Equal(batch.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        Assert.Collection(Journal.ReadEdits(),
            first => Assert.Equal(EditState.Queued, first.State),
            second => Assert.Equal(EditState.Discarded, second.State));
    }

    [Fact]
    public void UnchangedDiskCheckpointCannotProveANativeSave()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Proposed");
        document.CancelSave = true;

        AssertCode("checkpoint_mismatch", () => session.Save());

        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);
        Assert.Equal(RecoveryResult.UnsavedDiscarded, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void ReopeningAfterASaveInterruptionRecoversThePersistedEdit()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Saved before interruption");
        document.AfterSave = () => throw new IOException("simulated interruption after writing the file");
        Assert.Throws<IOException>(() => session.Save());
        Assert.Equal(EditState.Applied, Assert.Single(Journal.ReadEdits()).State);

        var reopenedDocument = document.Reopen();
        var reopened = Open(reopenedDocument).Session;

        Assert.Equal(RecoveryResult.SaveCompleted, reopened.Recovery);
        Assert.Equal(reopenedDocument.PersistedCheckpoint.Id, reopened.Checkpoint.Id);
        Assert.Equal("Saved before interruption", reopenedDocument.Title);
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void StaleOrUnknownCheckpointDoesNotReinitializeTheJournal()
    {
        var document = NewDocument();
        var (session, _) = Open(document);
        session.Rename("T1", "Saved");
        session.Save();

        AssertCode("reconciliation_required", () => Open(document, new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint)));

        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
        Assert.Equal(RecoveryResult.Unchanged, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void LiveChangesCannotEstablishAFirstCheckpoint()
    {
        var document = NewDocument();
        document.Structure = "unpersisted schedule";

        AssertCode("checkpoint_mismatch", () => Open(document));
        Assert.False(Journal.IsInitialized);
        var cleanDocument = NewDocument();
        Assert.Equal(cleanDocument.PersistedCheckpoint.Id, Open(cleanDocument).Session.Checkpoint.Id);
        Assert.True(Journal.IsInitialized);
    }

    [Theory]
    [InlineData(TitleConflictResolution.KeepLocal, null, "From Project")]
    [InlineData(TitleConflictResolution.UseCorrected, "Corrected title", "Corrected title")]
    [InlineData(TitleConflictResolution.UseServer, null, "From Dinext")]
    public void ResolvesTheFrozenValuesOnlyAfterTheNativeCheckpoint(
        TitleConflictResolution resolution, string? correctedTitle, string expectedTitle)
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document, saveUnrelated: true);
        var other = Journal.ReadEdits().Single(edit => edit.Change.EntityId == "T2").Change.OpId;
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        var task = Assert.Single(preview.Entries);
        Assert.Equal(("T1", "Original", "From Project", "From Dinext"),
            (task.TaskId, task.BaseTitle, task.LocalTitle, task.ServerTitle));
        Assert.Equal("revision-2", preview.ServerRevision);
        var priorCheckpoint = document.PersistedCheckpoint.Id;
        document.BeforeSave = () =>
        {
            Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
            Assert.Equal(EditState.Queued, Journal.ReadEdits().First().State);
        };

        var replacement = session.ResolveConflict(fresh, preview, [new("T1", resolution, correctedTitle)]);

        Assert.NotEqual(priorCheckpoint, document.PersistedCheckpoint.Id);
        Assert.Equal(document.PersistedCheckpoint.Id, session.Checkpoint.Id);
        Assert.Equal(expectedTitle, document.Reopen().Title);
        Assert.Equal("Unrelated edit", document.Reopen().Capture().Titles["T2"]);
        var edits = Journal.ReadEdits();
        Assert.All(edits.Take(2), edit =>
        {
            Assert.Equal(EditState.Retired, edit.State);
            Assert.Equal(rejected.BatchId, edit.BatchId);
        });
        Assert.Equal(rejected.RequestJson, Journal.ReadBatch(rejected.BatchId)?.RequestJson);
        Assert.Equal(BatchState.Conflict, Journal.ReadBatch(rejected.BatchId)?.State);
        Assert.Equal(other, edits[2].Change.OpId);
        Assert.Equal(EditState.Saved, edits[2].State);
        if (resolution == TitleConflictResolution.UseServer)
        {
            Assert.Null(replacement);
            Assert.Null(Journal.ReadOpenBatch());
            Assert.Equal(3, edits.Count);
            return;
        }
        var outgoing = Assert.IsType<FrozenBatch>(replacement);
        var opId = Assert.Single(outgoing.OperationIds);
        Assert.DoesNotContain(opId, rejected.OperationIds);
        Assert.NotEqual(rejected.BatchId, outgoing.BatchId);
        Assert.Equal(outgoing.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        using var request = JsonDocument.Parse(outgoing.RequestJson);
        Assert.Equal("revision-2", request.RootElement.GetProperty("baseRevision").GetString());
        var operation = request.RootElement.GetProperty("operations")[0];
        Assert.Equal(opId, operation.GetProperty("opId").GetGuid());
        Assert.Equal("task-version-2", operation.GetProperty("expectedVersion").GetString());
        Assert.Equal(expectedTitle, operation.GetProperty("title").GetString());
        Assert.Equal("\"From Dinext\"", Assert.Single(edits[3].Change.Fields).OriginalJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversAnInterruptedResolutionFromTheCheckpointOnDisk(bool saveReachedDisk)
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        void Interrupt() => throw new IOException("simulated interruption");
        if (saveReachedDisk)
            document.AfterSave = Interrupt;
        else
            document.BeforeSave = Interrupt;

        Assert.Throws<IOException>(() =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseCorrected, "Corrected title")]));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));

        var persisted = document.Reopen();
        var reopened = Open(persisted).Session;

        Assert.Equal(saveReachedDisk ? RecoveryResult.SaveCompleted : RecoveryResult.UnsavedDiscarded, reopened.Recovery);
        Assert.Equal(saveReachedDisk ? "Corrected title" : "From Project", persisted.Title);
        var open = Assert.IsType<FrozenBatch>(Journal.ReadOpenBatch());
        if (saveReachedDisk)
        {
            Assert.NotEqual(rejected.BatchId, open.BatchId);
            Assert.Equal(BatchState.Pending, open.State);
            Assert.Equal(EditState.Retired, Journal.ReadEdits().First().State);
        }
        else
        {
            Assert.Equal(rejected.BatchId, open.BatchId);
            Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
        }
    }

    [Fact]
    public void InvalidatedPreviewCannotMutateTheNativeFileOrRetireThePackage()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        Journal.InvalidateSnapshot();

        Assert.Throws<JournalException>(() =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer)]));

        Assert.Equal("From Project", document.Title);
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
    }

    [Fact]
    public void RevocationDuringTheNativeSaveLeavesTheRejectedPackageOpenForReconciliation()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        document.AfterSave = () => Journal.InvalidateSnapshot();

        AssertCode("snapshot_invalidated", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.UseServer)]));

        AssertCode("reconciliation_required", () => Open(document.Reopen()));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
    }

    [Fact]
    public void KeepingAnUnchangedLocalTitleRequiresANewPersistedCheckpoint()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);
        document.CancelSave = true;

        AssertCode("checkpoint_mismatch", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.KeepLocal)]));

        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
        Assert.Equal(RecoveryResult.UnsavedDiscarded, Open(document.Reopen()).Session.Recovery);
    }

    [Fact]
    public void MixedChoicesRequireEveryTaskAndQueueOnlyTheLocalChoice()
    {
        var document = NewDocument();
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.Rename("T1", "From Project");
        session.Rename("T2", "Other local");
        session.Save();
        var rejected = workflow.FreezeSaved(Guid.NewGuid(), journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray());
        journal.RecordConflict(rejected.BatchId, "stale_revision");
        _snapshot.Snapshot.Tasks[1].Title = "Other server";
        var fresh = Refresh(journal);
        var preview = session.PreviewConflict(fresh, rejected.BatchId);

        AssertCode("invalid_conflict_choice", () =>
            session.ResolveConflict(fresh, preview, [new("T1", TitleConflictResolution.KeepLocal)]));
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.Equal("Other local", document.Reopen().Capture().Titles["T2"]);

        var replacement = Assert.IsType<FrozenBatch>(session.ResolveConflict(fresh, preview,
            [new("T1", TitleConflictResolution.KeepLocal), new("T2", TitleConflictResolution.UseServer)]));

        var saved = document.Reopen().Capture().Titles;
        Assert.Equal("Other server", saved["T2"]);
        Assert.Equal("From Project", saved["T1"]);
        using var request = JsonDocument.Parse(replacement.RequestJson);
        var operation = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal("T1", operation.GetProperty("taskId").GetString());
        Assert.Equal("From Project", operation.GetProperty("title").GetString());
    }

    [Fact]
    public void RevokedTaskDoesNotAppearInConflictChoices()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        _snapshot.EditableTaskIds = ["T2"];
        var fresh = Refresh(journal);

        AssertCode("offline_edit_forbidden", () => session.PreviewConflict(fresh, rejected.BatchId));

        Assert.Equal("From Project", document.Title);
        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
    }

    [Theory]
    [InlineData(BatchState.Pending)]
    [InlineData(BatchState.ReceiptStored)]
    [InlineData(BatchState.Conflict)]
    public void BatchCannotBeResolvedWithoutADefinitiveStaleRejection(BatchState state)
    {
        var document = NewDocument();
        var (journal, session, pending) = RejectTitle(document, reject: false);
        if (state == BatchState.ReceiptStored)
            journal.RecordReceipt(pending.BatchId, JsonSerializer.Serialize(new { batchId = pending.BatchId }));
        else if (state == BatchState.Conflict)
            journal.RecordConflict(pending.BatchId, "receipt_payload_mismatch");
        var fresh = Refresh(journal);

        AssertCode("batch_resolution_forbidden", () => session.PreviewConflict(fresh, pending.BatchId));

        Assert.Equal(state, Journal.ReadOpenBatch()?.State);
    }

    [Fact]
    public void ASeparateSavedEditOnTheRejectedTaskHoldsTheWholeBatch()
    {
        var document = NewDocument();
        var (journal, session, rejected) = RejectTitle(document);
        session.Rename("T1", "Later local title");
        session.Save();
        var fresh = Refresh(journal);

        AssertCode("reconciliation_required", () => session.PreviewConflict(fresh, rejected.BatchId));

        Assert.Equal(rejected.BatchId, Journal.ReadOpenBatch()?.BatchId);
        Assert.Equal("Later local title", document.Reopen().Title);
        Assert.Equal(EditState.Saved, Journal.ReadEdits().Last().State);
    }

    private (ScopedJournal Journal, ManagedTitleDocumentSession Session, FrozenBatch Batch) RejectTitle(
        TestDocument document, bool saveUnrelated = false, bool reject = true)
    {
        var journal = Journal;
        var (session, workflow) = Open(document, journal: journal);
        session.Rename("T1", "Intermediate");
        session.Rename("T1", "From Project");
        session.Save();
        var operations = journal.ReadEdits().Select(edit => edit.Change.OpId).ToArray();
        var batch = workflow.FreezeSaved(Guid.NewGuid(), operations);
        if (saveUnrelated)
        {
            session.Rename("T2", "Unrelated edit");
            session.Save();
        }
        if (reject)
            journal.RecordConflict(batch.BatchId, "stale_revision");
        return (journal, session, batch);
    }

    private ManagedTitleWorkflow Refresh(ScopedJournal journal)
    {
        _snapshot.ServerTime = Now.AddMinutes(1);
        _snapshot.ValidFrom = _snapshot.ServerTime;
        _snapshot.Snapshot.Revision = "revision-2";
        _snapshot.Snapshot.Tasks[0].Title = "From Dinext";
        _snapshot.Snapshot.Tasks[0].Version = "task-version-2";
        return Accept(journal);
    }

    private ManagedTitleWorkflow Accept(ScopedJournal journal)
    {
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, _snapshot, clock);
        workflow.AcceptSnapshot();
        return workflow;
    }

    private TestDocument NewDocument() => TestDocument.Create(Path.Combine(_directory, "document.json"));

    private (ManagedTitleDocumentSession Session, ManagedTitleWorkflow Workflow) Open(TestDocument document,
        PlanCheckpoint? checkpoint = null, ScopedJournal? journal = null)
    {
        journal ??= Journal;
        var clock = new VerifiedServerClock();
        clock.SetServerTime(_snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, _snapshot, clock);
        var session = new ManagedTitleDocumentSession(journal, workflow, document, checkpoint ?? document.PersistedCheckpoint);
        workflow.AcceptSnapshot();
        return (session, workflow);
    }

    private static void AssertCode(string code, Action action) =>
        Assert.Equal(code, Assert.Throws<JournalException>(action).Code);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TestDocument : IManagedTitleDocument
    {
        private readonly string _path;
        private readonly Dictionary<string, string> _titles;

        public string Structure { get; set; }
        public string Title => _titles["T1"];
        public Action? BeforeRename { get; set; }
        public Action? BeforeSave { get; set; }
        public Action? AfterSave { get; set; }
        public bool CancelSave { get; set; }
        public PlanCheckpoint PersistedCheckpoint => ReadFile().Checkpoint;

        private TestDocument(string path, string structure, Dictionary<string, string> titles)
        {
            _path = path;
            Structure = structure;
            _titles = titles;
        }

        public static TestDocument Create(string path)
        {
            var document = new TestDocument(path, "baseline schedule", new() { ["T1"] = "Original", ["T2"] = "Another task" });
            document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
            return document;
        }

        public ManagedTitleDocumentState Capture() => new(Structure, _titles);

        public void Rename(string taskId, string title)
        {
            BeforeRename?.Invoke();
            _titles[taskId] = title;
        }

        public PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected)
        {
            BeforeSave?.Invoke();
            if (!CancelSave)
                File.WriteAllText(_path, JsonSerializer.Serialize(new DocumentFile(expected, Structure, _titles)));
            AfterSave?.Invoke();
            return PersistedCheckpoint;
        }

        public TestDocument Reopen()
        {
            var saved = ReadFile();
            var reordered = saved.Titles.Reverse().ToDictionary(entry => entry.Key, entry => entry.Value);
            return new TestDocument(_path, saved.Structure, reordered);
        }

        private DocumentFile ReadFile() => JsonSerializer.Deserialize<DocumentFile>(File.ReadAllText(_path))!;

        private sealed record DocumentFile(PlanCheckpoint Checkpoint, string Structure, Dictionary<string, string> Titles);
    }
}
