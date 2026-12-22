using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class TitleReconciliationTests : IDisposable
{
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
    private static readonly PlanScope Scope = new("https://planning.example.test", "editor@example.test", "P1", "plan-1");
    private readonly string _folder = Directory.CreateTempSubdirectory("dinext-reconciliation-").FullName;
    private readonly Guid _session = Guid.NewGuid();

    [Fact]
    public void IndependentChangesUseFreshVersionsAndDoNotReplaceOtherTasks()
    {
        var journal = Journal();
        var local = Save(journal, "T1", "v1", "Before", "Local");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"), Task("T2", "Second", "v1"));
        var current = Snapshot("rev-2", Task("T2", "New server name", "v2"), Task("T1", "Before", "v3"));
        var preview = TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits());

        Assert.Equal("rev-2", preview.CurrentRevision);
        Assert.Collection(preview.Decisions,
            edit =>
            {
                Assert.Equal(TitleDisposition.ProposeLocal, edit.Disposition);
                Assert.Equal("T1", edit.TaskId);
                Assert.Equal("Local", edit.LocalTitle);
                Assert.Equal("v3", edit.ServerTaskVersion);
                Assert.Equal(new[] { local.OpId }, edit.OperationIds);
            },
            edit =>
            {
                Assert.Equal(TitleDisposition.AdoptServer, edit.Disposition);
                Assert.Equal("T2", edit.TaskId);
                Assert.Equal("New server name", edit.ServerTitle);
                Assert.Empty(edit.OperationIds);
            });
        Assert.Equal("Before", current.Tasks.Single(task => task.TaskId == "T1").Title);
        Assert.Equal(EditState.Saved, Assert.Single(journal.ReadEdits()).State);
    }

    [Theory]
    [InlineData("Changed", TitleDisposition.Converged)]
    [InlineData("Different", TitleDisposition.ConcurrentConflict)]
    public void ComparesTheThreeVisibleTitles(string serverTitle, TitleDisposition expected)
    {
        var journal = Journal();
        var local = Save(journal, "T1", "v1", "Before", "Changed");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"));
        var current = Snapshot("rev-2", Task("T1", serverTitle, "v2"));

        var decision = Assert.Single(TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits()).Decisions);
        Assert.Equal(expected, decision.Disposition);
        Assert.Equal("Before", decision.BaseTitle);
        Assert.Equal("Changed", decision.LocalTitle);
        Assert.Equal(serverTitle, decision.ServerTitle);
        Assert.Equal("v2", decision.ServerTaskVersion);
        Assert.Equal(local.OpId, Assert.Single(decision.OperationIds));
    }

    [Fact]
    public void DeletedOrHiddenTaskDoesNotExposeOldIdentityOrTitles()
    {
        var journal = Journal();
        var local = Save(journal, "PRIVATE-TASK", "private-v1", "Former private title", "Local private title");
        var baseline = Snapshot("rev-1", Task("PRIVATE-TASK", "Former private title", "private-v1"),
            Task("OTHER-HIDDEN-TASK", "A title from a different hidden task", "v1"));

        var comparison = TitleReconciler.Preview(Scope, baseline, Snapshot("rev-2"), journal.ReadEdits());
        var decision = Assert.Single(comparison.Decisions);
        Assert.Equal(TitleDisposition.Unavailable, decision.Disposition);
        Assert.Null(decision.TaskId);
        Assert.Null(decision.BaseTitle);
        Assert.Null(decision.LocalTitle);
        Assert.Null(decision.ServerTitle);
        Assert.Null(decision.ServerTaskVersion);
        Assert.Equal(local.OpId, Assert.Single(decision.OperationIds));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(comparison), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(EditState.Saved, Assert.Single(journal.ReadEdits()).State);
    }

    [Fact]
    public void PreviewIsRepeatableAndKeepsPendingPackageUnchanged()
    {
        var journal = Journal();
        var local = Save(journal, "T1", "v1", "Before", "Local");
        var batchId = Guid.NewGuid();
        var request = $$"""{"planId":"plan-1","batchId":"{{batchId:D}}","baseRevision":"rev-1","rulesVersion":"rules-1","operations":[{"opId":"{{local.OpId:D}}"}]}""";
        journal.FreezeBatch(batchId, [local.OpId], request, Time);
        var newer = Save(journal, "T1", "v1", "Local", "Another local edit", before: "after-1", after: "after-2");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"));
        var current = Snapshot("rev-2", Task("T1", "Local", "v2"));

        var first = TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits());
        var repeated = TitleReconciler.Preview(Scope, baseline, current, Journal(reopen: true).ReadEdits());
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(repeated));
        var decision = Assert.Single(first.Decisions);
        Assert.Equal(TitleDisposition.AwaitingReceipt, decision.Disposition);
        Assert.Equal("Another local edit", decision.LocalTitle);
        Assert.Equal(new[] { local.OpId, newer.OpId }, decision.OperationIds);
        Assert.Equal(request, journal.ReadOpenBatch()?.RequestJson);
        Assert.Equal(BatchState.Pending, journal.ReadOpenBatch()?.State);
        Assert.Equal(new[] { EditState.Queued, EditState.Saved }, journal.ReadEdits().Select(edit => edit.State));
    }

    [Fact]
    public void KnownBatchConflictShowsThreeValuesAndPreservesRejectedIntent()
    {
        var journal = Journal();
        var local = Save(journal, "T1", "v1", "Before", "Local");
        var batchId = Guid.NewGuid();
        var request = $$"""{"planId":"plan-1","batchId":"{{batchId:D}}","baseRevision":"rev-1","rulesVersion":"rules-1","operations":[{"opId":"{{local.OpId:D}}"}]}""";
        journal.FreezeBatch(batchId, [local.OpId], request, Time);
        journal.RecordConflict(batchId, "stale_revision");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"));
        var current = Snapshot("rev-2", Task("T1", "Server", "v2"));

        var reopened = Journal(reopen: true);
        var preview = TitleReconciler.Preview(Scope, baseline, current, reopened.ReadEdits());

        var decision = Assert.Single(preview.Decisions);
        Assert.Equal(TitleDisposition.ConcurrentConflict, decision.Disposition);
        Assert.Equal("Before", decision.BaseTitle);
        Assert.Equal("Local", decision.LocalTitle);
        Assert.Equal("Server", decision.ServerTitle);
        Assert.Equal(local.OpId, Assert.Single(decision.OperationIds));
        Assert.Equal(BatchState.Conflict, reopened.ReadBatch(batchId)?.State);
        Assert.Equal(request, reopened.ReadBatch(batchId)?.RequestJson);
        Assert.Equal(EditState.Queued, Assert.Single(reopened.ReadEdits()).State);
    }

    [Fact]
    public void UsesFinalLocalValueWithoutDroppingEarlierPendingOperations()
    {
        var journal = Journal();
        var first = Save(journal, "T1", "v1", "Before", "First local");
        var second = Save(journal, "T1", "v1", "First local", "Final local", before: "after-1", after: "after-2");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"));
        var current = Snapshot("rev-2", Task("T1", "Before", "v2"));

        var decision = Assert.Single(TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits()).Decisions);
        Assert.Equal(TitleDisposition.ProposeLocal, decision.Disposition);
        Assert.Equal("Final local", decision.LocalTitle);
        Assert.Equal(new[] { first.OpId, second.OpId }, decision.OperationIds);
    }

    [Fact]
    public void NoAutomaticRenameWhenBaseOrOperationIsIncompatible()
    {
        var journal = Journal();
        Save(journal, "T1", "older-v1", "Before", "Local");
        Save(journal, "T2", "v1", "Second", "Local", before: "after-1", after: "after-2", multiField: true);
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"), Task("T2", "Second", "v1"));
        var current = Snapshot("rev-2", Task("T1", "Before", "v2"), Task("T2", "Second", "v2"));

        var result = TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits());
        Assert.Equal(new[] { TitleDisposition.ReconciliationRequired, TitleDisposition.ReconciliationRequired },
            result.Decisions.Select(edit => edit.Disposition));
    }

    [Fact]
    public void RejectsSnapshotsOrIntentsFromAnotherProjectScope()
    {
        var journal = Journal();
        Save(journal, "T1", "v1", "Before", "Local");
        var baseline = Snapshot("rev-1", Task("T1", "Before", "v1"));
        var current = Snapshot("rev-2", Task("T1", "Before", "v2"));
        var anotherSite = new PlanScope("https://other.example.test", Scope.User, Scope.ProjectId, Scope.PlanId);
        Assert.Equal("reconciliation_scope_mismatch", Assert.Throws<JournalException>(() =>
            TitleReconciler.Preview(anotherSite, baseline, current, journal.ReadEdits())).Code);
        current.ProjectId = "P2";
        Assert.Equal("reconciliation_scope_mismatch", Assert.Throws<JournalException>(() =>
            TitleReconciler.Preview(Scope, baseline, current, journal.ReadEdits())).Code);
    }

    private ScopedJournal Journal(bool reopen = false)
    {
        var journal = new ScopedJournal(Path.Combine(_folder, "journal.sqlite"), Scope);
        if (reopen)
            return journal;
        journal.Initialize(new PlanCheckpoint(Guid.NewGuid(), "before-1"));
        journal.StoreSnapshot(new OfflineSnapshot(Scope, 1, "rev-1", "rules-1",
            new ProfileStamp("operations", 1, 1, new string('a', 64)), Time, Time.AddHours(1), true,
            ["task.title", "task.workZone"], new Dictionary<string, string>()));
        return journal;
    }

    private LocalChange Save(ScopedJournal journal, string task, string version, string original, string proposed,
        string before = "before-1", string after = "after-1", bool multiField = false)
    {
        var fields = new List<FieldChange> { new("task.title", JsonSerializer.Serialize(original), JsonSerializer.Serialize(proposed)) };
        if (multiField)
            fields.Add(new FieldChange("task.workZone", "\"zone-1\"", "\"zone-2\""));
        var change = new LocalChange(Guid.NewGuid(), "Task", task, version, fields);
        journal.Prepare(_session, change, before, after, Time);
        journal.MarkApplied(_session, change.OpId, after);
        journal.CompleteSave(_session, journal.BeginSave(_session, after));
        return change;
    }

    private static ProjectSnapshot Snapshot(string revision, params TaskValue[] tasks) =>
        new() { SchemaVersion = 1, ProjectId = Scope.ProjectId, Revision = revision, Tasks = tasks };

    private static TaskValue Task(string id, string title, string version) => new() { TaskId = id, Title = title, Version = version };

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
