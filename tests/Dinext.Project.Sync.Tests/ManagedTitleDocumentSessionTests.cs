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
        EditableTaskIds = ["T1"], ServerTime = Now, ValidFrom = Now, ValidUntil = Now.AddHours(1),
        Snapshot = new ProjectSnapshot
        {
            ProjectId = "P1", SchemaVersion = 1, Revision = "revision-1",
            Tasks = [new() { TaskId = "T1", Title = "Original", Version = "task-version" }],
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

    private TestDocument NewDocument() => TestDocument.Create(Path.Combine(_directory, "document.json"));

    private (ManagedTitleDocumentSession Session, ManagedTitleWorkflow Workflow) Open(TestDocument document, PlanCheckpoint? checkpoint = null)
    {
        var journal = Journal;
        var clock = new VerifiedServerClock();
        clock.SetServerTime(Now);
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
