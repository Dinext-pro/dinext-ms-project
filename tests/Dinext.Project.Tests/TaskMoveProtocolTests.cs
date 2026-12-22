using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class TaskMoveProtocolTests
{
    private const string Project = "PROJ-1";
    private static readonly Guid PlanId = Guid.NewGuid();
    private static readonly Guid BatchId = Guid.NewGuid();
    private static readonly Guid ScheduleId = Guid.NewGuid();
    private static readonly string BaseRevision = new('a', 64);
    private static readonly string NewRevision = new('b', 64);

    [Fact]
    public async Task FreezesTheVerifiedMoveAndRecoversItsExactReceipt()
    {
        var nextSchedule = Guid.NewGuid();
        string? frozen = null;
        using var http = new HttpClient(new Handler(async request =>
        {
            var route = request.RequestUri!.AbsolutePath.Split('/').Last();
            if (route == "dinext_msproject.api.managed_move.preview_task_move")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var intent = body.RootElement.GetProperty("intent");
                Assert.Equal(Project, body.RootElement.GetProperty("project_id").GetString());
                Assert.Equal(ScheduleId, intent.GetProperty("scheduleRevisionId").GetGuid());
                Assert.Equal("editor@example.test", intent.GetProperty("userId").GetString());
                Assert.Equal("MOVE", intent.GetProperty("taskId").GetString());
                Assert.Equal("DST", intent.GetProperty("parentTaskId").GetString());
                Assert.Equal("NEXT", intent.GetProperty("beforeTaskId").GetString());
                return Preview();
            }
            if (route == "dinext_msproject.api.managed_move.apply_task_move")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal(frozen, body.RootElement.GetProperty("command").GetString());
            }
            else
            {
                Assert.Equal("dinext_msproject.api.managed.receipt", route);
                Assert.Equal(HttpMethod.Get, request.Method);
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen!))).ToLowerInvariant();
            return Message(new { batchId = BatchId, applied = 1, revision = NewRevision,
                scheduleRevisionId = nextSchedule, requestSha256 = hash });
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var preview = await client.PreviewManagedTaskMoveAsync(Plan(), BatchId, "MOVE", "DST", "NEXT");
        Assert.Equal(new[] { "SRC", "DST", "MOVE", "NEXT" }, preview.Positions.Select(row => row.TaskId));
        frozen = ExchangeClient.PrepareManagedTaskMove(preview, [Summary("DST")]);
        using var command = JsonDocument.Parse(frozen);
        Assert.Equal(BatchId, command.RootElement.GetProperty("intent").GetProperty("batchId").GetGuid());
        Assert.Equal("DST", command.RootElement.GetProperty("summaryChanges")[0].GetProperty("taskId").GetString());
        Assert.Equal(nextSchedule, (await client.ApplyManagedTaskMoveAsync(Project, PlanId, BatchId, frozen)).ScheduleRevisionId);
        Assert.Equal(nextSchedule, (await client.GetManagedTaskMoveReceiptAsync(Project, PlanId, BatchId, frozen))!.ScheduleRevisionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsPreviewThatMovesAForeignTaskOrChangesTheRequestedOrder(bool foreign)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Preview(foreign: foreign, wrongOrder: !foreign))));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.PreviewManagedTaskMoveAsync(Plan(), BatchId, "MOVE", "DST", "NEXT"));

        Assert.Equal("invalid_task_move_preview", error.Code);
    }

    [Fact]
    public async Task RecoversAnExactMoveCommandWithSummaryProgress()
    {
        var nextSchedule = Guid.NewGuid();
        var frozen = "";
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(Preview());
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
            return Task.FromResult(Message(new { batchId = BatchId, applied = 1, revision = NewRevision,
                scheduleRevisionId = nextSchedule, requestSha256 = digest }));
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));
        var preview = await client.PreviewManagedTaskMoveAsync(Plan(), BatchId, "MOVE", "DST", "NEXT");
        var command = JsonNode.Parse(ExchangeClient.PrepareManagedTaskMove(preview, [Summary("DST")]))!.AsObject();
        command["summaryProgress"] = JsonSerializer.SerializeToNode(new[]
        {
            new { taskId = "DST", workMinutes = 480, actualWorkMinutes = 120, percentWorkComplete = 25,
                actualStart = "2027-03-05T09:00:00", actualFinish = (string?)null, milestone = false },
        });
        frozen = command.ToJsonString();

        var receipt = await client.GetManagedTaskMoveReceiptAsync(Project, PlanId, BatchId, frozen);
        Assert.Equal(nextSchedule, receipt!.ScheduleRevisionId);

        command["summaryProgress"]![0]!["actualWorkMinutes"] = 481;
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetManagedTaskMoveReceiptAsync(
            Project, PlanId, BatchId, command.ToJsonString()));
    }

    [Fact]
    public async Task RejectsASummaryOutsideThePreviewAndAReceiptForTheOriginalSchedule()
    {
        string? frozen = null;
        using var http = new HttpClient(new Handler(request => Task.FromResult(request.Method == HttpMethod.Get
            ? Message(new
            {
                batchId = BatchId, applied = 1, revision = NewRevision, scheduleRevisionId = ScheduleId,
                requestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen!))).ToLowerInvariant(),
            }) : Preview())));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var preview = await client.PreviewManagedTaskMoveAsync(Plan(), BatchId, "MOVE", "DST", "NEXT");
        Assert.Throws<ArgumentException>(() => ExchangeClient.PrepareManagedTaskMove(preview, [Summary("MOVE")]));
        frozen = ExchangeClient.PrepareManagedTaskMove(preview, []);
        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetManagedTaskMoveReceiptAsync(Project, PlanId, BatchId, frozen));
        Assert.Equal("task_move_receipt_mismatch", error.Code);
    }

    private static ManagedPlanSnapshot Plan()
    {
        var now = DateTimeOffset.UtcNow;
        return new ManagedPlanSnapshot
        {
            PlanId = PlanId, SiteId = "localhost", UserId = "editor@example.test", CanWriteProject = true,
            ServerTime = now, ValidFrom = now, ValidUntil = now.AddHours(1), EditableTaskIds = ["MOVE"],
            TaskMoveScheduleRevisionId = ScheduleId,
            Snapshot = new ProjectSnapshot
            {
                ProjectId = Project, SchemaVersion = 1, Revision = BaseRevision,
                Tasks = new[] { "SRC", "DST", "MOVE", "NEXT" }.Select(id => new TaskValue
                    { TaskId = id, Title = id, Version = "1" }).ToArray(),
            },
            EffectiveProfile = new EffectiveProfile
            {
                ProjectId = Project, ProfileId = "published", ProfileVersion = 2, TemplateVersion = 1,
                ProfileHash = BaseRevision, RulesVersion = BaseRevision,
                Profile = new ProfileDefinition
                {
                    SchemaVersion = 1, Template = new ProfileTemplate { Id = "managed-plan", Version = 1 },
                    Mappings = [], AllowTaskMove = true,
                },
            },
        };
    }

    private static DurationScheduleChange Summary(string taskId) => new()
    {
        TaskId = taskId, Start = "2027-03-05T09:00:00", Finish = "2027-03-11T11:00:00",
        DurationMinutes = 1560, PercentComplete = 0,
    };

    private static HttpResponseMessage Preview(bool foreign = false, bool wrongOrder = false) => Message(new
    {
        validUntil = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(), previewToken = NewRevision,
        summaryTaskIds = new[] { "DST" },
        positions = new[]
        {
            Position("SRC", null, 1, 1, "1"), Position("DST", null, 2, 1, "2"),
            Position(wrongOrder ? "NEXT" : "MOVE", "DST", 3, 2, "2.1"),
            Position(wrongOrder ? "MOVE" : foreign ? "OTHER" : "NEXT", "DST", 4, 2, "2.2"),
        },
    });

    private static object Position(string taskId, string? parentTaskId, int rowId, int outlineLevel, string wbs) =>
        new { taskId, parentTaskId, rowId, outlineLevel, wbs };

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
