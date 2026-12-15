using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedTaskCreationTests : IDisposable
{
    private const string Title = "New managed leaf";
    private const int TaskUid = 17;
    private static readonly string OriginalSha = new('a', 64);
    private static readonly string CandidateSha = new('b', 64);
    private static readonly string ConfirmedSha = new('c', 64);
    private static readonly string Revision = new('d', 64);
    private readonly string directory = Directory.CreateTempSubdirectory("dinext-task-creation-").FullName;
    private readonly Guid batch = Guid.NewGuid();
    private readonly Guid plan = Guid.NewGuid();
    private readonly Guid clientTask = Guid.NewGuid();
    private readonly PlanCheckpoint original = new(Guid.NewGuid(), new string('e', 64));
    private readonly PlanCheckpoint confirmed = new(Guid.NewGuid(), new string('f', 64));

    private ScopedJournal Journal => new(Path.Combine(directory, "journal.sqlite"),
        new PlanScope("localhost", "manager@example.test", "P1", plan.ToString("D")));

    private string Request => RequestFor(clientTask);

    [Fact]
    public void ReopeningRequiresAReceiptAndMappedCheckpointBeforeCompletingCreation()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginTaskCreation(batch, clientTask, Title, original, OriginalSha);
        Assert.Equal(TaskCreationState.Prepared, Journal.ReadPendingTaskCreation()?.State);
        Assert.Equal("task_creation_pending", Assert.Throws<JournalException>(() => Journal.Recover(original)).Code);
        Assert.Throws<JournalException>(() => Journal.MarkTaskCreationSubmitted(batch));
        Assert.Throws<JournalException>(() =>
            Journal.SaveTaskCreationCandidate(batch, CandidateSha, RequestFor(Guid.NewGuid())));

        Journal.SaveTaskCreationCandidate(batch, CandidateSha, Request);
        Assert.Equal(Request, Journal.ReadPendingTaskCreation()?.RequestJson);
        Assert.Equal(CandidateSha, Journal.ReadPendingTaskCreation()?.CandidateSha256);
        Assert.True(Journal.MarkTaskCreationSubmitted(batch));
        Assert.False(Journal.MarkTaskCreationSubmitted(batch));
        Assert.Throws<JournalException>(() => Journal.DiscardTaskCreation(batch));
        Assert.Throws<ExchangeException>(() => Journal.RecordTaskCreationReceipt(batch, Receipt(TaskUid + 1)));
        Journal.RecordTaskCreationReceipt(batch, Receipt(TaskUid));
        Assert.Equal("TASK-NEW", Journal.ReadPendingTaskCreation()?.Receipt?.CreatedTask?.TaskId);
        Assert.Throws<JournalException>(() => Journal.CompleteTaskCreation(batch, confirmed));

        Journal.SaveConfirmedTaskCreationCandidate(batch, confirmed, ConfirmedSha);
        Assert.Equal(ConfirmedSha, Journal.ReadPendingTaskCreation()?.ConfirmedSha256);
        Journal.CompleteTaskCreation(batch, confirmed);
        Journal.CompleteTaskCreation(batch, confirmed);
        Assert.Null(Journal.ReadPendingTaskCreation());
        Assert.Equal(TaskCreationState.Completed, Journal.ReadTaskCreation(batch)?.State);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(confirmed));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(original));
    }

    [Fact]
    public void AnUnsubmittedCandidateCanBeDiscardedWithoutChangingTheCheckpoint()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginTaskCreation(batch, clientTask, Title, original, OriginalSha);
        journal.SaveTaskCreationCandidate(batch, CandidateSha, Request);
        Assert.Equal("task_creation_pending", Assert.Throws<JournalException>(() =>
            Journal.BeginTaskCreation(Guid.NewGuid(), Guid.NewGuid(), Title, original, OriginalSha)).Code);

        Journal.DiscardTaskCreation(batch);
        Assert.Equal(TaskCreationState.Discarded, Journal.ReadTaskCreation(batch)?.State);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
    }

    [Fact]
    public async Task RecoveryReadsTheReceiptBeforeSendingAnythingAfterALostReply()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginTaskCreation(batch, clientTask, Title, original, OriginalSha);
        journal.SaveTaskCreationCandidate(batch, CandidateSha, Request);
        var posts = 0;
        using var http = new HttpClient(new Transport(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(Request, json.RootElement.GetProperty("command").GetString());
                throw new HttpRequestException("lost reply");
            }
            Assert.Contains("/dinext_msproject.api.managed.receipt", request.RequestUri!.AbsolutePath);
            Assert.Contains("batch_id=" + batch.ToString("D"), request.RequestUri.Query);
            return Reply(HttpStatusCode.OK, Receipt(TaskUid));
        }));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));
        await Assert.ThrowsAsync<HttpRequestException>(() => new ManagedTaskCreationOutbox(Journal, client).SendAsync());
        Assert.Equal(TaskCreationState.Submitted, Journal.ReadPendingTaskCreation()?.State);

        var receipt = await new ManagedTaskCreationOutbox(Journal, client,
            _ => throw new InvalidOperationException("No initial authority available")).SendAsync();
        Assert.Equal(clientTask, receipt.CreatedTask?.ClientTaskId);
        Assert.Equal(1, posts);
        Assert.Equal(TaskCreationState.ReceiptStored, Journal.ReadPendingTaskCreation()?.State);
    }

    [Theory]
    [InlineData("stale_revision", false)]
    [InlineData("preview_expired", true)]
    public async Task AfterAnUnknownOutcomeOnlyLockedExpiryCanDiscardTheCandidate(string error, bool expired)
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginTaskCreation(batch, clientTask, Title, original, OriginalSha);
        journal.SaveTaskCreationCandidate(batch, CandidateSha, Request);
        journal.MarkTaskCreationSubmitted(batch);
        using var http = new HttpClient(new Transport(request => Task.FromResult(request.Method == HttpMethod.Get
            ? Reply(HttpStatusCode.NotFound, new { code = "receipt_missing" })
            : Reply(HttpStatusCode.Conflict, new { code = error }))));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test"));

        Assert.Equal(error, (await Assert.ThrowsAsync<ExchangeException>(() =>
            new ManagedTaskCreationOutbox(Journal, client).SendAsync())).Code);
        Assert.Equal(expired ? TaskCreationState.Discarded : TaskCreationState.Submitted,
            Journal.ReadTaskCreation(batch)?.State);
    }

    private string RequestFor(Guid task) => JsonSerializer.Serialize(new
    {
        intent = new
        {
            planId = plan, batchId = batch, clientTaskId = task, taskUid = TaskUid, title = Title,
            siteId = "localhost", userId = "manager@example.test",
            profileId = "operations", profileVersion = 1, profileHash = new string('0', 64), baseRevision = Revision,
        },
        validUntil = 1796289000,
        previewToken = new string('1', 64),
    });

    private BatchReceipt Receipt(int taskUid) => new()
    {
        BatchId = batch, Applied = 1, Revision = new string('2', 64),
        RequestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Request))).ToLowerInvariant(),
        CreatedTask = new CreatedTask
        {
            TaskId = "TASK-NEW", Creation = "2026-12-05 08:00:01.001122", Version = "2026-12-05 08:00:01.001122",
            ClientTaskId = clientTask, TaskUid = taskUid,
        },
    };

    private static HttpResponseMessage Reply(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message = payload },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
    };

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => reply(request);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
