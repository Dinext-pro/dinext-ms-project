using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class WorkingMppProtocolTests
{
    private static readonly string ArtifactDigest = new('a', 64);
    private static readonly string SourceRevision = new('b', 64);
    private static readonly Guid ScheduleRevision = Guid.Parse("07af7bd6-6bc7-4dec-b23d-303a327a31cb");

    [Fact]
    public async Task ResolvesVerifiedFileWithItsOriginalExportOrder()
    {
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/method/dinext_msproject.api.working_mpp.resolve", request.RequestUri!.AbsolutePath);
            Assert.Equal("?artifact_sha256=" + ArtifactDigest, request.RequestUri.Query);
            return Reply("""["T-2","T-1"]""");
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var result = await client.ResolveWorkingMppAsync(ArtifactDigest);

        Assert.Equal("PROJ-1", result.ProjectId);
        Assert.Equal(ScheduleRevision, result.ScheduleRevisionId);
        Assert.Equal(SourceRevision, result.SourceRevision);
        Assert.Equal(new[] { "T-2", "T-1" }, result.TaskIds);
        Assert.Equal(new[] { 8, 12 }, result.ResourceUids);
        Assert.Equal(ArtifactDigest, result.ArtifactSha256);
    }

    [Theory]
    [InlineData("""["T-1","T-1"]""")]
    [InlineData("""[""]""")]
    [InlineData("[]")]
    public async Task RejectsIncompleteOrAmbiguousTaskMappings(string mapping)
    {
        using var http = new HttpClient(new ResponseHandler(_ => Reply(mapping)));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.ResolveWorkingMppAsync(ArtifactDigest));

        Assert.Equal("invalid_working_mpp_source", error.Code);
    }

    [Fact]
    public async Task LooksUpAnIssuedReferenceWhenOpeningProjectChangesTheRawHash()
    {
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            Assert.Equal("?artifact_sha256=" + ArtifactDigest + "&release_id=" + ScheduleRevision.ToString("D"),
                request.RequestUri!.Query);
            return Reply("""["Task"]""", digest: SourceRevision);
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var source = await client.ResolveWorkingMppAsync(ArtifactDigest, ScheduleRevision);

        Assert.Equal(SourceRevision, source.ArtifactSha256);
    }

    [Fact]
    public async Task UsesVerifiedContentToRecognizeAnUnchangedRenamedDownload()
    {
        var contentDigest = new string('c', 64);
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            Assert.Equal("?artifact_sha256=" + ArtifactDigest + "&content_sha256=" + contentDigest, request.RequestUri!.Query);
            return Reply("""["Task"]""", digest: SourceRevision, contentDigest: contentDigest);
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var source = await client.ResolveWorkingMppAsync(ArtifactDigest, releaseId: null, contentSha256: contentDigest);

        Assert.Equal(SourceRevision, source.ArtifactSha256);
        Assert.Equal(contentDigest, source.ContentSha256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcceptsOnlyTheVerifiedBytesAsAReference(bool verified)
    {
        byte[] content = [9, 13, 17];
        var digest = verified ? Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant() : ArtifactDigest;
        using var http = new HttpClient(new ResponseHandler(request =>
        {
            Assert.Equal("/api/method/dinext_msproject.api.working_mpp.reference", request.RequestUri!.AbsolutePath);
            Assert.Equal("?artifact_sha256=" + digest, request.RequestUri.Query);
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return reply;
        }));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        if (verified)
            Assert.Equal(content, await client.DownloadWorkingMppReferenceAsync(digest));
        else
            Assert.Equal("invalid_working_mpp_reference", (await Assert.ThrowsAsync<ExchangeException>(
                () => client.DownloadWorkingMppReferenceAsync(digest))).Code);
    }

    [Fact]
    public async Task AReferenceCannotKeepProjectWaitingAfterTheResponseHeaders()
    {
        using var http = new HttpClient(new ResponseHandler(_ =>
        {
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new WaitingBody()) };
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return reply;
        })) { Timeout = TimeSpan.FromMilliseconds(150) };
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.DownloadWorkingMppReferenceAsync(ArtifactDigest).WaitAsync(TimeSpan.FromSeconds(4)));
    }

    private static HttpResponseMessage Reply(string mapping, string? digest = null, string? contentDigest = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""
            {"message":{"projectId":"PROJ-1","scheduleRevisionId":"{{ScheduleRevision:D}}",
              "sourceRevision":"{{SourceRevision}}","taskIds":{{mapping}},"resourceUids":[8,12],
              "artifactSha256":"{{digest ?? ArtifactDigest}}","contentSha256":{{System.Text.Json.JsonSerializer.Serialize(contentDigest)}}
            } }
            """, Encoding.UTF8, "application/json")
    };

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }

    private sealed class WaitingBody : MemoryStream
    {
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
