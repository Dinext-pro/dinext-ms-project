using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

public sealed class ExchangeClient
{
    internal const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex ProfileDigest = new(@"\A[0-9a-f]{64}\z");
    private static readonly Regex ProfileIdentifier = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z");
    private static readonly Regex LogicalKey = new(@"\Atask\.[a-zA-Z][a-zA-Z0-9_.]{0,61}\z");
    private static readonly Regex FieldName = new(@"\A[a-zA-Z][a-zA-Z0-9_]{0,63}\z");
    private static readonly Regex ProjectSlot = new(@"\ApjTask(?:Text(?:[1-9]|[12][0-9]|30)|(?:Number|Flag)(?:[1-9]|1[0-9]|20)|Date(?:[1-9]|10))\z");
    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    public ExchangeClient(HttpClient authenticatedClient, Uri site)
    {
        if (site is null || !site.IsAbsoluteUri || site.Scheme != Uri.UriSchemeHttps ||
            site.UserInfo.Length != 0 || site.Query.Length != 0 || site.Fragment.Length != 0)
        {
            throw new ArgumentException("Enter the HTTPS site address without credentials or query parameters.", nameof(site));
        }
        _http = authenticatedClient ?? throw new ArgumentNullException(nameof(authenticatedClient));
        _endpoint = new Uri(site.AbsoluteUri.TrimEnd('/') + "/api/method/dinext_msproject.api.");
    }

    public async Task<ProjectSnapshot> GetSnapshotAsync(string projectId, CancellationToken token = default)
    {
        var result = await SendAsync<ProjectSnapshot>(
            HttpMethod.Get, "v1.snapshot?project_id=" + Encode(projectId), null, token).ConfigureAwait(false);
        if (result.SchemaVersion != SchemaVersion)
            throw new ExchangeException(409, "schema_unsupported");
        if (result.ProjectId != projectId || string.IsNullOrWhiteSpace(result.Revision) || result.Tasks is null ||
            result.Tasks.Any(task => task is null || string.IsNullOrWhiteSpace(task.TaskId) ||
                string.IsNullOrWhiteSpace(task.Version) || task.Title is null) ||
            result.Tasks.Select(task => task.TaskId).Distinct(StringComparer.Ordinal).Count() != result.Tasks.Count)
        {
            throw new ExchangeException(502, "invalid_snapshot");
        }
        return result;
    }

    public async Task<EffectiveProfile> GetEffectiveProfileAsync(string projectId, string purpose,
        string? profileId = null, CancellationToken token = default)
    {
        if (purpose is not ("managed-plan" or "initial-import" or "internal-export" or "contractor-export"))
            throw new ArgumentException("A supported profile purpose is required.", nameof(purpose));
        var query = "profiles.resolve?project_id=" + Encode(projectId) + "&purpose=" + purpose;
        if (profileId is not null)
            query += "&profile_id=" + Encode(profileId);
        var result = await SendAsync<EffectiveProfile>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        if (result.ProjectId != projectId || (profileId is not null && result.ProfileId != profileId) ||
            !ProfileIdentifier.IsMatch(result.ProfileId ?? "") || result.ProfileVersion < 1 ||
            !ProfileDigest.IsMatch(result.ProfileHash ?? "") || result.Profile?.Template?.Id != purpose)
        {
            throw new ExchangeException(502, "invalid_profile");
        }
        if (result.Profile.SchemaVersion != SchemaVersion)
            throw new ExchangeException(409, "profile_schema_unsupported");
        if (result.TemplateVersion != 1 || result.Profile.Template.Version != result.TemplateVersion)
            throw new ExchangeException(409, "profile_template_unsupported");
        if (result.Profile.Mappings is null || result.Profile.Mappings.Count > 256 ||
            result.Profile.Mappings.Any(mapping => !ValidMapping(mapping, purpose)) ||
            result.Profile.Mappings.Select(mapping => mapping.Key).Distinct(StringComparer.Ordinal).Count() !=
                result.Profile.Mappings.Count)
        {
            throw new ExchangeException(502, "invalid_profile");
        }
        if (result.Profile.Mappings.Any(mapping => mapping.Transform.ValueKind != JsonValueKind.Undefined))
            throw new ExchangeException(409, "profile_transform_unsupported");
        return result;
    }

    private static bool ValidMapping(ProfileMapping mapping, string purpose) =>
        mapping is not null && LogicalKey.IsMatch(mapping.Key ?? "") &&
        mapping.Source?.Doctype == "Task" && FieldName.IsMatch(mapping.Source.Field ?? "") &&
        mapping.Target?.Entity == "Task" && ProjectSlot.IsMatch(mapping.Target.Field ?? "") &&
        (purpose switch
        {
            "initial-import" => mapping.Direction == "import",
            "internal-export" or "contractor-export" => mapping.Direction == "export",
            _ => mapping.Direction is "both" or "import" or "export",
        });

    public async Task<BatchReceipt> ApplyAsync(string projectId, TitleBatch batch, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("Project ID is required.", nameof(projectId));
        if (batch is null)
            throw new ArgumentNullException(nameof(batch));
        var body = new Dictionary<string, object> { ["project_id"] = projectId, ["batch"] = batch };
        var result = await SendAsync<BatchReceipt>(HttpMethod.Post, "v1.apply_batch", body, token).ConfigureAwait(false);
        if (result.Applied != batch.Operations.Count)
            throw new ExchangeException(502, "invalid_receipt");
        return CheckReceipt(result, batch.BatchId);
    }

    public async Task<BatchReceipt?> GetReceiptAsync(string projectId, Guid batchId, CancellationToken token = default)
    {
        try
        {
            var result = await SendAsync<BatchReceipt>(HttpMethod.Get,
                "v1.receipt?project_id=" + Encode(projectId) + "&batch_id=" + batchId.ToString("D"), null, token)
                .ConfigureAwait(false);
            return CheckReceipt(result, batchId);
        }
        catch (ExchangeException error) when (error.StatusCode == 404 && error.Code == "receipt_missing")
        {
            return null;
        }
    }

    private static BatchReceipt CheckReceipt(BatchReceipt result, Guid batchId)
    {
        if (result.BatchId != batchId || result.Applied <= 0 || string.IsNullOrWhiteSpace(result.Revision))
            throw new ExchangeException(502, "invalid_receipt");
        return result;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_endpoint.AbsoluteUri + path));
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var statusCode = (int)response.StatusCode;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var data) &&
                data.ValueKind == JsonValueKind.Object)
            {
                if (data.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                    throw new ExchangeException(statusCode, code.GetString()!);
                if (response.IsSuccessStatusCode && data.Deserialize<T>(Json) is { } result)
                    return result;
            }
        }
        catch (JsonException)
        {
            throw new ExchangeException(response.IsSuccessStatusCode ? 502 : statusCode, "invalid_response");
        }
        throw new ExchangeException(response.IsSuccessStatusCode ? 502 : statusCode, "exchange_failed");
    }

    private static string Encode(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Project ID is required.", nameof(value));
        return Uri.EscapeDataString(value);
    }
}

public sealed class ExchangeException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public ExchangeException(int statusCode, string code) : base($"Dinext exchange failed ({statusCode}, {code}).")
    {
        StatusCode = statusCode;
        Code = code;
    }
}
