using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedTaskDeletionTests : IDisposable
{
    private const string TaskId = "TASK-2026-00421";
    private const string Creation = "2026-12-05 12:00:01.044715";
    private const string Version = "2026-12-05 12:18:00.000491";
    private static readonly string OriginalSha = new('a', 64);
    private static readonly string CandidateSha = new('b', 64);
    private static readonly string BaseRevision = new('c', 64);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T12:22:00Z");
    private readonly string directory = Directory.CreateTempSubdirectory("dinext-task-deletion-").FullName;
    private readonly Guid batch = Guid.NewGuid();
    private readonly Guid plan = Guid.NewGuid();
    private readonly PlanCheckpoint original = new(Guid.NewGuid(), new string('d', 64));
    private readonly PlanCheckpoint candidate = new(Guid.NewGuid(), new string('e', 64));

    private string Database => Path.Combine(directory, "journal.sqlite");
    private PlanScope Scope => new("localhost", "manager@example.test", "P1", plan.ToString("D"));
    private ScopedJournal Journal => new(Database, Scope);
    private string Request => JsonSerializer.Serialize(new
    {
        intent = new
        {
            planId = plan, batchId = batch, taskId = TaskId, expectedVersion = Version,
            profileId = "operations", profileVersion = 1, profileHash = new string('f', 64),
            baseRevision = BaseRevision,
        },
        creation = Creation,
        validUntil = Now.AddMinutes(10).ToUnixTimeSeconds(),
        previewToken = new string('1', 64),
    }, new JsonSerializerOptions { WriteIndented = true });

    [Fact]
    public void RecoversExactIntentCandidateAndReceiptAcrossReopens()
    {
        var journal = Initialize();
        journal.StoreSnapshot(Snapshot());
        Begin(journal);
        Assert.Equal(TaskDeletionState.Prepared, Journal.ReadPendingTaskDeletion()?.State);
        Assert.Equal(Request, Journal.ReadPendingTaskDeletion()?.RequestJson);
        Assert.Equal("task_deletion_candidate_missing", Assert.Throws<JournalException>(() =>
            Journal.MarkTaskDeletionSubmitted(batch)).Code);

        Journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        Assert.Equal(CandidateSha, Journal.ReadPendingTaskDeletion()?.CandidateSha256);
        Journal.MarkTaskDeletionSubmitted(batch);
        Assert.Equal("task_deletion_outcome_unknown", Assert.Throws<JournalException>(() =>
            Journal.DiscardTaskDeletion(batch)).Code);
        Assert.Equal("task_deletion_receipt_missing", Assert.Throws<JournalException>(() =>
            Journal.CompleteTaskDeletion(batch, candidate)).Code);
        Journal.RecordTaskDeletionReceipt(batch, Receipt());
        Assert.Equal("checkpoint_mismatch", Assert.Throws<JournalException>(() =>
            Journal.CompleteTaskDeletion(batch, original)).Code);
        Assert.Equal(Creation, Journal.ReadPendingTaskDeletion()?.Receipt?.Deletion?.Creation);

        Journal.CompleteTaskDeletion(batch, candidate);
        Journal.CompleteTaskDeletion(batch, candidate);
        Assert.Null(Journal.ReadPendingTaskDeletion());
        Assert.Null(Journal.ReadSnapshot());
        Assert.Equal(TaskDeletionState.Completed, Journal.ReadTaskDeletion(batch)?.State);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(candidate));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(original));
    }

    [Fact]
    public void PendingDeletionLocksTheOrdinaryJournalAndItsScope()
    {
        var journal = Initialize();
        journal.StoreSnapshot(Snapshot());
        Begin(journal);
        Assert.Equal("task_deletion_pending", Assert.Throws<JournalException>(() => Journal.Recover(original)).Code);
        Assert.Equal("task_deletion_pending", Assert.Throws<JournalException>(() =>
            Journal.BeginTaskCreation(Guid.NewGuid(), Guid.NewGuid(), "New leaf", original, OriginalSha)).Code);
        Assert.Equal("task_deletion_pending", Assert.Throws<JournalException>(() =>
            Journal.Prepare(Guid.NewGuid(), Rename(), original.Fingerprint, "rename", Now)).Code);
        var other = new ScopedJournal(Database, new PlanScope("localhost", "other@example.test", "P1", Scope.PlanId));
        Assert.Null(other.ReadPendingTaskDeletion());
        Assert.Null(other.ReadTaskDeletion(batch));
        Journal.DiscardTaskDeletion(batch);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        Assert.NotNull(Journal.ReadSnapshot());
    }

    [Fact]
    public void SavedTitleEditsMustBeDeliveredBeforeStartingDeletion()
    {
        var journal = Initialize();
        journal.StoreSnapshot(Snapshot());
        var session = Guid.NewGuid();
        var rename = Rename();
        journal.Prepare(session, rename, original.Fingerprint, "renamed", Now);
        journal.MarkApplied(session, rename.OpId, "renamed");
        var save = journal.BeginSave(session, "renamed");
        journal.CompleteSave(session, save);

        Assert.Equal("task_deletion_edits_pending", Assert.Throws<JournalException>(() =>
            Journal.BeginTaskDeletion(batch, 7, save, OriginalSha, Request)).Code);
        Assert.Null(Journal.ReadPendingTaskDeletion());
        Assert.Equal(EditState.Saved, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public async Task LostReplyKeepsTheExactRequestAndRecoveryReadsTheReceiptWithoutReapplying()
    {
        var journal = Initialize();
        Begin(journal);
        journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        int posts = 0;
        using var http = new HttpClient(new Transport(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(Request, body.RootElement.GetProperty("command").GetString());
                throw new HttpRequestException("lost reply");
            }
            Assert.Contains("/dinext_msproject.api.managed.receipt", request.RequestUri!.AbsolutePath);
            Assert.Contains("batch_id=" + batch.ToString("D"), request.RequestUri.Query);
            return Reply(HttpStatusCode.OK, Receipt());
        }));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));
        await Assert.ThrowsAsync<HttpRequestException>(() => new ManagedTaskDeletionOutbox(Journal, client).SendAsync());
        Assert.Equal(TaskDeletionState.Submitted, Journal.ReadPendingTaskDeletion()?.State);
        Assert.Equal(Request, Journal.ReadPendingTaskDeletion()?.RequestJson);

        var receipt = await new ManagedTaskDeletionOutbox(Journal, client, _ =>
            throw new InvalidOperationException("The current profile is unavailable.")).SendAsync();
        Assert.Equal(Creation, receipt.Deletion?.Creation);
        Assert.Equal(1, posts);
        Assert.Equal(TaskDeletionState.ReceiptStored, Journal.ReadPendingTaskDeletion()?.State);
    }

    [Theory]
    [InlineData("stale_revision", HttpStatusCode.Conflict, true)]
    [InlineData("task_not_deletable", HttpStatusCode.Forbidden, true)]
    [InlineData("native_write_forbidden", HttpStatusCode.Forbidden, true)]
    [InlineData("forbidden", HttpStatusCode.Forbidden, false)]
    [InlineData("exchange_busy", HttpStatusCode.ServiceUnavailable, false)]
    public async Task OnlyDefinitiveRefusalUnlocksTheOriginalCheckpoint(string code, HttpStatusCode status, bool rejected)
    {
        var journal = Initialize();
        Begin(journal);
        journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        using var http = new HttpClient(new Transport(_ => Task.FromResult(Reply(status, new { code }))));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));

        Assert.Equal(code, (await Assert.ThrowsAsync<ExchangeException>(() =>
            new ManagedTaskDeletionOutbox(Journal, client).SendAsync())).Code);
        if (rejected)
        {
            Assert.Null(Journal.ReadPendingTaskDeletion());
            Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        }
        else
        {
            Assert.Equal(TaskDeletionState.Submitted, Journal.ReadPendingTaskDeletion()?.State);
        }
    }

    [Fact]
    public async Task MissingReceiptDoesNotAuthorizeReplay()
    {
        var journal = Initialize();
        Begin(journal);
        journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        journal.MarkTaskDeletionSubmitted(batch);
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(Reply(HttpStatusCode.NotFound, new { code = "receipt_missing" }));
        }));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));
        var outbox = new ManagedTaskDeletionOutbox(journal, client, _ =>
            throw new InvalidOperationException("The recovery is signed in under a different actor."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.SendAsync());
        Assert.Equal(TaskDeletionState.Submitted, Journal.ReadPendingTaskDeletion()?.State);
    }

    [Theory]
    [InlineData("task_deletion_protected", false)]
    [InlineData("preview_expired", true)]
    public async Task RetryKeepsTheOriginalPostPendingUntilTheServerRulesItOut(string code, bool rejected)
    {
        var journal = Initialize();
        Begin(journal);
        journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        journal.MarkTaskDeletionSubmitted(batch);
        using var http = new HttpClient(new Transport(request => Task.FromResult(request.Method == HttpMethod.Get
            ? Reply(HttpStatusCode.NotFound, new { code = "receipt_missing" })
            : Reply(HttpStatusCode.Conflict, new { code }))));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));

        Assert.Equal(code, (await Assert.ThrowsAsync<ExchangeException>(() =>
            new ManagedTaskDeletionOutbox(journal, client).SendAsync())).Code);
        Assert.Equal(rejected ? TaskDeletionState.Discarded : TaskDeletionState.Submitted, Journal.ReadTaskDeletion(batch)?.State);
    }

    [Fact]
    public void AReceiptForADifferentGenerationCannotAdvanceTheLocalPlan()
    {
        var journal = Initialize();
        Begin(journal);
        journal.SaveTaskDeletionCandidate(batch, candidate, CandidateSha);
        journal.MarkTaskDeletionSubmitted(batch);
        var wrong = Receipt();
        wrong.Deletion!.Creation = "2026-12-05 13:06:01.044715";

        Assert.Equal("deletion_receipt_mismatch", Assert.Throws<ExchangeException>(() =>
            Journal.RecordTaskDeletionReceipt(batch, wrong)).Code);
        Assert.Equal(TaskDeletionState.Submitted, Journal.ReadPendingTaskDeletion()?.State);
    }

    private ScopedJournal Initialize()
    {
        var journal = Journal;
        journal.Initialize(original);
        return journal;
    }

    private void Begin(ScopedJournal journal) => journal.BeginTaskDeletion(batch, 7, original, OriginalSha, Request);

    private OfflineSnapshot Snapshot() => new(Scope, 1, "revision-1", "rules-1",
        new ProfileStamp("operations", 1, 1, new string('f', 64)), Now, Now.AddHours(1), true,
        new[] { "task.title" }, new Dictionary<string, string>());

    private static LocalChange Rename() => new(Guid.NewGuid(), "Task", TaskId, "version",
        new[] { new FieldChange("task.title", "\"Before\"", "\"After\"") });

    private BatchReceipt Receipt() => new()
    {
        BatchId = batch,
        Applied = 1,
        Revision = new string('2', 64),
        RequestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Request))).ToLowerInvariant(),
        Deletion = new DeletedTask { TaskId = TaskId, Creation = Creation, PreviousVersion = Version },
    };

    private static HttpResponseMessage Reply(HttpStatusCode status, object message) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
    };

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
