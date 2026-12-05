using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class OfflineManagedAuthorityTests : IDisposable
{
    private static readonly DateTimeOffset ServerTime = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private static readonly Guid PlanId = Guid.Parse("3de8a9b8-a2dc-4cce-97be-7d15f189d651");
    private static readonly PlanScope Scope = new("test.dinext", "manager", "P1", PlanId.ToString("D"));
    private readonly string _directory = Directory.CreateTempSubdirectory("dinext-offline-authority-").FullName;
    private readonly PlanCheckpoint _checkpoint = new(Guid.NewGuid(), "before");
    private TimeSpan _sinceBoot = TimeSpan.FromHours(2);
    private string Database => Path.Combine(_directory, "journal.sqlite");
    private ScopedJournal Journal => new(Database, Scope);

    [Fact]
    public void ColdRestoreUsesTheOriginalServerTimeAndPermitsSavingAnAuthorizedTitle()
    {
        var snapshot = Snapshot();
        var (generation, timestamp) = AcceptOnline(snapshot);
        _sinceBoot += TimeSpan.FromMinutes(20);

        var journal = Journal;
        var clock = RestoreClock(snapshot, timestamp);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
        journal.VerifyOfflineManagedAuthority(workflow.Policy, snapshot.ServerTime, generation, clock);
        Assert.Equal(ServerTime.AddMinutes(20), clock.UtcNow);

        var session = Guid.NewGuid();
        var operation = workflow.Prepare(session, "T1", "Old", "New", "before", "after");
        workflow.MarkApplied(session, operation, "after");
        workflow.CompleteSave(session, workflow.BeginSave(session, "after"));
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void ExpiredColdRestorePreservesAlreadySavedChanges()
    {
        var snapshot = Snapshot();
        var (generation, timestamp) = AcceptOnline(snapshot);
        var journal = Journal;
        var clock = RestoreClock(snapshot, timestamp);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
        var session = Guid.NewGuid();
        var operation = workflow.Prepare(session, "T1", "Old", "New", "before", "after");
        workflow.MarkApplied(session, operation, "after");
        workflow.CompleteSave(session, workflow.BeginSave(session, "after"));

        _sinceBoot += TimeSpan.FromHours(1);
        var reopened = Journal;
        var coldClock = RestoreClock(snapshot, timestamp);
        var coldWorkflow = new ManagedTitleWorkflow(reopened, snapshot, coldClock);
        AssertCode("snapshot_expired", () => reopened.VerifyOfflineManagedAuthority(coldWorkflow.Policy,
            snapshot.ServerTime, generation, coldClock));
        Assert.Equal(operation, Assert.Single(reopened.ReadEdits()).Change.OpId);
    }

    [Fact]
    public void RevokedAuthorityCannotBeReplayedAfterRefresh()
    {
        var snapshot = Snapshot();
        var (oldGeneration, timestamp) = AcceptOnline(snapshot);
        Journal.InvalidateSnapshot();
        _sinceBoot += TimeSpan.FromMinutes(1);
        var refreshed = Snapshot();
        refreshed.ServerTime = refreshed.ServerTime.AddMinutes(1);
        var (generation, _) = AcceptOnline(refreshed);
        Assert.NotEqual(oldGeneration, generation);

        var journal = Journal;
        var clock = RestoreClock(snapshot, timestamp);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
        AssertCode("snapshot_invalidated", () => journal.VerifyOfflineManagedAuthority(workflow.Policy,
            snapshot.ServerTime, oldGeneration, clock));
    }

    [Fact]
    public void OfflineAuthorityMustMatchTheAcceptedSnapshotTime()
    {
        var snapshot = Snapshot();
        var (generation, timestamp) = AcceptOnline(snapshot);
        _sinceBoot += TimeSpan.FromMinutes(1);
        var refreshed = Snapshot();
        refreshed.ServerTime = refreshed.ServerTime.AddMinutes(1);
        Assert.Equal(generation, AcceptOnline(refreshed).Generation);

        var journal = Journal;
        var clock = RestoreClock(snapshot, timestamp);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
        AssertCode("snapshot_changed", () => journal.VerifyOfflineManagedAuthority(workflow.Policy,
            snapshot.ServerTime, generation, clock));
    }

    [Fact]
    public void OfflineAuthorityMustMatchTheAcceptedTaskGrants()
    {
        var snapshot = Snapshot();
        snapshot.EditableTaskIds = [];
        var (generation, timestamp) = AcceptOnline(snapshot);

        var expanded = Snapshot();
        var journal = Journal;
        var clock = RestoreClock(expanded, timestamp);
        var workflow = new ManagedTitleWorkflow(journal, expanded, clock);
        AssertCode("snapshot_changed", () => journal.VerifyOfflineManagedAuthority(workflow.Policy,
            expanded.ServerTime, generation, clock));
    }

    [Fact]
    public void OfflineAuthorityCannotCrossScopes()
    {
        var snapshot = Snapshot();
        var (generation, timestamp) = AcceptOnline(snapshot);
        var clock = RestoreClock(snapshot, timestamp);
        var workflow = new ManagedTitleWorkflow(Journal, snapshot, clock);
        var other = new ScopedJournal(Database, new PlanScope(Scope.Site, "another-user", Scope.ProjectId, Scope.PlanId));
        AssertCode("snapshot_scope_mismatch", () => other.VerifyOfflineManagedAuthority(workflow.Policy,
            snapshot.ServerTime, generation, clock));
    }

    [Fact]
    public void AnchorRestoreFailsWhenTheCounterPrecedesTheSavedAnchor()
    {
        var clock = new VerifiedServerClock(() => _sinceBoot);
        Assert.False(clock.TryRestoreServerTime(ServerTime, _sinceBoot + TimeSpan.FromTicks(1)));
        Assert.Null(clock.UtcNow);
    }

    [Fact]
    public void CounterRollbackInvalidatesAnAlreadyRestoredAnchor()
    {
        var clock = RestoreClock(Snapshot(), _sinceBoot);
        _sinceBoot += TimeSpan.FromMinutes(15);
        Assert.Equal(ServerTime.AddMinutes(15), clock.UtcNow);
        _sinceBoot -= TimeSpan.FromMinutes(5);
        Assert.Null(clock.UtcNow);
        _sinceBoot += TimeSpan.FromMinutes(10);
        Assert.Null(clock.UtcNow);
    }

    private (Guid Generation, TimeSpan Timestamp) AcceptOnline(ManagedPlanSnapshot snapshot)
    {
        var journal = Journal;
        journal.Initialize(_checkpoint);
        var clock = new VerifiedServerClock(() => _sinceBoot);
        clock.SetServerTime(snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
        workflow.AcceptSnapshot();
        Assert.True(clock.TryGetAnchorTimestamp(snapshot.ServerTime, out var timestamp));
        return (journal.ReadManagedAuthorityGeneration(workflow.Policy, snapshot.ServerTime, clock), timestamp);
    }

    private VerifiedServerClock RestoreClock(ManagedPlanSnapshot snapshot, TimeSpan timestamp)
    {
        var clock = new VerifiedServerClock(() => _sinceBoot);
        Assert.True(clock.TryRestoreServerTime(snapshot.ServerTime, timestamp));
        return clock;
    }

    private static ManagedPlanSnapshot Snapshot() => new()
    {
        PlanId = PlanId, SiteId = Scope.Site, UserId = Scope.User, CanWriteProject = true, EditableTaskIds = ["T1"],
        ServerTime = ServerTime, ValidFrom = ServerTime, ValidUntil = ServerTime.AddHours(1),
        Snapshot = new ProjectSnapshot
        {
            SchemaVersion = 1, ProjectId = Scope.ProjectId, Revision = "revision-1",
            Tasks = [new() { TaskId = "T1", Title = "Old", Version = "task-version" }],
        },
        EffectiveProfile = new EffectiveProfile
        {
            ProjectId = Scope.ProjectId, ProfileId = "operations", ProfileVersion = 2, TemplateVersion = 1,
            ProfileHash = new string('a', 64), RulesVersion = new string('b', 64),
            Profile = new ProfileDefinition
            {
                SchemaVersion = 1, Template = new() { Id = "managed-plan", Version = 1 },
                Mappings = [new()
                {
                    Key = "task.caption", Source = new() { Doctype = "Task", Field = "subject" },
                    Target = new() { Entity = "Task", Field = "pjTaskText7" }, Direction = "both",
                }],
            },
        },
    };

    private static void AssertCode(string expected, Action action) =>
        Assert.Equal(expected, Assert.Throws<JournalException>(action).Code);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
