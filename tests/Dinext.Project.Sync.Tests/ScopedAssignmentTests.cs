using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
