using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class JournalOAuthTests
{
    private static readonly Uri Site = new("https://dinext.example/");
    private const string Callback = "http://127.0.0.1:57241/dinext-project/oauth";
    private const string Configuration = """
        {"message":{
          "clientId":"dinext-msproject-journal",
          "redirectUri":"http://127.0.0.1:57241/dinext-project/oauth",
          "scope":"ms-project-journal"
        }}
        """;

    [Fact]
    public async Task BrowserLoginExchangesTheCodeWithItsVerifierAndChecksThePersonalAccount()
    {
        string? verifier = null;
        using var handler = new Server(
            _ => Task.FromResult(Configuration),
            async request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/api/method/frappe.integrations.oauth2.get_token", request.RequestUri!.AbsolutePath);
                var form = Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("authorization_code", form["grant_type"]);
                Assert.Equal("code+one", form["code"]);
                Assert.Equal(Callback, form["redirect_uri"]);
                Assert.False(form.ContainsKey("client_secret"));
                verifier = form["code_verifier"];
                return """{"access_token":"personal-bearer","refresh_token":"refresh","expires_in":600,"token_type":"Bearer"}""";
            },
            request =>
            {
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal("personal-bearer", request.Headers.Authorization.Parameter);
                return Task.FromResult("""{"message":{"siteId":"dinext.example","userId":"manager@example.test"}}""");
            });
        using var http = new HttpClient(handler);
        var client = new JournalOAuthClient(http, Site);

        var start = await client.StartAsync();
        var query = Parse(start.AuthorizationUri.Query);
        Assert.Equal("https://dinext.example/api/method/frappe.integrations.oauth2.authorize",
            start.AuthorizationUri.GetLeftPart(UriPartial.Path));
        Assert.Equal("dinext-msproject-journal", query["client_id"]);
        Assert.Equal("ms-project-journal", query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(Callback, query["redirect_uri"]);
        Assert.NotEqual(query["state"], query["code_challenge"]);

        var tokens = await client.CompleteAsync(start, new Uri(Callback + "?code=code%2Bone&state=" + query["state"]));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier!)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(query["code_challenge"], challenge);
        Assert.Equal("refresh", tokens.RefreshToken);
        Assert.True(tokens.ExpiresAtUtc > DateTimeOffset.UtcNow);
        var account = await client.GetAccountAsync(tokens.AccessToken);
        Assert.Equal("dinext.example", account.SiteId);
        Assert.Equal("manager@example.test", account.UserId);
    }

    [Fact]
    public async Task WrongStateAndDuplicateParametersNeverReachTheTokenEndpoint()
    {
        using var handler = new Server(_ => Configuration);
        using var http = new HttpClient(handler);
        var client = new JournalOAuthClient(http, Site);
        var start = await client.StartAsync();
        var state = Parse(start.AuthorizationUri.Query)["state"];

        foreach (var candidate in new[] {
            Callback + "?code=code&state=other",
            Callback + "?code=code&state=" + state + "&state=other",
            Callback.Replace("57241", "57242") + "?code=code&state=" + state
        })
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() => client.CompleteAsync(start, new Uri(candidate)));
            Assert.Equal("journal_oauth_callback_invalid", error.Code);
        }
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RejectsAnUnexpectedCallbackAddressInSiteConfiguration()
    {
        using var handler = new Server(_ => Configuration.Replace("127.0.0.1", "collector.example"));
        using var http = new HttpClient(handler);
        var client = new JournalOAuthClient(http, Site);

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.StartAsync());
        Assert.Equal("journal_oauth_invalid_configuration", error.Code);
    }

    [Fact]
    public async Task RefreshUsesTheSamePublicClientAndReturnsTheRotatedCredential()
    {
        using var handler = new Server(async request =>
        {
            var form = Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("refresh_token", form["grant_type"]);
            Assert.Equal("dinext-msproject-journal", form["client_id"]);
            Assert.Equal("previous-refresh", form["refresh_token"]);
            Assert.False(form.ContainsKey("client_secret"));
            return """{"access_token":"next-bearer","refresh_token":"next-refresh","expires_in":900,"token_type":"Bearer"}""";
        });
        using var http = new HttpClient(handler);
        var client = new JournalOAuthClient(http, Site);

        var tokens = await client.RefreshAsync("previous-refresh");
        Assert.Equal("next-bearer", tokens.AccessToken);
        Assert.Equal("next-refresh", tokens.RefreshToken);
    }

    [Fact]
    public async Task LoopbackIgnoresAnInvalidCallbackAndAcceptsTheMatchingBrowserReturn()
    {
        using var handler = new Server(_ => Configuration);
        using var site = new HttpClient(handler);
        var start = await new JournalOAuthClient(site, Site).StartAsync();
        using var callback = new JournalOAuthLoopback(start);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiving = callback.ReceiveAsync(deadline.Token);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });

        using var rejected = await browser.GetAsync(Callback + "?code=foreign&state=other", deadline.Token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.False(receiving.IsCompleted);

        var state = Parse(start.AuthorizationUri.Query)["state"];
        var returnUri = new Uri(Callback + "?code=personal-code&state=" + state);
        using var accepted = await browser.GetAsync(returnUri, deadline.Token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(returnUri, await receiving);
    }

    [Fact]
    public async Task FrappeConsentDenialFinishesBrowserWaitWithoutExchangingAToken()
    {
        using var handler = new Server(_ => Configuration);
        using var site = new HttpClient(handler);
        var client = new JournalOAuthClient(site, Site);
        var start = await client.StartAsync();
        using var callback = new JournalOAuthLoopback(start);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var receiving = callback.ReceiveAsync(deadline.Token);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });

        using var declined = await browser.GetAsync(Callback + "?error=access_denied", deadline.Token);
        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        var returnUri = await receiving;
        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.CompleteAsync(start, returnUri));
        Assert.Equal("journal_oauth_declined", error.Code);
        Assert.Equal(1, handler.RequestCount);
    }

    private static Dictionary<string, string> Parse(string data) => data.TrimStart('?').Split('&')
        .Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));

    private sealed class Server : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, Task<string>>> responses;
        public int RequestCount { get; private set; }

        public Server(params Func<HttpRequestMessage, string>[] replies)
            : this(replies.Select(reply => new Func<HttpRequestMessage, Task<string>>(r => Task.FromResult(reply(r))))) { }

        public Server(params Func<HttpRequestMessage, Task<string>>[] replies)
            : this(replies.AsEnumerable()) { }

        private Server(IEnumerable<Func<HttpRequestMessage, Task<string>>> replies) => responses = new(replies);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            RequestCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(await responses.Dequeue()(request), Encoding.UTF8, "application/json")
            };
        }
    }
}
