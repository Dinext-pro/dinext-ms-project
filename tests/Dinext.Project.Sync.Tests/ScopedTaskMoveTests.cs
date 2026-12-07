using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedTaskMoveTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("dinext-task-move-").FullName;
    private readonly Guid plan = Guid.NewGuid();
    private readonly Guid batch = Guid.NewGuid();
    private readonly Guid schedule = Guid.NewGuid();
    private readonly Guid confirmedSchedule = Guid.NewGuid();
    private readonly PlanCheckpoint original = new(Guid.NewGuid(), new string('a', 64));
    private readonly PlanCheckpoint candidate = new(Guid.NewGuid(), new string('b', 64));
    private static readonly string OriginalHash = new('c', 64);
    private static readonly string CandidateHash = new('d', 64);
    private const string User = "planner@example.test";
    private string Database => Path.Combine(directory, "journal.sqlite");
    private ScopedJournal Journal => new(Database, Scope(User));
    private PlanScope Scope(string user) => new("localhost", user, "PROJ-1", plan.ToString("D"));

    [Fact]
    public async Task AColdStartRecoversTheReceiptForTheExactSavedCandidateWithoutSendingAgain()
    {
        Prepare();
        var frozen = Command(User);
        int posts = 0;
        using var http = new HttpClient(new Transport(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(frozen, json.RootElement.GetProperty("command").GetString());
                throw new HttpRequestException("the response was lost");
            }
            Assert.Contains("dinext_msproject.api.managed.receipt", request.RequestUri!.AbsolutePath);
            Assert.Contains(batch.ToString("D"), request.RequestUri.Query);
            return Reply(HttpStatusCode.OK, Receipt(frozen));
        }));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test/"));

        await Assert.ThrowsAsync<HttpRequestException>(() => new ManagedTaskMoveOutbox(Journal, client).SendAsync());

        var staged = Journal.ReadPendingTaskMove();
        Assert.Equal(TaskMoveState.Submitted, staged?.State);
        Assert.Equal(frozen, staged?.RequestJson);
        Assert.Equal(CandidateHash, staged?.CandidateSha256);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(candidate));
        Assert.Equal("task_move_outcome_unknown", Assert.Throws<JournalException>(() => Journal.DiscardTaskMove(batch)).Code);
        Assert.Equal("task_move_receipt_missing",
            Assert.Throws<JournalException>(() => Journal.CompleteTaskMove(batch, candidate)).Code);

        var recovered = await new ManagedTaskMoveOutbox(Journal, client).SendAsync();

        Assert.Equal(1, posts);
        Assert.Equal(confirmedSchedule, recovered.ScheduleRevisionId);
        Assert.Equal("checkpoint_mismatch",
            Assert.Throws<JournalException>(() => Journal.CompleteTaskMove(batch, original)).Code);
        Journal.CompleteTaskMove(batch, candidate);
        Journal.CompleteTaskMove(batch, candidate);
        Assert.Null(Journal.ReadPendingTaskMove());
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(candidate));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(original));
    }

    [Theory]
    [InlineData(false, "preview_changed", true)]
    [InlineData(true, "preview_changed", false)]
    [InlineData(true, "preview_expired", true)]
    public async Task RecoveryHoldsTheCandidateUntilTheServerProvesItCannotApply(bool retry, string errorCode, bool rejected)
    {
        Prepare();
        var loseReply = retry;
        using var http = new HttpClient(new Transport(request =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Reply(HttpStatusCode.NotFound, new { code = "receipt_missing" }));
            if (loseReply)
            {
                loseReply = false;
                throw new HttpRequestException("the response was lost");
            }
            return Task.FromResult(Reply(HttpStatusCode.Conflict, new { code = errorCode }));
        }));
        var client = new ExchangeClient(http, new Uri("https://planning.example.test/"));
        if (retry)
            await Assert.ThrowsAsync<HttpRequestException>(() => new ManagedTaskMoveOutbox(Journal, client).SendAsync());

        var error = await Assert.ThrowsAsync<ExchangeException>(() => new ManagedTaskMoveOutbox(Journal, client).SendAsync());

        Assert.Equal(errorCode, error.Code);
        Assert.Equal(rejected ? errorCode : null, Journal.ReadPendingTaskMove()?.ConflictCode);
        if (rejected)
        {
            Assert.Equal(CandidateHash, Journal.ReadPendingTaskMove()?.CandidateSha256);
            Journal.DiscardTaskMove(batch);
            Assert.Null(Journal.ReadPendingTaskMove());
            Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        }
    }

    [Fact]
    public void OnlyTheSameUserAndExclusiveSavedPlanCanStageTheCandidate()
    {
        Journal.Initialize(original);
        Journal.BeginTaskMove(batch, original, OriginalHash);
        Assert.Null(new ScopedJournal(Database, Scope("other@example.test")).ReadPendingTaskMove());
        Assert.Equal(TaskMoveState.Prepared, Journal.ReadPendingTaskMove()?.State);
        Assert.Throws<ArgumentException>(() =>
            Journal.SaveTaskMoveCandidate(batch, candidate, CandidateHash, Command("other@example.test")));
        Assert.Equal("task_move_pending", Assert.Throws<JournalException>(() =>
            Journal.BeginTaskCreation(Guid.NewGuid(), Guid.NewGuid(), "Another edit", original, OriginalHash)).Code);
        Assert.Equal("task_move_candidate_changed", Assert.Throws<JournalException>(() =>
            Journal.SaveTaskMoveCandidate(batch, original, CandidateHash, Command(User))).Code);
        Journal.SaveTaskMoveCandidate(batch, candidate, CandidateHash, Command(User));
        Assert.Equal(TaskMoveState.CandidateSaved, Journal.ReadPendingTaskMove()?.State);
    }

    private void Prepare()
    {
        Journal.Initialize(original);
        Journal.BeginTaskMove(batch, original, OriginalHash);
        Journal.SaveTaskMoveCandidate(batch, candidate, CandidateHash, Command(User));
    }

    private string Command(string user) => JsonSerializer.Serialize(new
    {
        intent = new
        {
            schemaVersion = 1, planId = plan, batchId = batch, taskId = "MOVE", parentTaskId = "PARENT",
            beforeTaskId = (string?)null, siteId = "localhost", userId = user, profileId = "managed",
            profileVersion = 1, profileHash = new string('e', 64), baseRevision = new string('f', 64),
            scheduleRevisionId = schedule,
        },
        validUntil = 1796640000,
        previewToken = new string('1', 64),
        summaryChanges = Array.Empty<object>(),
    });

    private object Receipt(string command) => new
    {
        batchId = batch, applied = 1, revision = new string('2', 64), scheduleRevisionId = confirmedSchedule,
        requestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command))).ToLowerInvariant(),
    };

    private static HttpResponseMessage Reply(HttpStatusCode code, object message) => new(code)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message }), Encoding.UTF8, "application/json"),
    };

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
