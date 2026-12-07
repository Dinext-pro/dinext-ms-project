using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedAssignmentTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("dinext-assignment-").FullName;
    private readonly Guid planId = Guid.NewGuid();
    private readonly Guid batchId = Guid.NewGuid();
    private readonly Guid opId = Guid.NewGuid();
    private readonly Guid scheduleId = Guid.NewGuid();
    private readonly Guid nextScheduleId = Guid.NewGuid();
    private readonly PlanCheckpoint original = new(Guid.NewGuid(), new string('b', 64));
    private readonly PlanCheckpoint candidate = new(Guid.NewGuid(), new string('c', 64));
    private static readonly string OriginalSha = new('d', 64);
    private static readonly string CandidateSha = new('e', 64);
    private static readonly string Revision = new('a', 64);
    private const string User = "manager@example.test";
    private const string Start = "2027-02-22T08:00:00";
    private const string Finish = "2027-02-22T16:00:00";

    private ScopedJournal Journal => new(Path.Combine(directory, "journal.sqlite"), new PlanScope("localhost", User,
        "PROJECT-001", planId.ToString("D")));

    private string Command(string user = User) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1, batchId, opId, siteId = "localhost", userId = user, planId,
        profileId = "operations", profileVersion = 1, profileHash = new string('f', 64),
        baseRevision = Revision, scheduleRevisionId = scheduleId, taskId = "TASK-001", roleId = "Engineer",
        resourceBinding = new string('e', 64),
        start = Start, finish = Finish,
        assignment = new { uniqueId = 23, taskUniqueId = 5, resourceUniqueId = 8, units = 0.25,
            workMinutes = 120, actualWorkMinutes = 0 },
    });

    private BatchReceipt Receipt() => new()
    {
        BatchId = batchId, Revision = Revision, Applied = 1, ScheduleRevisionId = nextScheduleId,
        RequestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Command()))).ToLowerInvariant(),
        Assignment = new SavedAssignment
        {
            AssignmentId = "PWA-001", Version = "2027-02-22 13:01:00", AssignmentUid = 23, TaskUid = 5,
            ResourceUid = 8, Start = Start, Finish = Finish, DateFrom = Start[..10], DateTo = Finish[..10],
            WorkMinutes = 120,
        },
    };

    [Fact]
    public async Task LostReplyRecoversReceiptBeforeSendingAgainAndInstallsOnlyMatchingCheckpoint()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha);
        Assert.Equal(AssignmentState.Prepared, Journal.ReadPendingAssignment()?.State);
        Assert.Throws<ArgumentException>(() => journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha,
            Command("other@example.test")));
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());
        Assert.Throws<JournalException>(() => journal.BeginTaskCreation(Guid.NewGuid(), Guid.NewGuid(), "New task",
            original, OriginalSha));

        using var first = new HttpClient(new Transport(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(Command(), body.RootElement.GetProperty("command").GetString());
            throw new HttpRequestException("The reply was lost after the write.");
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new ManagedAssignmentOutbox(journal, new ExchangeClient(first, new Uri("http://localhost:8000/"))).SendAsync());
        Assert.Equal(AssignmentState.Submitted, Journal.ReadPendingAssignment()?.State);
        Assert.Throws<JournalException>(() => Journal.DiscardAssignment(batchId));

        using var second = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains(batchId.ToString("D"), request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { message = Receipt() },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
            });
        }));
        var recovered = await new ManagedAssignmentOutbox(Journal,
            new ExchangeClient(second, new Uri("http://localhost:8000/"))).SendAsync();
        Assert.Equal(23, recovered.Assignment?.AssignmentUid);
        Assert.Equal(AssignmentState.ReceiptStored, Journal.ReadPendingAssignment()?.State);
        Assert.Empty(Journal.ReadAssignmentsAwaitingCapacity());
        Assert.Throws<JournalException>(() => Journal.CompleteAssignment(batchId, original));
        Journal.CompleteAssignment(batchId, candidate);
        Journal.CompleteAssignment(batchId, candidate);
        Assert.Null(Journal.ReadPendingAssignment());
        Journal.Initialize(candidate);
        Assert.Equal(recovered.BatchId, Assert.Single(Journal.ReadAssignmentsAwaitingCapacity()).BatchId);
        Journal.CompleteAssignmentCapacityCheck(batchId);
        Assert.Empty(Journal.ReadAssignmentsAwaitingCapacity());
    }

    [Fact]
    public void MismatchedReceiptCannotAdvanceThePendingCandidate()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha);
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());
        journal.MarkAssignmentSubmitted(batchId);
        var receipt = Receipt();
        receipt.Assignment!.ResourceUid++;
        Assert.Equal("assignment_receipt_mismatch", Assert.Throws<ExchangeException>(() =>
            Journal.RecordAssignmentReceipt(batchId, receipt)).Code);
        Assert.Equal(AssignmentState.Submitted, Journal.ReadPendingAssignment()?.State);
    }

    [Fact]
    public void ReopenedJournalDistinguishesAnOfflineDraftAndKeepsTheWorkingCheckpoint()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha, queuedOffline: true);
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());

        var reopened = Journal;
        var draft = Assert.IsType<AssignmentEntry>(reopened.ReadPendingAssignment());
        Assert.True(draft.QueuedOffline);
        Assert.Equal(AssignmentState.CandidateSaved, draft.State);
        Assert.Equal(candidate.Id, draft.CandidateCheckpoint?.Id);
        Assert.Equal(Command(), draft.RequestJson);
        Assert.Null(draft.Receipt);
        reopened.Initialize(original);
        Assert.Equal(RecoveryResult.Unchanged, reopened.Recover(original));
        Assert.Equal(RecoveryResult.ReconciliationRequired, reopened.Recover(candidate));
        Assert.Throws<JournalException>(() => reopened.BeginAssignment(Guid.NewGuid(), original, OriginalSha));
        Assert.Empty(reopened.ReadAssignmentsAwaitingCapacity());
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Conflict, "stale_schedule_revision", false)]
    [InlineData(true, HttpStatusCode.Conflict, "stale_schedule_revision", false)]
    [InlineData(true, HttpStatusCode.Forbidden, "forbidden", true)]
    public async Task ADefinitiveConflictKeepsTheOfflineDraftUntilTheUserCancelsIt(
        bool alreadySubmitted, HttpStatusCode postStatus, string code, bool rejectedWithoutWrite)
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha, queuedOffline: true);
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());
        if (alreadySubmitted)
            journal.MarkAssignmentSubmitted(batchId);
        var methods = new List<HttpMethod>();
        using var http = new HttpClient(new Transport(request =>
        {
            methods.Add(request.Method);
            return Task.FromResult(request.Method == HttpMethod.Get
                ? ServerError(HttpStatusCode.NotFound, "receipt_missing")
                : ServerError(postStatus, code, rejectedWithoutWrite));
        }));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        Assert.Equal(code, (await Assert.ThrowsAsync<ExchangeException>(() =>
            new ManagedAssignmentOutbox(journal, client).SendAsync())).Code);
        var reopened = Journal;
        var rejected = Assert.IsType<AssignmentEntry>(reopened.ReadPendingAssignment());
        Assert.Equal(code, rejected.ConflictCode);
        Assert.Equal(Command(), rejected.RequestJson);
        Assert.Null(rejected.Receipt);
        Assert.Equal(candidate.Id, rejected.CandidateCheckpoint?.Id);
        reopened.Initialize(original);
        Assert.Equal(RecoveryResult.Unchanged, reopened.Recover(original));
        Assert.Equal("assignment_conflict_pending", (await Assert.ThrowsAsync<JournalException>(() =>
            new ManagedAssignmentOutbox(reopened, client).SendAsync())).Code);
        Assert.Equal(alreadySubmitted ? new[] { HttpMethod.Get, HttpMethod.Post } : new[] { HttpMethod.Post }, methods);
        reopened.DiscardAssignment(batchId);
        Assert.Null(Journal.ReadPendingAssignment());
        Assert.Equal(AssignmentState.Discarded, Journal.ReadAssignment(batchId)?.State);
        Assert.Empty(Journal.ReadAssignmentsAwaitingCapacity());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceiptDeniedOrUnknownPostDoesNotDiscardADeferredAssignment(bool deniesReceipt)
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha, queuedOffline: true);
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());
        journal.MarkAssignmentSubmitted(batchId);
        using var http = new HttpClient(new Transport(request =>
        {
            var isReceipt = request.Method == HttpMethod.Get;
            return Task.FromResult(isReceipt && !deniesReceipt
                ? ServerError(HttpStatusCode.NotFound, "receipt_missing")
                : ServerError(HttpStatusCode.Forbidden, "forbidden", rejectedWithoutWrite: isReceipt));
        }));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        await Assert.ThrowsAsync<ExchangeException>(() => new ManagedAssignmentOutbox(journal, client).SendAsync());
        Assert.Equal(AssignmentState.Submitted, Journal.ReadPendingAssignment()?.State);
        Assert.Null(Journal.ReadPendingAssignment()?.ConflictCode);
        Assert.Throws<JournalException>(() => Journal.DiscardAssignment(batchId));
    }

    [Fact]
    public async Task KeepCurrentPreservesTheOfflineDraftIfTheServerChangesAgainAfterRestart()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginAssignment(batchId, original, OriginalSha, queuedOffline: true);
        journal.SaveAssignmentCandidate(batchId, candidate, CandidateSha, Command());
        var postStatus = HttpStatusCode.Conflict;
        var postCode = "stale_schedule_revision";
        using var http = new HttpClient(new Transport(request => Task.FromResult(request.Method == HttpMethod.Get
            ? ServerError(HttpStatusCode.NotFound, "receipt_missing")
            : ServerError(postStatus, postCode))));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        await Assert.ThrowsAsync<ExchangeException>(() => new ManagedAssignmentOutbox(journal, client).SendAsync());

        var replacementBatch = Guid.NewGuid();
        var replacementCheckpoint = new PlanCheckpoint(Guid.NewGuid(), new string('8', 64));
        var replacementSha = new string('9', 64);
        var request = JsonNode.Parse(Command())!.AsObject();
        request["batchId"] = replacementBatch;
        request["opId"] = Guid.NewGuid();
        request["resolution"] = new JsonObject
        {
            ["scheduleRevisionId"] = nextScheduleId, ["assignmentId"] = "PWA-001",
            ["expectedVersion"] = "2027-02-22 13:01:00", ["keepCurrent"] = true,
        };
        request["assignment"]!["resourceUniqueId"] = 9;
        Assert.Throws<JournalException>(() => journal.ResolveAssignmentConflict(batchId, replacementBatch,
            replacementCheckpoint, replacementSha, request.ToJsonString()));
        Assert.Equal("stale_schedule_revision", Journal.ReadPendingAssignment()?.ConflictCode);

        request["assignment"]!["resourceUniqueId"] = 8;
        request["assignment"]!["workMinutes"] = 180;
        journal.ResolveAssignmentConflict(batchId, replacementBatch, replacementCheckpoint, replacementSha, request.ToJsonString());
        var reopened = Journal;
        var pending = Assert.IsType<AssignmentEntry>(reopened.ReadPendingAssignment());
        Assert.Equal(replacementBatch, pending.BatchId);
        Assert.Equal(AssignmentState.CandidateSaved, pending.State);
        Assert.Equal(replacementCheckpoint.Id, pending.CandidateCheckpoint?.Id);
        Assert.Equal(replacementSha, pending.CandidateSha256);
        Assert.True(pending.QueuedOffline);
        Assert.Equal(AssignmentState.Discarded, reopened.ReadAssignment(batchId)?.State);
        Assert.Equal(RecoveryResult.Unchanged, reopened.Recover(original));
        Assert.Empty(reopened.ReadAssignmentsAwaitingCapacity());

        postStatus = HttpStatusCode.ServiceUnavailable;
        postCode = "exchange_busy";
        await Assert.ThrowsAsync<ExchangeException>(() => new ManagedAssignmentOutbox(reopened, client).SendAsync());
        Assert.Equal(replacementBatch, Journal.ReadPendingAssignment()?.BatchId);
        Assert.Equal(AssignmentState.Submitted, Journal.ReadPendingAssignment()?.State);

        postStatus = HttpStatusCode.Conflict;
        postCode = "stale_revision";
        await Assert.ThrowsAsync<ExchangeException>(() => new ManagedAssignmentOutbox(Journal, client).SendAsync());
        var restored = Assert.IsType<AssignmentEntry>(Journal.ReadPendingAssignment());
        Assert.Equal(batchId, restored.BatchId);
        Assert.Equal(candidate.Id, restored.CandidateCheckpoint?.Id);
        Assert.Equal(Command(), restored.RequestJson);
        Assert.Equal("stale_revision", restored.ConflictCode);
        Assert.Equal(AssignmentState.Discarded, Journal.ReadAssignment(replacementBatch)?.State);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
    }

    private static HttpResponseMessage ServerError(HttpStatusCode status, string code, bool rejectedWithoutWrite = false) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message = new { code, rejectedWithoutWrite } }),
            Encoding.UTF8, "application/json"),
    };

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
