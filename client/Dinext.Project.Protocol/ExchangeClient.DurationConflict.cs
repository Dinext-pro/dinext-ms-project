using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Dinext.Project.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DurationConflictPreview
{
    public Guid BatchId { get; set; }
    public string TaskId { get; set; } = "";
    public Guid OriginalScheduleRevisionId { get; set; }
    public Guid CurrentScheduleRevisionId { get; set; }
    public string CurrentRevision { get; set; } = "";
    public int LocalMinutes { get; set; }
    public int? CurrentMinutes { get; set; }
    public bool CanUseLocal { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DurationConflictMpp
{
    public string ExportId { get; set; } = "";
    public Guid ScheduleRevisionId { get; set; }
    public string SourceRevision { get; set; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DurationConflictMppStatus
{
    public string State { get; set; } = "";
    public string? ArtifactSha256 { get; set; }
}

public sealed partial class ExchangeClient
{
    public async Task<DurationConflictPreview> GetDurationConflictAsync(string projectId, Guid planId,
        Guid batchId, string frozenCommand, CancellationToken token = default)
    {
        var intent = ReadDurationIntent(projectId, planId, batchId, frozenCommand);
        var body = new Dictionary<string, string> { ["project_id"] = projectId, ["command"] = frozenCommand };
        var preview = await SendAsync<DurationConflictPreview>(HttpMethod.Post, "managed_duration_conflict.preview", body, token)
            .ConfigureAwait(false);
        if (!ValidDurationConflict(preview, intent))
            throw new ExchangeException(502, "invalid_duration_conflict");
        return preview;
    }

    public async Task<DurationConflictMpp> PrepareDurationConflictMppAsync(string projectId, Guid planId,
        DurationConflictPreview preview, Guid requestId, string frozenCommand, CancellationToken token = default)
    {
        if (preview is null || requestId == Guid.Empty)
            throw new ArgumentException("The selected conflict and request ID are required.");
        var intent = ReadDurationIntent(projectId, planId, preview.BatchId, frozenCommand);
        if (!ValidDurationConflict(preview, intent))
            throw new ArgumentException("The conflict does not match the frozen duration change.", nameof(preview));
        var body = new Dictionary<string, string>
        {
            ["project_id"] = projectId, ["command"] = frozenCommand, ["request_id"] = requestId.ToString("D"),
            ["schedule_revision_id"] = preview.CurrentScheduleRevisionId.ToString("D"),
        };
        var result = await SendAsync<DurationConflictMpp>(HttpMethod.Post, "managed_duration_conflict.prepare", body, token)
            .ConfigureAwait(false);
        if (!ValidDurationMpp(result) || result.ScheduleRevisionId != preview.CurrentScheduleRevisionId ||
            result.SourceRevision != preview.CurrentRevision)
            throw new ExchangeException(409, "duration_conflict_source_mismatch");
        return result;
    }

    public async Task<DurationConflictMppStatus> GetDurationConflictMppStatusAsync(string projectId, Guid planId,
        DurationConflictMpp mpp, CancellationToken token = default)
    {
        if (!CatalogSnapshot.ValidValue(projectId) || planId == Guid.Empty || !ValidDurationMpp(mpp))
            throw new ArgumentException("A bound project and verified export request are required.");
        var query = "managed_duration_conflict.status?project_id=" + Encode(projectId) + "&plan_id=" + planId.ToString("D") +
            "&schedule_revision_id=" + mpp.ScheduleRevisionId.ToString("D") + "&source_revision=" + mpp.SourceRevision +
            "&export_id=" + mpp.ExportId;
        var result = await SendAsync<DurationConflictMppStatus>(HttpMethod.Get, query, null, token).ConfigureAwait(false);
        if (result.State is not ("ready" or "pending" or "waiting_project" or "unavailable") ||
            (result.State == "ready" ? !ProfileDigest.IsMatch(result.ArtifactSha256 ?? "") : result.ArtifactSha256 is not null))
            throw new ExchangeException(502, "invalid_duration_conflict_mpp_status");
        return result;
    }

    public async Task<(WorkingMppSource Source, byte[] Content)> DownloadDurationConflictMppAsync(string projectId,
        DurationConflictMpp mpp, DurationConflictMppStatus status, CancellationToken token = default)
    {
        if (!CatalogSnapshot.ValidValue(projectId) || !ValidDurationMpp(mpp) ||
            status?.State != "ready" || !ProfileDigest.IsMatch(status.ArtifactSha256 ?? ""))
            throw new ArgumentException("The current verified MPP is required.");
        var digest = status.ArtifactSha256!;
        var source = await ResolveWorkingMppAsync(digest, token).ConfigureAwait(false);
        if (source.ProjectId != projectId || source.ScheduleRevisionId != mpp.ScheduleRevisionId ||
            source.SourceRevision != mpp.SourceRevision)
            throw new ExchangeException(409, "duration_conflict_source_mismatch");
        var bytes = await DownloadWorkingMppReferenceAsync(digest, token).ConfigureAwait(false);
        return (source, bytes);
    }

    private static bool ValidDurationMpp(DurationConflictMpp? mpp) => mpp is not null &&
        mpp.ScheduleRevisionId != Guid.Empty && ProfileDigest.IsMatch(mpp.ExportId ?? "") &&
        ProfileDigest.IsMatch(mpp.SourceRevision ?? "");

    private static bool ValidDurationConflict(DurationConflictPreview preview, DurationIntent intent) =>
        preview.BatchId == intent.BatchId && preview.TaskId == intent.TaskId &&
        preview.OriginalScheduleRevisionId == intent.ScheduleRevisionId && preview.CurrentScheduleRevisionId != Guid.Empty &&
        ProfileDigest.IsMatch(preview.CurrentRevision ?? "") && preview.LocalMinutes == intent.DurationMinutes &&
        preview.CurrentMinutes is not < 0 && (!preview.CanUseLocal || preview.CurrentMinutes.HasValue);
}
