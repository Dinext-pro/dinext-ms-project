using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

public sealed class ExchangeClient
{
    internal const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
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
        _endpoint = new Uri(site.AbsoluteUri.TrimEnd('/') + "/api/method/dinext_msproject.api.v1.");
    }

    public async Task<ProjectSnapshot> GetSnapshotAsync(string projectId, CancellationToken token = default)
    {
        var result = await SendAsync<ProjectSnapshot>(
            HttpMethod.Get, "snapshot?project_id=" + Encode(projectId), null, token).ConfigureAwait(false);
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

    public async Task<BatchReceipt> ApplyAsync(string projectId, TitleBatch batch, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("Project ID is required.", nameof(projectId));
        if (batch is null)
            throw new ArgumentNullException(nameof(batch));
        var body = new Dictionary<string, object> { ["project_id"] = projectId, ["batch"] = batch };
        var result = await SendAsync<BatchReceipt>(HttpMethod.Post, "apply_batch", body, token).ConfigureAwait(false);
        if (result.Applied != batch.Operations.Count)
            throw new ExchangeException(502, "invalid_receipt");
        return CheckReceipt(result, batch.BatchId);
    }

    public async Task<BatchReceipt?> GetReceiptAsync(string projectId, Guid batchId, CancellationToken token = default)
    {
        try
        {
            var result = await SendAsync<BatchReceipt>(HttpMethod.Get,
                "receipt?project_id=" + Encode(projectId) + "&batch_id=" + batchId.ToString("D"), null, token)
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
