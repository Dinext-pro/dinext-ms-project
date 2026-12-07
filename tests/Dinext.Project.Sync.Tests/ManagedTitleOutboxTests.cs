using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Xunit;

namespace Dinext.Project.Sync.Tests;

public sealed class ManagedTitleOutboxTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T10:00:00Z");
    private static readonly Uri Site = new("http://localhost:8000/");
    private static readonly Guid PlanId = Guid.Parse("08a050ab-99db-442a-8014-298457465d5a");
    private static readonly PlanScope Scope = new("localhost", "manager@example.test", "P / 1", PlanId.ToString("D"));
    private static readonly string RulesVersion = new('a', 64);
    private static readonly ProfileStamp Profile = new("operations", 2, 1, new string('b', 64));
    private readonly string _folder = Directory.CreateTempSubdirectory("dinext-managed-outbox-").FullName;
    private readonly Guid _sessionId = Guid.NewGuid();
    private ScopedJournal Journal => new(Path.Combine(_folder, "journal.sqlite"), Scope);

    [Fact]
    public async Task FindsTheCommittedReceiptAfterTimeoutAndKeepsNewerEditsUntilLocalApplication()
    {
        var batch = Freeze();
        var transport = new Transport(Missing, () => throw new TaskCanceledException("Response timed out."),
            () => Accepted(batch));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, Site);

        var first = await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync();
        Assert.Equal(ManagedTitleDeliveryStatus.Deferred, first.Status);
        Assert.Equal(BatchState.Pending, Journal.ReadBatch(batch.BatchId)?.State);
        var newer = Save(Journal, "T-2", "Another local edit", "after-1", "after-2");

        var resumed = new ManagedTitleOutbox(Journal, client, Authorization());
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await resumed.SendAsync()).Status);
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await resumed.SendAsync()).Status);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post, HttpMethod.Get], transport.Requests.Select(request => request.Method));
        var stored = Assert.IsType<FrozenBatch>(Journal.ReadOpenBatch());
        Assert.Equal(BatchState.ReceiptStored, stored.State);
        using var receipt = JsonDocument.Parse(stored.ReceiptJson!);
        Assert.Equal(batch.BatchId, receipt.RootElement.GetProperty("batchId").GetGuid());
        Assert.Equal("revision-2", receipt.RootElement.GetProperty("revision").GetString());
        Assert.Equal([EditState.Queued, EditState.Saved], Journal.ReadEdits().Select(edit => edit.State));

        Journal.ConfirmReceiptApplied(batch.BatchId);
        Assert.Equal(ManagedTitleDeliveryStatus.NoBatch, (await resumed.SendAsync()).Status);
        Assert.Equal([EditState.Acknowledged, EditState.Saved], Journal.ReadEdits().Select(edit => edit.State));
        Assert.Equal(newer, Journal.ReadEdits()[1].Change.OpId);
    }

    [Fact]
    public async Task ResendsTheSameFrozenBytesOnlyAfterExplicitReceiptMissing()
    {
        var batch = Freeze();
        var transport = new Transport(Missing, () => throw new HttpRequestException("Connection lost."),
            Missing, () => Accepted(batch));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, Site);

        Assert.Equal(ManagedTitleDeliveryStatus.Deferred,
            (await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync()).Status);
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored,
            (await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync()).Status);

        Assert.Equal([HttpMethod.Get, HttpMethod.Post, HttpMethod.Get, HttpMethod.Post],
            transport.Requests.Select(request => request.Method));
        var lookups = transport.Requests.Where(request => request.Method == HttpMethod.Get);
        Assert.All(lookups, lookup => Assert.Equal($"?project_id=P%20%2F%201&plan_id={PlanId:D}&batch_id={batch.BatchId:D}", lookup.Uri.Query));
        var requests = transport.Requests.Where(request => request.Method == HttpMethod.Post).ToArray();
        Assert.Equal(requests[0].Body, requests[1].Body);
        using var posted = JsonDocument.Parse(requests[1].Body!);
        Assert.Equal(batch.RequestJson, posted.RootElement.GetProperty("batch").GetString());
    }

    [Theory]
    [InlineData(401, "authentication_required", ManagedTitleDeliveryStatus.AuthenticationRequired)]
    [InlineData(403, "forbidden", ManagedTitleDeliveryStatus.AccessDenied)]
    [InlineData(429, "rate_limited", ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(503, "stale_revision", ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(409, "stale_revision", ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(409, "stale_task", ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(404, null, ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(409, null, ManagedTitleDeliveryStatus.Deferred)]
    [InlineData(200, "exchange_failed", ManagedTitleDeliveryStatus.Deferred)]
    public async Task LookupFailurePreservesTheQueueAndNeverTriggersPost(int status, string? code,
        ManagedTitleDeliveryStatus expected)
    {
        var batch = Freeze();
        var transport = new Transport(() =>
        {
            var response = code is null ? Reply(status, "<h1>Gateway response</h1>") : Error(status, code);
            if (status == 429)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(75));
            return response;
        });
        using var http = new HttpClient(transport);
        var sender = new ManagedTitleOutbox(Journal, new ExchangeClient(http, Site), Authorization());

        var outcome = await sender.SendAsync();

        Assert.Equal(expected, outcome.Status);
        Assert.Equal(batch.BatchId, outcome.BatchId);
        Assert.Equal(status == 429 ? TimeSpan.FromSeconds(75) : (TimeSpan?)null, outcome.RetryAfter);
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
        Assert.Equal(BatchState.Pending, Journal.ReadOpenBatch()?.State);
        Assert.Equal(batch.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        Assert.Equal(EditState.Queued, Assert.Single(Journal.ReadEdits()).State);
    }

    [Theory]
    [InlineData(409, "stale_revision")]
    [InlineData(422, "profile_rule_blocked")]
    [InlineData(404, "profile_not_available")]
    public async Task DefinitiveBusinessErrorIsStoredOnceAcrossRestart(int status, string code)
    {
        var batch = Freeze();
        var transport = new Transport(Missing, () => Error(status, code));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, Site);

        var failed = await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync();
        var afterRestart = await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync();

        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, failed.Status);
        Assert.Equal(ManagedTitleDeliveryStatus.Conflict, afterRestart.Status);
        Assert.Equal(code, afterRestart.Code);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post], transport.Requests.Select(request => request.Method));
        Assert.Equal(BatchState.Conflict, Journal.ReadOpenBatch()?.State);
        Assert.Equal(batch.RequestJson, Journal.ReadOpenBatch()?.RequestJson);
        Assert.Equal(EditState.Queued, Assert.Single(Journal.ReadEdits()).State);
    }

    [Fact]
    public async Task CallerCancellationDuringApplyKeepsTheUncertainOutcomeRecoverable()
    {
        var batch = Freeze();
        using var cancellation = new CancellationTokenSource();
        var transport = new Transport(Missing, () =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }, () => Accepted(batch));
        using var http = new HttpClient(transport);
        var sender = new ManagedTitleOutbox(Journal, new ExchangeClient(http, Site), Authorization());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(cancellation.Token));
        Assert.Equal(BatchState.Pending, Journal.ReadOpenBatch()?.State);
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, (await sender.SendAsync()).Status);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post, HttpMethod.Get], transport.Requests.Select(request => request.Method));
    }

    [Fact]
    public async Task WrongReceiptCountLeavesLocalEditsQueuedAndSkipsPost()
    {
        var batch = Freeze();
        var transport = new Transport(() => Accepted(batch, applied: 2));
        using var http = new HttpClient(transport);
        var sender = new ManagedTitleOutbox(Journal, new ExchangeClient(http, Site), Authorization());

        var outcome = await sender.SendAsync();

        Assert.Equal(ManagedTitleDeliveryStatus.Deferred, outcome.Status);
        Assert.Equal("invalid_receipt", outcome.Code);
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
        Assert.Null(Journal.ReadOpenBatch()?.ReceiptJson);
        Assert.Equal(BatchState.Pending, Journal.ReadOpenBatch()?.State);
    }

    [Fact]
    public async Task AuthenticationFailureDuringApplyPreservesThePackageForTheSameUser()
    {
        var batch = Freeze();
        var transport = new Transport(Missing, () => Error(401, "authentication_required"),
            Missing, () => Accepted(batch));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, Site);

        var first = await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync();
        Assert.Equal(ManagedTitleDeliveryStatus.AuthenticationRequired, first.Status);
        Assert.Equal(BatchState.Pending, Journal.ReadOpenBatch()?.State);
        Assert.Equal(batch.RequestJson, Journal.ReadOpenBatch()?.RequestJson);

        var resumed = await new ManagedTitleOutbox(Journal, client, Authorization()).SendAsync();
        Assert.Equal(ManagedTitleDeliveryStatus.ReceiptStored, resumed.Status);
        Assert.Equal(transport.Requests[1].Body, transport.Requests[3].Body);
    }

    [Fact]
    public async Task AnotherAccountOrFrozenPayloadScopeCannotSendTheOriginalEdits()
    {
        var batch = Freeze(payloadUser: "other@example.test");
        var transport = new Transport();
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, Site);
        var other = Authorization();
        other.UserId = "other@example.test";

        var wrongAccount = Assert.Throws<JournalException>(() => new ManagedTitleOutbox(Journal, client, other));
        Assert.Equal("managed_outbox_scope_mismatch", wrongAccount.Code);
        var wrongPayload = await Assert.ThrowsAsync<JournalException>(() => new ManagedTitleOutbox(
            Journal, client, Authorization()).SendAsync());
        Assert.Equal("managed_batch_scope_mismatch", wrongPayload.Code);
        Assert.Empty(transport.Requests);
        Assert.Equal(BatchState.Pending, Journal.ReadBatch(batch.BatchId)?.State);
    }

    private FrozenBatch Freeze(string? payloadUser = null)
    {
        var journal = Journal;
        journal.Initialize(new PlanCheckpoint(Guid.NewGuid(), "before"));
        journal.StoreSnapshot(new OfflineSnapshot(Scope, 1, "revision-1", RulesVersion, Profile, Now,
            Now.AddHours(1), true, ["task.title"], new Dictionary<string, string>()));
        const string title = "Монтаж № 2";
        var operationId = Save(journal, "T-1", title, "before", "after-1");
        var batchId = Guid.NewGuid();
        var authorized = Authorization();
        authorized.UserId = payloadUser ?? authorized.UserId;
        var request = ExchangeClient.PrepareManagedTitleBatch(authorized,
            new TitleBatch(batchId, "revision-1", [new RenameTask(operationId, "T-1", "v1", title)])).Insert(1, "\n  ");
        return journal.FreezeBatch(batchId, [operationId], request, Now);
    }

    private Guid Save(ScopedJournal journal, string task, string title, string before, string after)
    {
        var operationId = Guid.NewGuid();
        var edit = new LocalChange(operationId, "Task", task, "v1",
            [new FieldChange("task.title", "\"Previous\"", JsonSerializer.Serialize(title))]);
        journal.Prepare(_sessionId, edit, before, after, Now);
        journal.MarkApplied(_sessionId, edit.OpId, after);
        journal.CompleteSave(_sessionId, journal.BeginSave(_sessionId, after));
        return operationId;
    }

    private static ManagedPlanSnapshot Authorization() => new()
    {
        PlanId = PlanId, SiteId = Scope.Site, UserId = Scope.User, CanWriteProject = true,
        Snapshot = new ProjectSnapshot { ProjectId = Scope.ProjectId, Revision = "revision-1" },
        EffectiveProfile = new EffectiveProfile
        {
            ProfileId = Profile.ProfileId, ProfileVersion = Profile.ProfileVersion, TemplateVersion = Profile.TemplateVersion,
            ProfileHash = Profile.ProfileHash, RulesVersion = RulesVersion,
        },
    };

    private static HttpResponseMessage Missing() => Error(404, "receipt_missing");

    private static HttpResponseMessage Accepted(FrozenBatch batch, int applied = 1)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(batch.RequestJson))).ToLowerInvariant();
        return Reply(200, $$"""
            {"message":{"batchId":"{{batch.BatchId:D}}","revision":"revision-2","applied":{{applied}},"requestSha256":"{{hash}}" } }
            """);
    }

    private static HttpResponseMessage Error(int status, string code) => Reply(status,
        $$"""{"message":{"code":"{{code}}"} }""");

    private static HttpResponseMessage Reply(int status, string content) => new((HttpStatusCode)status)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json"),
    };

    private sealed record Request(HttpMethod Method, Uri Uri, string? Body);

    private sealed class Transport(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new(responses);
        public List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            Requests.Add(new Request(request.Method, request.RequestUri!, body));
            return _responses.Dequeue()();
        }
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
