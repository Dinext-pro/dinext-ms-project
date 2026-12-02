using System.Net;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class ExchangeClientTests
{
    [Fact]
    public async Task SnapshotPreservesCyrillicAndEncodesProjectIdentifier()
    {
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"schemaVersion":1,"projectId":"P / 001","revision":"revision-17","tasks":[
              {"taskId":"T-1","title":"Монтаж","version":"v1"}
            ]}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var snapshot = await client.GetSnapshotAsync("P / 001");

        Assert.Equal("Монтаж", Assert.Single(snapshot.Tasks).Title);
        Assert.Equal("revision-17", snapshot.Revision);
        Assert.Equal("?project_id=P%20%2F%20001", handler.Uri?.Query);
    }

    [Fact]
    public async Task UnknownSnapshotVersionFailsBeforeUse()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK,
            """{"message":{"schemaVersion":2,"projectId":"P-1","revision":"A","tasks":[]}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("schema_unsupported", error.Code);
    }

    [Fact]
    public async Task MismatchedSnapshotProjectIsRejected()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK,
            """{"message":{"schemaVersion":1,"projectId":"P-2","revision":"A","tasks":[]}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("invalid_snapshot", error.Code);
    }

    [Fact]
    public async Task ApplyUsesVersionsAndOriginalIdsAndReturnsServerReceipt()
    {
        var batchId = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var operationId = Guid.Parse("00000000-0000-0000-0000-000000000005");
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"batchId":"00000000-0000-0000-0000-000000000003","revision":"r2","applied":1}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var receipt = await client.ApplyAsync("P-1",
            new TitleBatch(batchId, "r1", new[] { new RenameTask(operationId, "T-1", "v3", "Монтаж") }));

        Assert.Equal(HttpMethod.Post, handler.Method);
        using var request = JsonDocument.Parse(handler.Body!);
        var payload = request.RootElement.GetProperty("batch");
        Assert.Equal(batchId, payload.GetProperty("batchId").GetGuid());
        Assert.Equal("r1", payload.GetProperty("baseRevision").GetString());
        var edit = payload.GetProperty("operations")[0];
        Assert.Equal(operationId, edit.GetProperty("opId").GetGuid());
        Assert.Equal("v3", edit.GetProperty("expectedVersion").GetString());
        Assert.Equal("Монтаж", edit.GetProperty("title").GetString());
        Assert.Equal("r2", receipt.Revision);
    }

    [Fact]
    public async Task ConflictIsNotInterpretedAsAnEmptySuccessfulSnapshot()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.Conflict,
            """{"message":{"code":"stale_revision"}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("stale_revision", error.Code);
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task ReceiptIsMissingOnlyForTheExplicitApiResponse()
    {
        var output = "{\"message\":{\"code\":\"receipt_missing\"}}";
        var batchId = Guid.NewGuid();
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.NotFound, output)));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        Assert.Null(await client.GetReceiptAsync("P-1", batchId));
        output = "<h1>Wrong server</h1>";
        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetReceiptAsync("P-1", batchId));
        Assert.Equal(404, error.StatusCode);
    }

    [Theory]
    [InlineData("http://dinext.example/")]
    [InlineData("https://person:token@dinext.example/")]
    [InlineData("https://dinext.example/?secret=value")]
    public void ConnectionRequiresHttpsAndDoesNotAcceptSecretsInTheUrl(string uri)
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new ExchangeClient(http, new Uri(uri)));
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            return send(request);
        }
    }
}
