using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

public sealed partial class ExchangeClient
{
    internal const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex ProfileDigest = new(@"\A[0-9a-f]{64}\z");
    private static readonly Regex ProfileIdentifier = new(@"\A[a-z0-9][a-z0-9_-]{0,63}\z");
    private static readonly Regex LogicalKey = new(@"\Atask\.[a-zA-Z][a-zA-Z0-9_.]{0,61}\z");
    private static readonly Regex CatalogAlias = new(@"\Acatalog\.[a-zA-Z][a-zA-Z0-9_.]{0,61}\z");
    private static readonly Regex FieldName = new(@"\A[a-zA-Z][a-zA-Z0-9_]{0,63}\z");
    private static readonly Regex ProjectSlot = new(@"\ApjTask(?:Text(?:[1-9]|[12][0-9]|30)|(?:Number|Flag)(?:[1-9]|1[0-9]|20)|Date(?:[1-9]|10))\z");
    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    public ExchangeClient(HttpClient authenticatedClient, Uri site)
    {
        if (site is null || !site.IsAbsoluteUri ||
            (site.Scheme != Uri.UriSchemeHttps && (site.Scheme != Uri.UriSchemeHttp || !site.IsLoopback)) ||
            site.UserInfo.Length != 0 || site.Query.Length != 0 || site.Fragment.Length != 0)
        {
            throw new ArgumentException("Enter an HTTPS site or a loopback HTTP site without credentials or query parameters.",
                nameof(site));
        }
        _http = authenticatedClient ?? throw new ArgumentNullException(nameof(authenticatedClient));
        _endpoint = new Uri(site.AbsoluteUri.TrimEnd('/') + "/api/method/");
    }

    public async Task<ProjectSnapshot> GetSnapshotAsync(string projectId, CancellationToken token = default)
    {
        var result = await SendAsync<ProjectSnapshot>(
            HttpMethod.Get, "v1.snapshot?project_id=" + Encode(projectId), null, token).ConfigureAwait(false);
        return CheckSnapshot(result, projectId);
    }

    public async Task<PlanBinding> BindPlanAsync(string projectId, Guid? planId = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || planId == Guid.Empty)
            throw new ArgumentException("A project and a valid existing plan ID are required.");
        var body = new Dictionary<string, object> { ["project_id"] = projectId };
        if (planId is not null)
            body["plan_id"] = planId.Value;
        var result = await SendAsync<PlanBinding>(HttpMethod.Post, "managed.bind", body, token).ConfigureAwait(false);
        if (result.ProjectId != projectId || result.PlanId == Guid.Empty || (planId is not null && result.PlanId != planId))
            throw new ExchangeException(502, "invalid_plan_binding");
        return result;
    }

    public Task<WorkingMppSource> ResolveWorkingMppAsync(string artifactDigest, CancellationToken token = default) =>
        ResolveWorkingMppAsync(artifactDigest, null, token);

    public async Task<WorkingMppSource> ResolveWorkingMppAsync(string artifactDigest, Guid? releaseId,
        CancellationToken token = default, string? contentSha256 = null)
    {
        RequireArtifactDigest(artifactDigest);
        var query = "working_mpp.resolve?artifact_sha256=" + artifactDigest;
        if (releaseId is { } release)
            query += "&release_id=" + release.ToString("D");
        if (contentSha256 != null)
        {
            RequireArtifactDigest(contentSha256);
            query += "&content_sha256=" + contentSha256;
        }
        var source = await SendAsync<WorkingMppSource>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(source.ProjectId) || source.ScheduleRevisionId == Guid.Empty ||
            !ProfileDigest.IsMatch(source.SourceRevision ?? "") || source.TaskIds is null || source.TaskIds.Count == 0 ||
            source.TaskIds.Any(string.IsNullOrWhiteSpace) ||
            source.TaskIds.Distinct(StringComparer.Ordinal).Count() != source.TaskIds.Count ||
            source.ResourceUids is null || source.ResourceUids.Any(uid => uid <= 0) ||
            source.ResourceUids.Distinct().Count() != source.ResourceUids.Count ||
            !ProfileDigest.IsMatch(source.ArtifactSha256 ?? "") ||
            (source.ContentSha256 != null && !ProfileDigest.IsMatch(source.ContentSha256)) ||
            (releaseId is null && source.ArtifactSha256 != artifactDigest &&
             (contentSha256 is null || source.ContentSha256 != contentSha256)))
        {
            throw new ExchangeException(502, "invalid_working_mpp_source");
        }
        return source;
    }

    public async Task<byte[]> DownloadWorkingMppReferenceAsync(string artifactDigest, CancellationToken token = default)
    {
        RequireArtifactDigest(artifactDigest);
        var uri = new Uri(_endpoint, "dinext_msproject.api.working_mpp.reference?artifact_sha256=" + artifactDigest);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_http.Timeout);
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ExchangeException((int)response.StatusCode, "working_mpp_reference_unavailable");
        if (response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
            throw new ExchangeException(502, "invalid_working_mpp_reference");
        const int maxBytes = 10 * 1024 * 1024;
        using var closeOnTimeout = deadline.Token.Register(response.Dispose);
        using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var content = new MemoryStream();
        var buffer = new byte[65536];
        for (;;)
        {
            var received = await source.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false);
            if (received == 0)
                break;
            if (content.Length + received > maxBytes)
                throw new ExchangeException(502, "invalid_working_mpp_reference");
            content.Write(buffer, 0, received);
        }
        deadline.Token.ThrowIfCancellationRequested();
        var bytes = content.ToArray();
        using var sha = SHA256.Create();
        if (BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() != artifactDigest)
            throw new ExchangeException(502, "invalid_working_mpp_reference");
        return bytes;
    }

    private static void RequireArtifactDigest(string artifactDigest)
    {
        if (!ProfileDigest.IsMatch(artifactDigest ?? ""))
            throw new ArgumentException("The verified MPP SHA-256 is required.", nameof(artifactDigest));
    }

    public Task<ManagedPlanSnapshot> GetManagedSnapshotAsync(string projectId, Guid planId,
        string? profileId = null, CancellationToken token = default) =>
        GetManagedSnapshotAsync(projectId, planId, includeAssignmentOptions: false, profileId, token);

    public async Task<ManagedPlanSnapshot> GetManagedSnapshotAsync(string projectId, Guid planId,
        bool includeAssignmentOptions, string? profileId = null, CancellationToken token = default)
    {
        if (planId == Guid.Empty)
            throw new ArgumentException("Plan ID is required.", nameof(planId));
        var query = "managed.plan_snapshot?project_id=" + Encode(projectId) + "&plan_id=" + planId.ToString("D");
        if (profileId is not null)
            query += "&profile_id=" + Encode(profileId);
        if (includeAssignmentOptions)
            query += "&include_assignment_options=true";
        var result = await SendAsync<ManagedPlanSnapshot>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        return ValidateManagedSnapshot(result, projectId, planId, profileId);
    }

    public static ManagedPlanSnapshot ValidateManagedSnapshot(ManagedPlanSnapshot result, string projectId,
        Guid planId, string? profileId = null)
    {
        if (result is null || planId == Guid.Empty || result.PlanId != planId || string.IsNullOrWhiteSpace(result.SiteId) ||
            string.IsNullOrWhiteSpace(result.UserId) || result.ValidFrom == default ||
            result.ServerTime < result.ValidFrom || result.ServerTime >= result.ValidUntil ||
            result.Snapshot is null || result.EffectiveProfile is null || result.EditableTaskIds is null ||
            (!result.CanWriteProject && result.EditableTaskIds.Count != 0))
        {
            throw new ExchangeException(502, "invalid_managed_snapshot");
        }
        CheckSnapshot(result.Snapshot, projectId);
        CheckProfile(result.EffectiveProfile, projectId, "managed-plan", profileId);
        var visible = new HashSet<string>(result.Snapshot.Tasks.Select(task => task.TaskId), StringComparer.Ordinal);
        if (!ProfileDigest.IsMatch(result.EffectiveProfile.RulesVersion ?? "") ||
            result.Snapshot.Tasks.Any(task => task.Creation is not null && !CatalogSnapshot.ValidValue(task.Creation)) ||
            result.EditableTaskIds.Any(taskId => !visible.Contains(taskId)) ||
            result.EditableTaskIds.Distinct(StringComparer.Ordinal).Count() != result.EditableTaskIds.Count ||
            (result.TaskTypes is { } taskTypes && !ValidTaskTypes(taskTypes, result, visible)) ||
            (result.AssignmentOptions is { } options && !ValidAssignmentOptions(options, result, visible)) ||
            (result.DurationOptions is { } duration && !ValidDurationOptions(duration, result, visible)) ||
            (result.TaskMoveScheduleRevisionId is { } moveRevision &&
                (moveRevision == Guid.Empty || !result.CanWriteProject || !result.EffectiveProfile.Profile.AllowTaskMove)))
        {
            throw new ExchangeException(502, "invalid_managed_snapshot");
        }
        return result;
    }

    private static bool ValidTaskTypes(TaskTypeSnapshot taskTypes, ManagedPlanSnapshot plan, HashSet<string> visible)
    {
        var mappings = plan.EffectiveProfile.Profile.Mappings.Where(mapping => mapping.Source.Field == "type" &&
            mapping.Direction == "both" && mapping.CatalogAlias is not null).ToArray();
        if (mappings.Length != 1 || mappings[0].Target.Field != taskTypes.Field ||
            mappings[0].CatalogAlias != taskTypes.Catalog || taskTypes.Values is null || taskTypes.EditableTaskIds is null ||
            (!plan.CanWriteProject && taskTypes.EditableTaskIds.Count != 0))
        {
            return false;
        }

        var catalog = plan.EffectiveProfile.Catalogs[taskTypes.Catalog];
        var typeIds = new HashSet<string>(catalog.Entries.Select(entry => entry.Id), StringComparer.Ordinal);
        var tasksWithTypeBaseline = new HashSet<string>(taskTypes.Values.Keys, StringComparer.Ordinal);
        return taskTypes.Values.All(entry => visible.Contains(entry.Key) && (entry.Value is null || typeIds.Contains(entry.Value))) &&
            taskTypes.EditableTaskIds.All(tasksWithTypeBaseline.Remove);
    }

    private static ProjectSnapshot CheckSnapshot(ProjectSnapshot result, string projectId)
    {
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
        return CheckProfile(result, projectId, purpose, profileId);
    }

    private static EffectiveProfile CheckProfile(EffectiveProfile result, string projectId, string purpose, string? profileId)
    {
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
        if (((result.Profile.AllowTaskDeletion || result.Profile.AllowTaskCreation || result.Profile.AllowTaskMove ||
            result.Profile.AllowAssignments || result.Profile.AllowDurationChanges) && purpose != "managed-plan") ||
            result.Profile.Mappings is null || result.Profile.Mappings.Count > 256 ||
            result.Profile.Mappings.Any(mapping => !ValidMapping(mapping, purpose)) ||
            result.Profile.Mappings.Select(mapping => mapping.Key).Distinct(StringComparer.Ordinal).Count() !=
                result.Profile.Mappings.Count)
        {
            throw new ExchangeException(502, "invalid_profile");
        }
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in result.Profile.Mappings.Where(mapping => mapping.Transform.ValueKind != JsonValueKind.Undefined))
        {
            var transform = mapping.Transform;
            var alias = mapping.CatalogAlias;
            if (purpose == "contractor-export" || !mapping.Target.Field.StartsWith("pjTaskText", StringComparison.Ordinal) ||
                transform.ValueKind != JsonValueKind.Object || transform.EnumerateObject().Count() != 3 ||
                !transform.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != "lookupByCode" ||
                !transform.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var supported) || supported != 1 || alias is null || !CatalogAlias.IsMatch(alias))
            {
                throw new ExchangeException(409, "profile_transform_unsupported");
            }
            aliases.Add(alias);
        }
        if (result.Catalogs is null || !aliases.SetEquals(result.Catalogs.Keys) ||
            result.Catalogs.Values.Any(catalog => !ValidCatalog(catalog)))
        {
            throw new ExchangeException(502, "invalid_profile_catalogs");
        }
        if (result.Profile.Rules is null || result.Profile.Rules.Count > 256 ||
            (result.RulesVersion != "" && !ProfileDigest.IsMatch(result.RulesVersion ?? "")) ||
            (result.Profile.Rules.Count != 0 && result.RulesVersion == ""))
        {
            throw new ExchangeException(502, "invalid_profile_rules");
        }
        var kinds = result.Profile.Mappings.ToDictionary(mapping => mapping.Key, mapping => ColumnKind(mapping.Target.Field));
        var rules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in result.Profile.Rules)
        {
            var issue = ProfileRuleEvaluator.RuleError(rule, kinds);
            if (issue == "unsupported_rule")
                throw new ExchangeException(409, "profile_rule_unsupported");
            if (issue is not null || !rules.Add(rule.Id))
                throw new ExchangeException(502, "invalid_profile_rules");
        }
        return result;
    }

    private static string ColumnKind(string column)
    {
        if (column.StartsWith("pjTaskText", StringComparison.Ordinal)) return "text";
        if (column.StartsWith("pjTaskNumber", StringComparison.Ordinal)) return "number";
        return column.StartsWith("pjTaskFlag", StringComparison.Ordinal) ? "flag" : "date";
    }

    private static bool ValidCatalog(CatalogSnapshot catalog) =>
        catalog is not null && ProfileDigest.IsMatch(catalog.Version ?? "") &&
        catalog.Entries is not null && catalog.Entries.Count <= 5000 &&
        catalog.Entries.All(entry => entry is not null && CatalogSnapshot.ValidValue(entry.Id) && CatalogSnapshot.ValidValue(entry.Code)) &&
        catalog.Entries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() == catalog.Entries.Count &&
        catalog.Entries.Select(entry => entry.Code).Distinct(StringComparer.Ordinal).Count() == catalog.Entries.Count &&
        catalog.VersionMatchesEntries();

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

    public static string PrepareManagedTitleBatch(ManagedPlanSnapshot plan, TitleBatch batch)
    {
        if (batch is null)
            throw new ArgumentNullException(nameof(batch));
        return PrepareManagedBatch(plan, batch.BatchId, batch.BaseRevision, batch.Operations);
    }

    public static string PrepareManagedTaskBatch(ManagedPlanSnapshot plan, Guid batchId, string baseRevision,
        IReadOnlyList<Dictionary<string, object?>> operations) => PrepareManagedBatch(plan, batchId, baseRevision, operations);

    private static string PrepareManagedBatch<TOperation>(ManagedPlanSnapshot plan, Guid batchId, string baseRevision,
        IReadOnlyList<TOperation> operations)
    {
        if (plan is null)
            throw new ArgumentNullException(nameof(plan));
        var profile = plan.EffectiveProfile;
        if (plan.PlanId == Guid.Empty || string.IsNullOrWhiteSpace(plan.SiteId) || string.IsNullOrWhiteSpace(plan.UserId) ||
            profile is null || !ProfileDigest.IsMatch(profile.RulesVersion) ||
            batchId == Guid.Empty || string.IsNullOrWhiteSpace(baseRevision) ||
            operations.Count is < 1 or > 100)
        {
            throw new ArgumentException("A pinned plan and a non-empty batch are required.");
        }
        return JsonSerializer.Serialize(new
        {
            SchemaVersion,
            BaseRevision = baseRevision,
            BatchId = batchId,
            Operations = operations,
            plan.PlanId,
            plan.SiteId,
            plan.UserId,
            profile.ProfileId,
            profile.ProfileVersion,
            profile.TemplateVersion,
            profile.ProfileHash,
            profile.RulesVersion,
            CatalogVersions = profile.Catalogs.ToDictionary(entry => entry.Key, entry => entry.Value.Version),
        }, Json);
    }

    public async Task<BatchReceipt> ApplyManagedAsync(string projectId, Guid planId, Guid batchId, string frozenBatch,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(projectId) || planId == Guid.Empty || batchId == Guid.Empty)
            throw new ArgumentException("Project, plan and batch IDs are required.");
        using var batch = JsonDocument.Parse(frozenBatch);
        var root = batch.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !HasId(root, "planId", planId) || !HasId(root, "batchId", batchId) ||
            !root.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array ||
            operations.GetArrayLength() is < 1 or > 100)
        {
            throw new ArgumentException("The frozen batch does not match the requested plan and batch.", nameof(frozenBatch));
        }
        var request = new Dictionary<string, string> { ["project_id"] = projectId, ["batch"] = frozenBatch };
        var receipt = await SendAsync<BatchReceipt>(HttpMethod.Post, "managed.apply_batch", request, token)
            .ConfigureAwait(false);
        if (receipt.Applied != operations.GetArrayLength())
            throw new ExchangeException(502, "invalid_receipt");
        return CheckManagedReceipt(receipt, batchId, frozenBatch);
    }

    private static bool HasId(JsonElement value, string name, Guid expected) =>
        value.TryGetProperty(name, out var id) && id.ValueKind == JsonValueKind.String &&
        id.TryGetGuid(out var parsed) && parsed == expected;

    public async Task<BatchReceipt?> GetManagedReceiptAsync(string projectId, Guid planId, Guid batchId, string frozenBatch,
        CancellationToken token = default)
    {
        var receipt = await ReadManagedReceiptAsync(projectId, planId, batchId, token).ConfigureAwait(false);
        return receipt is null ? null : CheckManagedReceipt(receipt, batchId, frozenBatch);
    }

    private Task<BatchReceipt?> ReadManagedReceiptAsync(string projectId, Guid planId, Guid batchId,
        CancellationToken token)
    {
        if (planId == Guid.Empty || batchId == Guid.Empty)
            throw new ArgumentException("Plan and batch IDs are required.");
        var path = "managed.receipt?project_id=" + Encode(projectId) + "&plan_id=" + planId.ToString("D") +
            "&batch_id=" + batchId.ToString("D");
        return ReadReceiptAsync(path, batchId, token);
    }

    public async Task<BatchReceipt?> GetReceiptAsync(string projectId, Guid batchId, CancellationToken token = default)
    {
        var path = "v1.receipt?project_id=" + Encode(projectId) + "&batch_id=" + batchId.ToString("D");
        return await ReadReceiptAsync(path, batchId, token).ConfigureAwait(false);
    }

    private async Task<BatchReceipt?> ReadReceiptAsync(string path, Guid batchId, CancellationToken token)
    {
        try
        {
            var result = await SendJsonAsync<BatchReceipt>(HttpMethod.Get, path, null, token)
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

    private static BatchReceipt CheckManagedReceipt(BatchReceipt result, Guid batchId, string frozenBatch)
    {
        CheckReceipt(result, batchId);
        if (!ProfileDigest.IsMatch(result.RequestSha256 ?? ""))
            throw new ExchangeException(502, "invalid_receipt");
        using var sha256 = SHA256.Create();
        var expected = BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(frozenBatch)))
            .Replace("-", "").ToLowerInvariant();
        if (!StringComparer.Ordinal.Equals(result.RequestSha256, expected))
            throw new ExchangeException(409, "receipt_payload_mismatch");
        return result;
    }

    private Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken token) where T : class =>
        SendJsonAsync<T>(method, path, body is null ? null : JsonSerializer.Serialize(body, Json), token);

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, string? body, CancellationToken token) where T : class
    {
        // .NET Framework trims a final dot in a URI path segment. Build the
        // complete Frappe method name before constructing the request URI.
        using var request = new HttpRequestMessage(method, new Uri(_endpoint, "dinext_msproject.api." + path));
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var statusCode = (int)response.StatusCode;
        var retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response.Headers.RetryAfter?.Date is { } retryDate)
            retryAfter = retryDate - DateTimeOffset.UtcNow;
        if (retryAfter < TimeSpan.Zero)
            retryAfter = TimeSpan.Zero;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var data) &&
                data.ValueKind == JsonValueKind.Object)
            {
                if (data.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    var rejectedWithoutWrite = path == "managed_assignment.apply_assignment" &&
                        data.TryGetProperty("rejectedWithoutWrite", out var rejected) && rejected.ValueKind == JsonValueKind.True;
                    throw new ExchangeException(statusCode, code.GetString()!, retryAfter, hasServerCode: true,
                        rejectedWithoutWrite: rejectedWithoutWrite);
                }
                if (response.IsSuccessStatusCode && data.Deserialize<T>(Json) is { } result)
                    return result;
            }
        }
        catch (JsonException)
        {
            throw new ExchangeException(response.IsSuccessStatusCode ? 502 : statusCode, "invalid_response", retryAfter);
        }
        throw new ExchangeException(response.IsSuccessStatusCode ? 502 : statusCode, "exchange_failed", retryAfter);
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
    public TimeSpan? RetryAfter { get; }
    public bool HasServerCode { get; }
    public bool RejectedWithoutWrite { get; }

    public ExchangeException(int statusCode, string code, TimeSpan? retryAfter = null, bool hasServerCode = false)
        : this(statusCode, code, retryAfter, hasServerCode, rejectedWithoutWrite: false) { }

    internal ExchangeException(int statusCode, string code, TimeSpan? retryAfter, bool hasServerCode, bool rejectedWithoutWrite)
        : base($"Dinext exchange failed ({statusCode}, {code}).")
    {
        StatusCode = statusCode;
        Code = code;
        RetryAfter = retryAfter;
        HasServerCode = hasServerCode;
        RejectedWithoutWrite = rejectedWithoutWrite;
    }
}
