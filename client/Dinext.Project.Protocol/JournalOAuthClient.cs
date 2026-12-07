using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

/// <summary>Public OAuth client for the native Project journal.</summary>
public sealed class JournalOAuthClient
{
    public const string CallbackAddress = "http://127.0.0.1:57241/dinext-project/oauth";
    private const string ClientId = "dinext-msproject-journal";
    private const string Scope = "ms-project-journal";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Uri LocalSite = new("http://localhost:8000/");
    private static readonly Uri LocalTransport = new("http://127.0.0.1:8000/");
    private readonly Uri _site;
    private readonly HttpClient _http;

    public JournalOAuthClient(HttpClient http, Uri site)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        if (site is null || !site.IsAbsoluteUri || site.UserInfo.Length != 0 ||
            site.Query.Length != 0 || site.Fragment.Length != 0 ||
            (site.Scheme != Uri.UriSchemeHttps && (site.Scheme != Uri.UriSchemeHttp || !site.IsLoopback)))
        {
            throw new ArgumentException("Enter an HTTPS or local Dinext address without credentials or query parameters.",
                nameof(site));
        }
        _site = site;
    }

    public async Task<JournalOAuthAttempt> StartAsync(CancellationToken token = default)
    {
        using var request = Request(HttpMethod.Get, "dinext_msproject.api.journal_oauth.configuration");
        var configuration = (await ReadAsync<Envelope<Configuration>>(request,
            "journal_oauth_unconfigured", token).ConfigureAwait(false)).Message;
        if (configuration is null || configuration.ClientId != ClientId ||
            configuration.RedirectUri != CallbackAddress || configuration.Scope != Scope)
        {
            throw new ExchangeException(502, "journal_oauth_invalid_configuration");
        }

        var verifier = RandomValue();
        var state = RandomValue();
        using var sha = SHA256.Create();
        var challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        var parameters = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = CallbackAddress,
            ["scope"] = Scope,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        };
        var query = string.Join("&", parameters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
        var uri = new Uri(MethodAddress(_site, "frappe.integrations.oauth2.authorize") + "?" + query);
        return new JournalOAuthAttempt(_site, uri, state, verifier);
    }

    public async Task<JournalOAuthTokens> CompleteAsync(JournalOAuthAttempt attempt, Uri callback,
        CancellationToken token = default)
    {
        if (attempt.Site == _site && attempt.IsAccessDenied(callback))
            throw new ExchangeException(403, "journal_oauth_declined");
        if (attempt.Site != _site || !attempt.TryReadCode(callback, out var code))
            throw new ExchangeException(400, "journal_oauth_callback_invalid");
        return await ExchangeAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = CallbackAddress,
            ["code_verifier"] = attempt.Verifier,
        }, null, token).ConfigureAwait(false);
    }

    public Task<JournalOAuthTokens> RefreshAsync(string refreshToken, CancellationToken token = default)
    {
        if (!IsToken(refreshToken))
            throw new ExchangeException(401, "journal_oauth_required");
        return ExchangeAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, refreshToken, token);
    }

    public async Task<JournalOAuthAccount> GetAccountAsync(string accessToken, CancellationToken token = default)
    {
        if (!IsToken(accessToken))
            throw new ExchangeException(401, "journal_oauth_required");
        using var request = Request(HttpMethod.Get, "dinext_msproject.api.journal_oauth.account");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var account = (await ReadAsync<Envelope<JournalOAuthAccount>>(request,
            "journal_oauth_required", token).ConfigureAwait(false)).Message;
        if (account is null || string.IsNullOrWhiteSpace(account.SiteId) ||
            string.IsNullOrWhiteSpace(account.UserId) || account.UserId == "Guest")
        {
            throw new ExchangeException(502, "journal_oauth_invalid_account");
        }
        return account;
    }

    private async Task<JournalOAuthTokens> ExchangeAsync(Dictionary<string, string> form, string? previousRefresh,
        CancellationToken token)
    {
        form["client_id"] = ClientId;
        using var request = Request(HttpMethod.Post, "frappe.integrations.oauth2.get_token");
        request.Content = new FormUrlEncodedContent(form);
        var response = await ReadAsync<TokenResponse>(request, "journal_oauth_required", token).ConfigureAwait(false);
        if (!IsToken(response.AccessToken) || response.ExpiresIn <= 0 ||
            !string.Equals(response.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            (response.RefreshToken is not null && !IsToken(response.RefreshToken)))
        {
            throw new ExchangeException(502, "journal_oauth_invalid_token");
        }
        return new JournalOAuthTokens
        {
            AccessToken = response.AccessToken!,
            RefreshToken = response.RefreshToken ?? previousRefresh,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn),
        };
    }

    private HttpRequestMessage Request(HttpMethod method, string name)
    {
        var local = _site == LocalSite;
        var request = new HttpRequestMessage(method, MethodAddress(local ? LocalTransport : _site, name));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (local)
            request.Headers.Host = _site.Authority;
        return request;
    }

    private async Task<T> ReadAsync<T>(HttpRequestMessage request, string error, CancellationToken token) where T : class
    {
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ExchangeException((int)response.StatusCode, error);
        try
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(body, Json)
                ?? throw new ExchangeException(502, "journal_oauth_invalid_response");
        }
        catch (JsonException)
        {
            throw new ExchangeException(502, "journal_oauth_invalid_response");
        }
    }

    private static string MethodAddress(Uri site, string method) => site.AbsoluteUri.TrimEnd('/') + "/api/method/" + method;
    private static bool IsToken(string? value) => !string.IsNullOrEmpty(value) && value!.All(c => c > ' ' && c <= '~');

    private static string RandomValue()
    {
        using var random = RandomNumberGenerator.Create();
        var bytes = new byte[32];
        random.GetBytes(bytes);
        return Base64Url(bytes);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Envelope<T> where T : class
    {
        public T? Message { get; set; }
    }

    private sealed class Configuration
    {
        public string? ClientId { get; set; }
        public string? RedirectUri { get; set; }
        public string? Scope { get; set; }
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("token_type")] public string? TokenType { get; set; }
    }
}

public sealed class JournalOAuthAttempt
{
    private readonly string _state;
    internal Uri Site { get; }
    internal string Verifier { get; }
    public Uri AuthorizationUri { get; }

    internal JournalOAuthAttempt(Uri site, Uri authorizationUri, string state, string verifier)
    {
        Site = site;
        AuthorizationUri = authorizationUri;
        _state = state;
        Verifier = verifier;
    }

    public bool TryReadCode(Uri callback, out string code)
    {
        code = "";
        var values = ParseCallback(callback);
        if (values is null || values.ContainsKey("error") || !values.TryGetValue("state", out var state) ||
            state != _state || !values.TryGetValue("code", out var value) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        code = value;
        return true;
    }

    internal bool IsAccessDenied(Uri callback)
    {
        // Frappe's consent page uses a denial redirect without state.
        var values = ParseCallback(callback);
        return values is not null && !values.ContainsKey("code") &&
            values.TryGetValue("error", out var error) && error == "access_denied" &&
            (!values.TryGetValue("state", out var state) || state == _state);
    }

    private static Dictionary<string, string>? ParseCallback(Uri callback)
    {
        if (!callback.IsAbsoluteUri || callback.GetLeftPart(UriPartial.Path) != JournalOAuthClient.CallbackAddress ||
            callback.Fragment.Length != 0 || callback.Query.Length > 8192)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in callback.Query.TrimStart('?').Split('&'))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
                return null;
            var key = Uri.UnescapeDataString(pair.Substring(0, separator));
            if (values.ContainsKey(key))
                return null;
            values.Add(key, Uri.UnescapeDataString(pair.Substring(separator + 1).Replace('+', ' ')));
        }
        return values;
    }
}

public sealed class JournalOAuthTokens
{
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}

public sealed class JournalOAuthAccount
{
    public string SiteId { get; set; } = "";
    public string UserId { get; set; } = "";
}
