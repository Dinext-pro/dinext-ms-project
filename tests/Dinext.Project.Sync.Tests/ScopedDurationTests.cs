using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ScopedDurationTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("dinext-duration-").FullName;
    private readonly Guid planId = Guid.NewGuid();
    private readonly Guid batchId = Guid.NewGuid();
    private readonly Guid sourceRevision = Guid.NewGuid();
    private readonly Guid newSchedule = Guid.NewGuid();
    private readonly PlanCheckpoint original = new(Guid.NewGuid(), new string('b', 64));
    private readonly PlanCheckpoint candidate = new(Guid.NewGuid(), new string('c', 64));
    private static readonly string OriginalSha = new('d', 64);
    private static readonly string CandidateSha = new('e', 64);
    private const string User = "manager@example.test";
    private const string Project = "PROJECT-001";
    private const string Start = "2027-03-05T09:00:00";
    private const string Finish = "2027-03-11T11:00:00";
    private static readonly Uri Origin = new("http://localhost:8000/");

    private ScopedJournal Journal => new(Path.Combine(directory, "journal.sqlite"), new PlanScope("localhost", User,
        Project, planId.ToString("D")));

    [Fact]
    public async Task RestoresAnOfflineCandidateAndRecoversALostReplyBeforeInstallingIt()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginDurationChange(batchId, original, OriginalSha);
        Assert.Equal(DurationChangeState.Prepared, Journal.ReadPendingDurationChange()?.State);
        Assert.Throws<ArgumentException>(() => journal.SaveDurationCandidate(batchId, candidate, CandidateSha,
            Command("other@example.test")));
        journal.SaveDurationCandidate(batchId, candidate, CandidateSha, Command());
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(candidate));
        var concurrent = Assert.Throws<JournalException>(() => Journal.BeginAssignment(Guid.NewGuid(), original, OriginalSha));
        Assert.Equal("duration_change_pending", concurrent.Code);

        using var first = new HttpClient(new Transport(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(Command(), body.RootElement.GetProperty("command").GetString());
            throw new HttpRequestException("The reply was lost after the write.");
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new ManagedDurationOutbox(journal, new ExchangeClient(first, Origin)).SendAsync());
        Assert.Equal(DurationChangeState.Submitted, Journal.ReadPendingDurationChange()?.State);
        Assert.Throws<JournalException>(() => Journal.DiscardDurationChange(batchId));

        using var second = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(Reply(HttpStatusCode.OK, Receipt()));
        }));
        var recovered = await new ManagedDurationOutbox(Journal, new ExchangeClient(second, Origin)).SendAsync();

        Assert.Equal(newSchedule, recovered.ScheduleRevisionId);
        Assert.Equal(DurationChangeState.ReceiptStored, Journal.ReadPendingDurationChange()?.State);
        Assert.Throws<JournalException>(() => Journal.CompleteDurationChange(batchId, original));
        Journal.CompleteDurationChange(batchId, candidate);
        Assert.Null(Journal.ReadPendingDurationChange());
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(candidate));
    }

    [Fact]
    public async Task KeepsTheCandidateAndItsEvidenceAfterAConfirmedConflict()
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginDurationChange(batchId, original, OriginalSha);
        journal.SaveDurationCandidate(batchId, candidate, CandidateSha, Command());
        using var http = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            return Task.FromResult(Reply(HttpStatusCode.Conflict, new { code = "stale_revision" }));
        }));
        var outbox = new ManagedDurationOutbox(journal, new ExchangeClient(http, Origin));

        await Assert.ThrowsAsync<ExchangeException>(() => outbox.SendAsync());

        var pending = Journal.ReadPendingDurationChange();
        Assert.Equal("stale_revision", pending?.ConflictCode);
        Assert.Equal(Command(), pending?.RequestJson);
        Assert.Equal(CandidateSha, pending?.CandidateSha256);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        Journal.DiscardDurationChange(batchId);
        Assert.Null(Journal.ReadPendingDurationChange());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoversTheChosenCurrentCheckpointAndQueuesOnlyTheRecalculatedCommand(bool useLocal)
    {
        var journal = Journal;
        journal.Initialize(original);
        journal.BeginDurationChange(batchId, original, OriginalSha);
        journal.SaveDurationCandidate(batchId, candidate, CandidateSha, Command());
        using var http = new HttpClient(new Transport(_ =>
            Task.FromResult(Reply(HttpStatusCode.Conflict, new { code = "stale_revision" }))));
        await Assert.ThrowsAsync<ExchangeException>(() =>
            new ManagedDurationOutbox(journal, new ExchangeClient(http, Origin)).SendAsync());
        var resolutionId = Guid.NewGuid();
        var current = new PlanCheckpoint(Guid.NewGuid(), new string('9', 64));
        var recalculated = new PlanCheckpoint(Guid.NewGuid(), new string('8', 64));
        var revision = new string('3', 64);
        var exportId = new string('4', 64);
        var verifiedSha256 = new string('5', 64);
        var currentHash = new string('7', 64);
        var recalculatedHash = new string('6', 64);
        var command = Command(batch: resolutionId, schedule: newSchedule, revision: revision);
        var resolution = new DurationConflictResolution(resolutionId, newSchedule, revision, exportId, verifiedSha256, current, currentHash,
            useLocal ? recalculated : null, useLocal ? recalculatedHash : null, useLocal ? command : null);

        if (useLocal)
        {
            var stale = new DurationConflictResolution(resolutionId, newSchedule, revision, exportId, verifiedSha256, current, currentHash,
                recalculated, recalculatedHash, Command(batch: resolutionId));
            Assert.Throws<JournalException>(() => journal.StageDurationConflictResolution(batchId, stale));
            Assert.Null(Journal.ReadPendingDurationChange()?.Resolution);
        }
        journal.StageDurationConflictResolution(batchId, resolution);
        Assert.Equal(resolutionId, Journal.ReadPendingDurationChange()?.Resolution?.Id);
        Assert.Throws<JournalException>(() => Journal.DiscardDurationChange(batchId));
        Assert.Throws<JournalException>(() => Journal.CompleteDurationConflictResolution(batchId, resolutionId, candidate));
        Assert.Throws<JournalException>(() => Journal.ResetDurationConflictResolution(batchId, resolutionId, current));
        Assert.Equal(batchId, Journal.ReadPendingDurationChange()?.BatchId);
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(original));
        Assert.Equal(RecoveryResult.ReconciliationRequired, Journal.Recover(current));
        Journal.ResetDurationConflictResolution(batchId, resolutionId, original);
        Assert.Equal(Command(), Journal.ReadPendingDurationChange()?.RequestJson);
        Assert.Null(Journal.ReadPendingDurationChange()?.Resolution);
        Journal.StageDurationConflictResolution(batchId, resolution);

        Journal.CompleteDurationConflictResolution(batchId, resolutionId, current);
        Journal.CompleteDurationConflictResolution(batchId, resolutionId, current);

        var pending = Journal.ReadPendingDurationChange();
        Assert.Equal(RecoveryResult.Unchanged, Journal.Recover(current));
        if (useLocal)
        {
            Assert.Equal(resolutionId, pending?.BatchId);
            Assert.Equal(DurationChangeState.CandidateSaved, pending?.State);
            Assert.Equal(currentHash, pending?.OriginalSha256);
            Assert.Equal(recalculatedHash, pending?.CandidateSha256);
            Assert.Equal(command, pending?.RequestJson);
            Assert.Null(pending?.Receipt);
        }
        else
        {
            Assert.Null(pending);
        }
    }

    private string Command(string user = User, Guid? batch = null, Guid? schedule = null, string? revision = null) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1, batchId = batch ?? batchId, siteId = "localhost", userId = user, planId,
        profileId = "operations", profileVersion = 1, profileHash = new string('f', 64),
        baseRevision = revision ?? new string('a', 64), scheduleRevisionId = schedule ?? sourceRevision, taskId = "TASK-001",
        durationMinutes = 960, projectStart = Start, projectFinish = Finish,
        changes = new[] { new { taskId = "TASK-001", start = Start, finish = "2027-03-09T18:00:00", durationMinutes = 960 } },
    });

    private BatchReceipt Receipt() => new()
    {
        BatchId = batchId, Revision = new string('5', 64), Applied = 1, ScheduleRevisionId = newSchedule,
        RequestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Command()))).ToLowerInvariant(),
    };

    private static HttpResponseMessage Reply(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message = payload },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
    };

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class Transport(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request);
    }
}
