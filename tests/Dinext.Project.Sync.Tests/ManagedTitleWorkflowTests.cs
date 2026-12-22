using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ManagedTitleWorkflowTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
    private static readonly Guid PlanId = Guid.Parse("e811ba11-25aa-4007-8d36-ccb869d53023");
    private static readonly PlanScope Scope = new("test.dinext", "manager", "P1", PlanId.ToString("D"));
    private static readonly PlanCheckpoint Initial = new(Guid.NewGuid(), "before");
    private readonly string _directory = Directory.CreateTempSubdirectory("dinext-managed-title-").FullName;
    private readonly Guid _session = Guid.NewGuid();
    private readonly VerifiedServerClock _clock = new();
    private ScopedJournal Journal => new(Path.Combine(_directory, "journal.sqlite"), Scope);

    public ManagedTitleWorkflowTests() => Journal.Initialize(Initial);

    [Fact]
    public void IncompleteSnapshotCannotAuthorizeEditing()
    {
        var snapshot = Authorization();
        snapshot.EditableTaskIds = null;

        AssertCode("snapshot_incomplete", () => new ManagedTitleWorkflow(Journal, snapshot, _clock));
        Assert.Null(Journal.ReadSnapshot());
    }

    [Fact]
    public void ExpiredOrUnverifiedSnapshotCannotPrepareAnEdit()
    {
        var workflow = Open();
        _clock.SetServerTime(Now.AddHours(1));
        AssertCode("snapshot_expired", () => Prepare(workflow));
        _clock.Invalidate();
        AssertCode("clock_unverified", () => Prepare(workflow));
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    public void ProjectAndTaskWriteGrantsAreIndependent()
    {
        var snapshot = Authorization();
        snapshot.EditableTaskIds = [];
        AssertCode("offline_edit_forbidden", () => Prepare(Open(snapshot)));
        snapshot.CanWriteProject = false;
        AssertCode("offline_edit_forbidden", () => Prepare(Open(snapshot)));
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    public void ARefreshCannotLeaveAnOlderCapabilityActive()
    {
        var previous = Open();
        var refreshed = Authorization();
        refreshed.EditableTaskIds = [];
        refreshed.ValidFrom = Now.AddMinutes(1);
        refreshed.ServerTime = refreshed.ValidFrom;
        _clock.SetServerTime(refreshed.ServerTime);
        new ManagedTitleWorkflow(Journal, refreshed, _clock).AcceptSnapshot();

        AssertCode("snapshot_changed", () => Prepare(previous));
        Assert.Empty(Journal.ReadEdits());
    }

    [Fact]
    public void InvalidationPersistsAcrossJournalInstancesAndRejectsAnOldSnapshotReplay()
    {
        var snapshot = Authorization();
        var old = Open(snapshot);
        Journal.InvalidateSnapshot();
        Assert.Null(Journal.ReadSnapshot());
        AssertCode("snapshot_invalidated", () => old.AcceptSnapshot());
        AssertCode("snapshot_invalidated", () => Open(snapshot));
        AssertCode("managed_workflow_required", () => Journal.StoreSnapshot(new OfflineSnapshot(Scope, 1,
            old.Policy.Revision, old.Policy.RulesVersion, old.Policy.Profile, old.Policy.ValidFrom,
            old.Policy.ValidUntil, complete: true, ["task.title"], old.Policy.CatalogVersions)));

        var refreshed = Authorization();
        refreshed.ServerTime = Now.AddSeconds(1);
        refreshed.ValidFrom = refreshed.ServerTime;
        Assert.NotEqual(Guid.Empty, Prepare(Open(refreshed)));
    }

    [Fact]
    public void InvalidationBeforeFirstAcceptanceRejectsExistingWorkflow()
    {
        var snapshot = Authorization();
        _clock.SetServerTime(snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(Journal, snapshot, _clock);
        Journal.InvalidateSnapshot();

        AssertCode("snapshot_invalidated", () => workflow.AcceptSnapshot());
    }

    [Fact]
    public void NewAcceptanceCannotReviveAnInvalidatedWorkflowWithTheSamePolicy()
    {
        var old = Open();
        Journal.InvalidateSnapshot();
        var refreshed = Authorization();
        refreshed.ServerTime = Now.AddSeconds(1);
        var replacement = Open(refreshed);

        AssertCode("snapshot_invalidated", () => Prepare(old));
        Assert.NotEqual(Guid.Empty, Prepare(replacement));
    }

    [Theory]
    [InlineData("oneOf", "task.caption", "{\"values\":[\"Allowed\"]}", "value_not_allowed")]
    [InlineData("requiredWhen", "task.caption", "{\"field\":\"task.other\",\"equals\":\"x\"}", "rule_context_missing")]
    [InlineData("requiredWhen", "task.other", "{\"field\":\"task.caption\",\"equals\":\"New\"}", "rule_context_missing")]
    [InlineData("requiresOnline", "task.caption", "{}", "requires_online")]
    public void InvalidOrUnverifiableRuleBlocksBeforeNativeMutation(string op, string field, string parameters, string code)
    {
        var snapshot = Authorization();
        snapshot.EffectiveProfile.Profile.Rules = [Rule(op, field, parameters)];
        var workflow = Open(snapshot);
        var nativeTitle = "Old";

        AssertCode(code, () =>
        {
            Prepare(workflow);
            nativeTitle = "New";
        });

        Assert.Equal("Old", nativeTitle);
        Assert.Empty(Journal.ReadEdits());
    }

    [Theory]
    [InlineData("work-allowed", null)]
    [InlineData("work-restricted", "value_not_allowed")]
    [InlineData(null, "rule_context_missing")]
    public void TitleValidationUsesThePinnedTaskTypeCode(string? typeId, string? expectedError)
    {
        var snapshot = Authorization();
        var mapping = Mapping("task.workType", "type", "pjTaskText12");
        using var transform = JsonDocument.Parse("""{"id":"lookupByCode","version":1,"catalog":"catalog.workType"}""");
        mapping.Transform = transform.RootElement.Clone();
        snapshot.EffectiveProfile.Profile.Mappings = [.. snapshot.EffectiveProfile.Profile.Mappings, mapping];
        snapshot.EffectiveProfile.Profile.Rules = [Rule("oneOf", "task.workType", """{"values":["Allowed"]}""")];

        const string entries = """[{"code":"Allowed","id":"work-allowed"},{"code":"Restricted","id":"work-restricted"}]""";
        snapshot.EffectiveProfile.Catalogs = new Dictionary<string, CatalogSnapshot>
        {
            ["catalog.workType"] = new()
            {
                Version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entries))).ToLowerInvariant(),
                Entries = [new() { Id = "work-allowed", Code = "Allowed" }, new() { Id = "work-restricted", Code = "Restricted" }],
            },
        };
        snapshot.TaskTypes = new TaskTypeSnapshot
        {
            Field = "pjTaskText12", Catalog = "catalog.workType",
            Values = typeId is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["T1"] = typeId },
            EditableTaskIds = [],
        };
        var workflow = Open(snapshot);
        if (expectedError is not null)
        {
            AssertCode(expectedError, () => Prepare(workflow));
            Assert.Empty(Journal.ReadEdits());
        }
        else
        {
            Assert.NotEqual(Guid.Empty, Prepare(workflow));
            Assert.Equal(EditState.Prepared, Assert.Single(Journal.ReadEdits()).State);
        }
    }

    [Fact]
    public void WarningWithUnavailableFieldDoesNotBlockTitle()
    {
        var snapshot = Authorization();
        var warning = Rule("requiredWhen", "task.caption", "{\"field\":\"task.other\",\"equals\":\"x\"}");
        warning.Severity = "warning";
        snapshot.EffectiveProfile.Profile.Rules = [warning];

        Assert.NotEqual(Guid.Empty, Prepare(Open(snapshot)));
    }

    [Fact]
    public void CatalogOnRuleFreeExportMappingDoesNotBlockTitle()
    {
        var snapshot = Authorization();
        var alias = Mapping("task.exportTitle", "subject", "pjTaskText9");
        alias.Direction = "export";
        using var transform = JsonDocument.Parse("{\"id\":\"lookupByCode\",\"version\":1,\"catalog\":\"catalog.titles\"}");
        alias.Transform = transform.RootElement.Clone();
        snapshot.EffectiveProfile.Profile.Mappings = [.. snapshot.EffectiveProfile.Profile.Mappings, alias];
        snapshot.EffectiveProfile.Catalogs = new Dictionary<string, CatalogSnapshot>
        {
            ["catalog.titles"] = new()
            {
                Version = "1ffa162a982b06b53da66906502040d7eecfb44e978e33ee3b61c90ebc56f590",
                Entries = [new() { Id = "Old", Code = "Original" }],
            },
        };

        Assert.NotEqual(Guid.Empty, Prepare(Open(snapshot)));
    }

    [Fact]
    public void ValidTitleCanBePreparedThenRecoveredFromPersistedCheckpoint()
    {
        var snapshot = Authorization();
        var original = Journal;
        var workflow = Open(snapshot);
        var operation = Prepare(workflow);
        var edit = Assert.Single(original.ReadEdits());
        Assert.Equal(EditState.Prepared, edit.State);
        Assert.Equal("task.title", Assert.Single(edit.Change.Fields).FieldKey);
        Assert.Equal("task-version", edit.Change.ExpectedEntityVersion);
        Assert.Equal("revision-1", edit.Snapshot.Revision);

        workflow.MarkApplied(_session, operation, "after");
        var onDisk = workflow.BeginSave(_session, "after");
        _clock.Invalidate();
        var reopened = new ManagedTitleWorkflow(Journal, snapshot, _clock);
        Assert.Equal(RecoveryResult.SaveCompleted, reopened.Recover(onDisk));
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void RecoveringOldCheckpointDiscardsUnsavedTitle()
    {
        var workflow = Open();
        workflow.MarkApplied(_session, Prepare(workflow), "after");
        workflow.BeginSave(_session, "after");

        Assert.Equal(RecoveryResult.UnsavedDiscarded, workflow.Recover(Initial));
        Assert.Equal(EditState.Discarded, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void FreezeUsesExactSavedOperationAndCannotIncludeAnUnsavedEdit()
    {
        var workflow = Open();
        var opId = Prepare(workflow);
        var batchId = Guid.NewGuid();
        AssertCode("edit_not_saved", () => workflow.FreezeSaved(batchId, [opId]));
        workflow.MarkApplied(_session, opId, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));

        var frozen = workflow.FreezeSaved(batchId, [opId]);
        using var request = JsonDocument.Parse(frozen.RequestJson);
        var root = request.RootElement;
        Assert.Equal("revision-1", root.GetProperty("baseRevision").GetString());
        Assert.Equal(PlanId, root.GetProperty("planId").GetGuid());
        var op = root.GetProperty("operations")[0];
        Assert.Equal(opId, op.GetProperty("opId").GetGuid());
        Assert.Equal("task-version", op.GetProperty("expectedVersion").GetString());
        Assert.Equal("New", op.GetProperty("title").GetString());
        Assert.Equal(frozen.RequestJson, workflow.FreezeSaved(batchId, [opId]).RequestJson);
        Assert.Equal(EditState.Queued, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public void RefreshedRevisionReportsConcurrentTitleForReview()
    {
        var initial = Authorization();
        var workflow = Open(initial);
        var opId = Prepare(workflow);
        workflow.MarkApplied(_session, opId, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var current = Authorization();
        current.Snapshot.Revision = "revision-2";
        current.Snapshot.Tasks[0].Title = "From Dinext";

        var refreshed = Open(current);
        var conflict = Assert.Single(refreshed.Preview(initial.Snapshot).Decisions);
        Assert.Equal(TitleDisposition.ConcurrentConflict, conflict.Disposition);
        Assert.Equal("Old", conflict.BaseTitle);
        Assert.Equal("New", conflict.LocalTitle);
        Assert.Equal("From Dinext", conflict.ServerTitle);
        AssertCode("reconciliation_required", () => refreshed.FreezeSaved(Guid.NewGuid(), [opId]));
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public async Task ConsecutiveSavedTitlesFreezeAsOneServerRenameWithoutLosingEitherLocalOperation()
    {
        var workflow = Open();
        var first = Prepare(workflow);
        workflow.MarkApplied(_session, first, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var second = workflow.Prepare(_session, "T1", "New", "Latest", "after", "latest");
        workflow.MarkApplied(_session, second, "latest");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "latest"));

        AssertCode("reconciliation_required", () => workflow.FreezeSaved(Guid.NewGuid(), [first]));
        var batch = workflow.FreezeSaved(Guid.NewGuid(), [first, second]);
        using var request = JsonDocument.Parse(batch.RequestJson);
        var activity = Assert.Single(request.RootElement.GetProperty("operations").EnumerateArray());
        Assert.Equal(second, activity.GetProperty("opId").GetGuid());
        Assert.Equal("Latest", activity.GetProperty("title").GetString());
        Assert.Equal([first, second], batch.OperationIds);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));

        using var http = new HttpClient(new AcceptedReceiptHandler(batch));
        var sender = workflow.CreateOutbox(new ExchangeClient(http, new Uri("https://test.dinext")));
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await sender.SendAsync()).Status);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Queued, edit.State));
        Journal.ConfirmReceiptApplied(batch.BatchId);
        Assert.All(Journal.ReadEdits(), edit => Assert.Equal(EditState.Acknowledged, edit.State));
    }

    [Fact]
    public void IndependentServerChangesCanUseCurrentRevisionWhenTheOriginalTitleStillMatches()
    {
        var workflow = Open();
        var op = Prepare(workflow);
        workflow.MarkApplied(_session, op, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var current = Authorization();
        current.Snapshot.Revision = "revision-2";
        current.Snapshot.Tasks[0].Version = "task-version-2";

        var refreshed = Open(current);
        var batch = refreshed.FreezeSaved(Guid.NewGuid(), [op]);
        using var request = JsonDocument.Parse(batch.RequestJson);
        Assert.Equal("revision-2", request.RootElement.GetProperty("baseRevision").GetString());
        Assert.Equal("task-version-2", request.RootElement.GetProperty("operations")[0].GetProperty("expectedVersion").GetString());
        Assert.Equal("revision-1", Assert.Single(Journal.ReadEdits()).Snapshot.Revision);
    }

    [Theory]
    [InlineData("stale_revision")]
    [InlineData("stale_task")]
    public async Task ExplicitRetryOfRejectedVersionKeepsTheOriginalFrozenBytes(string rejection)
    {
        var workflow = Open();
        var opId = Prepare(workflow);
        workflow.MarkApplied(_session, opId, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var original = workflow.FreezeSaved(Guid.NewGuid(), [opId]);
        var replacementId = Guid.NewGuid();
        AssertCode("batch_retry_forbidden", () => workflow.RetryRejected(original.BatchId, replacementId));

        using var rejected = new HttpClient(new RejectedVersionHandler(rejection));
        var first = workflow.CreateOutbox(new ExchangeClient(rejected, new Uri("https://test.dinext")));
        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, (await first.SendAsync()).Status);
        AssertCode("retry_requires_current_snapshot", () => workflow.RetryRejected(original.BatchId, replacementId));
        var current = Authorization();
        current.Snapshot.Revision = "revision-2";
        current.Snapshot.Tasks[0].Title = "Different title from Dinext";
        var conflict = Open(current);
        AssertCode("reconciliation_required", () => conflict.RetryRejected(original.BatchId, replacementId));
        Assert.Equal(original.BatchId, Journal.ReadOpenBatch()?.BatchId);

        current.Snapshot.Tasks[0].Title = "Old";
        current.EffectiveProfile.ProfileVersion++;
        AssertCode("policy_changed", () => Open(current).RetryRejected(original.BatchId, replacementId));
        current.EffectiveProfile.ProfileVersion--;
        current.Snapshot.Tasks[0].Version = "task-version-2";
        var refreshed = Open(current);
        var replacement = refreshed.RetryRejected(original.BatchId, replacementId);
        Assert.Equal(original.RequestJson, Journal.ReadBatch(original.BatchId)?.RequestJson);
        Assert.Equal(BatchState.Conflict, Journal.ReadBatch(original.BatchId)?.State);
        Assert.Equal(replacementId, Journal.ReadOpenBatch()?.BatchId);
        Assert.Equal([opId], replacement.OperationIds);
        Assert.Equal(replacement.RequestJson, refreshed.RetryRejected(original.BatchId, replacementId).RequestJson);
        using var request = JsonDocument.Parse(replacement.RequestJson);
        Assert.Equal("revision-2", request.RootElement.GetProperty("baseRevision").GetString());
        Assert.Equal("task-version-2", request.RootElement.GetProperty("operations")[0].GetProperty("expectedVersion").GetString());

        using var accepted = new HttpClient(new AcceptedReceiptHandler(replacement));
        var sender = refreshed.CreateOutbox(new ExchangeClient(accepted, new Uri("https://test.dinext")));
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await sender.SendAsync()).Status);
        AssertCode("batch_retry_forbidden", () => refreshed.RetryRejected(replacementId, Guid.NewGuid()));
        Journal.ConfirmReceiptApplied(replacement.BatchId);
        Assert.Null(Journal.ReadOpenBatch());
        Assert.Equal(EditState.Acknowledged, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public async Task RejectedPrefixCanBeRetriedWhileLaterSavedTitleRemainsForNextBatch()
    {
        var workflow = Open();
        var first = Prepare(workflow);
        workflow.MarkApplied(_session, first, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var original = workflow.FreezeSaved(Guid.NewGuid(), [first]);
        var later = workflow.Prepare(_session, "T1", "New", "Latest", "after", "latest");
        workflow.MarkApplied(_session, later, "latest");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "latest"));

        using var rejected = new HttpClient(new RejectedVersionHandler("stale_revision"));
        var client = new ExchangeClient(rejected, new Uri("https://test.dinext"));
        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, (await workflow.CreateOutbox(client).SendAsync()).Status);
        var current = Authorization();
        current.Snapshot.Revision = "revision-2";
        var refreshed = Open(current);
        var retry = refreshed.RetryRejected(original.BatchId, Guid.NewGuid());
        Assert.Equal(original.RequestJson, Journal.ReadBatch(original.BatchId)?.RequestJson);
        Assert.Equal([first], retry.OperationIds);
        Assert.Equal(EditState.Saved, Journal.ReadEdits().Last().State);

        using var accepted = new HttpClient(new AcceptedReceiptHandler(retry));
        var receiptClient = new ExchangeClient(accepted, new Uri("https://test.dinext"));
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await refreshed.CreateOutbox(receiptClient).SendAsync()).Status);
        Journal.ConfirmReceiptApplied(retry.BatchId);
        current.Snapshot.Revision = "revision-3";
        current.Snapshot.Tasks[0].Title = "New";
        current.Snapshot.Tasks[0].Version = "task-version-3";
        var following = Open(current).FreezeSaved(Guid.NewGuid(), [later]);
        using var request = JsonDocument.Parse(following.RequestJson);
        Assert.Equal("Latest", request.RootElement.GetProperty("operations")[0].GetProperty("title").GetString());
    }

    [Fact]
    public async Task AcknowledgedNetZeroChainCanUseSameRevisionAsNextBaseline()
    {
        var workflow = Open();
        var first = Prepare(workflow);
        workflow.MarkApplied(_session, first, "after");
        var undo = workflow.Prepare(_session, "T1", "New", "Old", "after", "before");
        workflow.MarkApplied(_session, undo, "before");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "before"));
        var netZero = workflow.FreezeSaved(Guid.NewGuid(), [first, undo]);

        using var http = new HttpClient(new AcceptedReceiptHandler(netZero, "revision-1"));
        var client = new ExchangeClient(http, new Uri("https://test.dinext"));
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await workflow.CreateOutbox(client).SendAsync()).Status);
        Journal.ConfirmReceiptApplied(netZero.BatchId);

        Assert.NotEqual(Guid.Empty, Prepare(Open()));
    }

    [Fact]
    public async Task PreviouslyRejectedKeyCannotBeReusedAsItsReplacement()
    {
        var workflow = Open();
        var first = Prepare(workflow);
        workflow.MarkApplied(_session, first, "after");
        workflow.CompleteSave(_session, workflow.BeginSave(_session, "after"));
        var batch = workflow.FreezeSaved(Guid.NewGuid(), [first]);
        using var http = new HttpClient(new RejectedVersionHandler("stale_revision"));
        var client = new ExchangeClient(http, new Uri("https://test.dinext"));
        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, (await workflow.CreateOutbox(client).SendAsync()).Status);
        var refreshed = Authorization();
        refreshed.Snapshot.Revision = "revision-2";
        workflow = Open(refreshed);
        var replacement = workflow.RetryRejected(batch.BatchId, Guid.NewGuid());
        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, (await workflow.CreateOutbox(client).SendAsync()).Status);
        refreshed.Snapshot.Revision = "revision-3";

        AssertCode("batch_key_conflict", () => Open(refreshed).RetryRejected(replacement.BatchId, batch.BatchId));
        Assert.Equal(replacement.BatchId, Journal.ReadOpenBatch()?.BatchId);
    }

    private ManagedTitleWorkflow Open(ManagedPlanSnapshot? snapshot = null)
    {
        var journal = Journal;
        snapshot ??= Authorization();
        _clock.SetServerTime(snapshot.ServerTime);
        var workflow = new ManagedTitleWorkflow(journal, snapshot, _clock);
        workflow.AcceptSnapshot();
        return workflow;
    }

    private Guid Prepare(ManagedTitleWorkflow workflow) => workflow.Prepare(_session, "T1", "Old", "New", "before", "after");

    private static ManagedPlanSnapshot Authorization() => new()
    {
        PlanId = PlanId, SiteId = Scope.Site, UserId = Scope.User, CanWriteProject = true, EditableTaskIds = ["T1"],
        ServerTime = Now, ValidFrom = Now, ValidUntil = Now.AddHours(1),
        Snapshot = new ProjectSnapshot
        {
            ProjectId = "P1", SchemaVersion = 1, Revision = "revision-1",
            Tasks = [new() { TaskId = "T1", Title = "Old", Version = "task-version" }],
        },
        EffectiveProfile = new EffectiveProfile
        {
            ProjectId = "P1", ProfileId = "operations", ProfileVersion = 2, TemplateVersion = 1,
            ProfileHash = new string('a', 64), RulesVersion = new string('b', 64),
            Profile = new ProfileDefinition
            {
                SchemaVersion = 1, Template = new() { Id = "managed-plan", Version = 1 },
                Mappings = [Mapping("task.caption", "subject", "pjTaskText7"), Mapping("task.other", "description", "pjTaskText8")],
            },
        },
    };

    private static ProfileMapping Mapping(string key, string source, string target) => new()
    {
        Key = key, Source = new() { Doctype = "Task", Field = source },
        Target = new() { Entity = "Task", Field = target }, Direction = "both",
    };

    private static ProfileRule Rule(string op, string field, string parameters)
    {
        using var document = JsonDocument.Parse(parameters);
        return new ProfileRule
        {
            Id = "title-rule", Version = 1, Severity = "block", Field = field,
            Operator = op, Parameters = document.RootElement.Clone(),
        };
    }

    private static void AssertCode(string expected, Action action) =>
        Assert.Equal(expected, Assert.Throws<JournalException>(action).Code);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class AcceptedReceiptHandler(FrozenBatch batch, string revision = "revision-2") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(batch.RequestJson))).ToLowerInvariant();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    message = new { batchId = batch.BatchId, revision, applied = 1, requestSha256 = sha256 },
                })),
            });
        }
    }

    private sealed class RejectedVersionHandler(string rejection) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var receiptLookup = request.Method == HttpMethod.Get;
            return Task.FromResult(new HttpResponseMessage(receiptLookup ? HttpStatusCode.NotFound : HttpStatusCode.Conflict)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    message = new { code = receiptLookup ? "receipt_missing" : rejection },
                })),
            });
        }
    }
}
