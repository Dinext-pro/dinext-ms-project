using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class DurationProtocolTests
{
    private const string Project = "PROJ-1";
    private const string Start = "2027-03-05T09:00:00";
    private const string Finish = "2027-03-11T11:00:00";
    private static readonly string BaseRevision = new('a', 64);
    private static readonly string NewRevision = new('b', 64);
    private static readonly Guid PlanId = Guid.NewGuid();
    private static readonly Guid BatchId = Guid.NewGuid();
    private static readonly Guid ScheduleRevision = Guid.NewGuid();

    [Fact]
    public async Task ChecksTheReceiptAgainstTheExactFrozenCandidate()
    {
        var plan = Plan();
        var frozen = ExchangeClient.PrepareManagedDuration(plan, BatchId, "T-1", 960, Start, Finish, Changes());
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
        var newSchedule = Guid.NewGuid();
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/method/dinext_msproject.api.managed_duration.apply_duration", request.RequestUri!.AbsolutePath);
            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(frozen, requestJson.RootElement.GetProperty("command").GetString());
            using var command = JsonDocument.Parse(frozen);
            Assert.Equal(ScheduleRevision, command.RootElement.GetProperty("scheduleRevisionId").GetGuid());
            Assert.Equal("member@example.test", command.RootElement.GetProperty("userId").GetString());
            Assert.Equal(960, command.RootElement.GetProperty("durationMinutes").GetInt32());
            return Reply(digest, newSchedule);
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var receipt = await client.ApplyManagedDurationAsync(Project, PlanId, BatchId, frozen);

        Assert.Equal(newSchedule, receipt.ScheduleRevisionId);
        Assert.Equal(NewRevision, receipt.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChecksReceiptRecoveryForTheSameScheduleAndBytes(bool wrongDigest)
    {
        var frozen = ExchangeClient.PrepareManagedDuration(Plan(), BatchId, "T-1", 960, Start, Finish, Changes());
        var digest = wrongDigest ? BaseRevision : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/method/dinext_msproject.api.managed.receipt", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Reply(digest, wrongDigest ? Guid.NewGuid() : ScheduleRevision));
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetManagedDurationReceiptAsync(Project, PlanId, BatchId, frozen));

        Assert.Equal(wrongDigest ? "receipt_payload_mismatch" : "duration_receipt_mismatch", error.Code);
    }

    [Fact]
    public void RequiresPermissionForTheSelectedTaskAndAVisibleCandidate()
    {
        var plan = Plan();
        Assert.Throws<ArgumentException>(() =>
            ExchangeClient.PrepareManagedDuration(plan, BatchId, "T-2", 960, Start, Finish, Changes()));
        var foreign = Changes();
        foreign[1].TaskId = "T-3";
        Assert.Throws<ArgumentException>(() =>
            ExchangeClient.PrepareManagedDuration(plan, BatchId, "T-1", 960, Start, Finish, foreign));
        plan.DurationOptions!.EditableStartTaskIds = new[] { "T-3" };
        Assert.Throws<ExchangeException>(() => ExchangeClient.ValidateManagedSnapshot(plan, Project, PlanId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadsAConflictBaseOnlyForTheVerifiedCurrentSchedule(bool matches)
    {
        var frozen = ExchangeClient.PrepareManagedDuration(Plan(), BatchId, "T-1", 960, Start, Finish, Changes());
        byte[] mpp = [11, 29, 47];
        var digest = Convert.ToHexString(SHA256.HashData(mpp)).ToLowerInvariant();
        var currentSchedule = Guid.NewGuid();
        var exportId = new string('c', 64);
        var downloaded = false;
        using var http = new HttpClient(new Handler(async request =>
        {
            var route = request.RequestUri!.AbsolutePath.Split('/').Last();
            switch (route)
            {
                case "dinext_msproject.api.managed_duration_conflict.preview":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()))
                        Assert.Equal(frozen, body.RootElement.GetProperty("command").GetString());
                    return Message(new
                    {
                        batchId = BatchId, taskId = "T-1", originalScheduleRevisionId = ScheduleRevision,
                        currentScheduleRevisionId = currentSchedule, currentRevision = NewRevision,
                        localMinutes = 960, currentMinutes = 720, canUseLocal = true,
                    });
                case "dinext_msproject.api.managed_duration_conflict.prepare":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()))
                        Assert.Equal(currentSchedule, body.RootElement.GetProperty("schedule_revision_id").GetGuid());
                    return Message(new { exportId, scheduleRevisionId = currentSchedule, sourceRevision = NewRevision });
                case "dinext_msproject.api.managed_duration_conflict.status":
                    Assert.Contains("plan_id=" + PlanId.ToString("D"), request.RequestUri.Query);
                    Assert.Contains("export_id=" + exportId, request.RequestUri.Query);
                    return Message(new { state = "ready", artifactSha256 = digest });
                case "dinext_msproject.api.working_mpp.resolve":
                    return Message(new
                    {
                        projectId = Project, taskIds = new[] { "T-1", "T-2" }, resourceUids = Array.Empty<int>(),
                        sourceRevision = NewRevision, scheduleRevisionId = matches ? currentSchedule : ScheduleRevision,
                        artifactSha256 = digest,
                    });
                case "dinext_msproject.api.working_mpp.reference":
                    downloaded = true;
                    var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mpp) };
                    result.Content.Headers.ContentType = new("application/octet-stream");
                    return result;
                default:
                    throw new InvalidOperationException(route);
            }
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));
        var conflict = await client.GetDurationConflictAsync(Project, PlanId, BatchId, frozen);
        Assert.Equal(720, conflict.CurrentMinutes);
        var prepared = await client.PrepareDurationConflictMppAsync(Project, PlanId, conflict, Guid.NewGuid(), frozen);
        var status = await client.GetDurationConflictMppStatusAsync(Project, PlanId, prepared);
        if (matches)
        {
            var (source, bytes) = await client.DownloadDurationConflictMppAsync(Project, prepared, status);
            Assert.Equal(currentSchedule, source.ScheduleRevisionId);
            Assert.Equal(mpp, bytes);
        }
        else
        {
            var invalid = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.DownloadDurationConflictMppAsync(Project, prepared, status));
            Assert.Equal("duration_conflict_source_mismatch", invalid.Code);
        }
        Assert.Equal(matches, downloaded);
    }

    private static DurationScheduleChange[] Changes() =>
    [
        new() { TaskId = "T-1", Start = Start, Finish = "2027-03-09T18:00:00", DurationMinutes = 960 },
        new() { TaskId = "T-2", Start = "2027-03-10T11:00:00", Finish = Finish, DurationMinutes = 480 },
    ];

    private static ManagedPlanSnapshot Plan()
    {
        var now = DateTimeOffset.UtcNow;
        return new ManagedPlanSnapshot
        {
            PlanId = PlanId, SiteId = "localhost", UserId = "member@example.test",
            ServerTime = now, ValidFrom = now, ValidUntil = now.AddHours(1),
            CanWriteProject = true, EditableTaskIds = new[] { "T-1", "T-2" },
            Snapshot = new ProjectSnapshot
            {
                SchemaVersion = 1, ProjectId = Project, Revision = BaseRevision,
                Tasks = new[] { new TaskValue { TaskId = "T-1", Title = "Монтаж", Version = "v1" },
                    new TaskValue { TaskId = "T-2", Title = "Проверка", Version = "v2" } },
            },
            EffectiveProfile = new EffectiveProfile
            {
                ProjectId = Project, ProfileId = "published", ProfileVersion = 2, TemplateVersion = 1,
                ProfileHash = BaseRevision, RulesVersion = BaseRevision,
                Profile = new ProfileDefinition
                {
                    SchemaVersion = 1, Template = new ProfileTemplate { Id = "managed-plan", Version = 1 },
                    Mappings = Array.Empty<ProfileMapping>(), AllowDurationChanges = true,
                },
            },
            DurationOptions = new DurationOptions
            {
                ScheduleRevisionId = ScheduleRevision, EditableTaskIds = new[] { "T-1" },
                EditableStartTaskIds = new[] { "T-1", "T-2" }, EditableFinishTaskIds = new[] { "T-1", "T-2" },
            },
        };
    }

    private static HttpResponseMessage Reply(string digest, Guid revision) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            message = new { batchId = BatchId, applied = 1, revision = NewRevision,
                scheduleRevisionId = revision, requestSha256 = digest },
        }), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Message(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { message = payload }), Encoding.UTF8, "application/json"),
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request);
    }
}
