using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace Dinext.Project.Sync;

public sealed class PlanScope
{
    public string Site { get; }
    public string User { get; }
    public string ProjectId { get; }
    public string PlanId { get; }

    public PlanScope(string site, string user, string projectId, string planId)
    {
        Site = JournalValue.Required(site, nameof(site));
        User = JournalValue.Required(user, nameof(user));
        ProjectId = JournalValue.Required(projectId, nameof(projectId));
        PlanId = JournalValue.Required(planId, nameof(planId));
    }

    internal string Key => JsonSerializer.Serialize(new[] { Site, User, ProjectId, PlanId });
}

public sealed class ProfileStamp
{
    public string ProfileId { get; }
    public int ProfileVersion { get; }
    public int TemplateVersion { get; }
    public string ProfileHash { get; }

    public ProfileStamp(string profileId, int profileVersion, int templateVersion, string profileHash)
    {
        if (profileVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(profileVersion));
        if (templateVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(templateVersion));

        ProfileId = JournalValue.Required(profileId, nameof(profileId));
        ProfileVersion = profileVersion;
        TemplateVersion = templateVersion;
        ProfileHash = JournalValue.Required(profileHash, nameof(profileHash));
    }

    internal bool Matches(ProfileStamp other) =>
        ProfileId == other.ProfileId && ProfileVersion == other.ProfileVersion &&
        TemplateVersion == other.TemplateVersion && ProfileHash == other.ProfileHash;
}

public sealed class OfflineSnapshot
{
    internal const string TaskTypeField = "task.type";

    public PlanScope Scope { get; }
    public int SchemaVersion { get; }
    public string Revision { get; }
    public string RulesVersion { get; }
    public ProfileStamp Profile { get; }
    public DateTimeOffset ValidFrom { get; }
    public DateTimeOffset ValidUntil { get; }
    public bool Complete { get; }
    public IReadOnlyList<string> EditableFields { get; }
    public IReadOnlyDictionary<string, string> CatalogVersions { get; }
    public IReadOnlyList<string>? EditableTaskIds { get; }
    public IReadOnlyList<string>? EditableTaskTypeIds { get; }

    public OfflineSnapshot(PlanScope scope, int schemaVersion, string revision, string rulesVersion, ProfileStamp profile,
        DateTimeOffset validFrom, DateTimeOffset validUntil, bool complete, IReadOnlyList<string> editableFields,
        IReadOnlyDictionary<string, string> catalogVersions, IReadOnlyList<string>? editableTaskIds = null,
        IReadOnlyList<string>? editableTaskTypeIds = null)
    {
        if (validFrom >= validUntil)
            throw new ArgumentOutOfRangeException(nameof(validUntil));

        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        SchemaVersion = schemaVersion;
        Revision = JournalValue.Required(revision, nameof(revision));
        RulesVersion = JournalValue.Required(rulesVersion, nameof(rulesVersion));
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        ValidFrom = validFrom;
        ValidUntil = validUntil;
        Complete = complete;
        EditableFields = Array.AsReadOnly(editableFields.ToArray());
        CatalogVersions = new ReadOnlyDictionary<string, string>(
            catalogVersions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        EditableTaskIds = editableTaskIds is null ? null : Array.AsReadOnly(editableTaskIds.ToArray());
        EditableTaskTypeIds = editableTaskTypeIds is null ? null : Array.AsReadOnly(editableTaskTypeIds.ToArray());
    }

    internal IReadOnlyList<string>? TaskGrantsFor(string field) =>
        field == TaskTypeField ? EditableTaskTypeIds ?? Array.Empty<string>() : EditableTaskIds;

    internal bool SamePolicy(OfflineSnapshot other) =>
        Profile.Matches(other.Profile) && RulesVersion == other.RulesVersion &&
        CatalogVersions.Count == other.CatalogVersions.Count &&
        CatalogVersions.All(pair => other.CatalogVersions.TryGetValue(pair.Key, out var version) && version == pair.Value);

    internal bool Matches(OfflineSnapshot other) =>
        Scope.Key == other.Scope.Key && SchemaVersion == other.SchemaVersion && Revision == other.Revision &&
        ValidFrom == other.ValidFrom && ValidUntil == other.ValidUntil && Complete == other.Complete &&
        EditableFields.SequenceEqual(other.EditableFields, StringComparer.Ordinal) &&
        EditableTaskIds is not null && other.EditableTaskIds is not null &&
        EditableTaskIds.SequenceEqual(other.EditableTaskIds, StringComparer.Ordinal) &&
        (EditableTaskTypeIds ?? Array.Empty<string>()).SequenceEqual(
            other.EditableTaskTypeIds ?? Array.Empty<string>(), StringComparer.Ordinal) &&
        SamePolicy(other);
}

public sealed class FieldChange
{
    public string FieldKey { get; }
    public string? OriginalJson { get; }
    public string ProposedJson { get; }

    public FieldChange(string fieldKey, string? originalJson, string proposedJson)
    {
        FieldKey = JournalValue.Required(fieldKey, nameof(fieldKey));
        if (originalJson is not null)
            using (JsonDocument.Parse(originalJson)) { }
        using (JsonDocument.Parse(proposedJson)) { }
        OriginalJson = originalJson;
        ProposedJson = proposedJson;
    }
}

public sealed class LocalChange
{
    public Guid OpId { get; }
    public string EntityType { get; }
    public string EntityId { get; }
    public string? ExpectedEntityVersion { get; }
    public IReadOnlyList<FieldChange> Fields { get; }

    public LocalChange(Guid opId, string entityType, string entityId, string? expectedEntityVersion,
        IReadOnlyList<FieldChange> fields)
    {
        OpId = JournalValue.Required(opId, nameof(opId));
        EntityType = JournalValue.Required(entityType, nameof(entityType));
        EntityId = JournalValue.Required(entityId, nameof(entityId));
        ExpectedEntityVersion = expectedEntityVersion;
        Fields = Array.AsReadOnly(fields.ToArray());
        if (Fields.Count == 0 || Fields.Any(change => change is null) ||
            Fields.Select(change => change.FieldKey).Distinct(StringComparer.Ordinal).Count() != Fields.Count)
            throw new ArgumentException("An operation requires distinct field changes.", nameof(fields));
    }
}

public sealed class PlanCheckpoint
{
    public Guid Id { get; }
    public string Fingerprint { get; }

    public PlanCheckpoint(Guid id, string fingerprint)
    {
        Id = JournalValue.Required(id, nameof(id));
        Fingerprint = JournalValue.Required(fingerprint, nameof(fingerprint));
    }

    internal bool Matches(PlanCheckpoint other) => Id == other.Id && Fingerprint == other.Fingerprint;
}

public enum EditState { Prepared, Applied, Saved, Queued, Acknowledged, Discarded, Retired, Undone }
public enum BatchState { Pending, ReceiptStored, Acknowledged, Conflict }
public enum RecoveryResult { Unchanged, SaveCompleted, UnsavedDiscarded, ReconciliationRequired }

public sealed class JournalEdit
{
    public LocalChange Change { get; }
    public OfflineSnapshot Snapshot { get; }
    public EditState State { get; }
    public Guid? BatchId { get; }
    public BatchState? FrozenBatchState { get; }
    public string BeforeFingerprint { get; }
    public string ExpectedAfterFingerprint { get; }
    internal Guid? TitleCommandId { get; }

    internal JournalEdit(LocalChange change, OfflineSnapshot snapshot, EditState state, Guid? batchId,
        string beforeFingerprint, string expectedAfterFingerprint, BatchState? batchState, Guid? titleCommandId)
    {
        Change = change;
        Snapshot = snapshot;
        State = state;
        BatchId = batchId;
        FrozenBatchState = batchState;
        TitleCommandId = titleCommandId;
        BeforeFingerprint = beforeFingerprint;
        ExpectedAfterFingerprint = expectedAfterFingerprint;
    }
}

public sealed class FrozenBatch
{
    public Guid BatchId { get; }
    public BatchState State { get; }
    public IReadOnlyList<Guid> OperationIds { get; }
    public string RequestJson { get; }
    public string? ReceiptJson { get; }
    public string? ConflictCode { get; }
    internal Guid? RejectedBatchId { get; }

    internal FrozenBatch(Guid batchId, BatchState state, Guid[] operationIds, string requestJson, string? receiptJson,
        string? conflictCode, Guid? rejectedBatchId = null)
    {
        BatchId = batchId;
        State = state;
        OperationIds = Array.AsReadOnly(operationIds);
        RequestJson = requestJson;
        ReceiptJson = receiptJson;
        ConflictCode = conflictCode;
        RejectedBatchId = rejectedBatchId;
    }
}

public sealed class JournalException : InvalidOperationException
{
    public string Code { get; }
    public int? Row { get; }

    internal JournalException(string code, int? row = null) : base(row.HasValue ? $"{code} (row {row})" : code)
    {
        Code = code;
        Row = row;
    }
}

public sealed class VerifiedServerClock
{
    private readonly object _gate = new();
    private readonly Func<TimeSpan> _monotonicTime;
    private DateTimeOffset? _anchor;
    private TimeSpan _anchorTimestamp;
    private TimeSpan _lastTimestamp;

    public VerifiedServerClock()
    {
        var elapsed = Stopwatch.StartNew();
        _monotonicTime = () => elapsed.Elapsed;
    }

    /// <summary>Use the same monotonic time source when capturing and restoring a persistent anchor.</summary>
    public VerifiedServerClock(Func<TimeSpan> monotonicTime) =>
        _monotonicTime = monotonicTime ?? throw new ArgumentNullException(nameof(monotonicTime));

    public DateTimeOffset? UtcNow
    {
        get
        {
            lock (_gate)
                return _anchor.HasValue ? ReadTime(_monotonicTime()) : null;
        }
    }

    public void SetServerTime(DateTimeOffset verifiedServerTime)
    {
        lock (_gate)
        {
            var now = _monotonicTime();
            _anchor = now >= TimeSpan.Zero ? verifiedServerTime.ToUniversalTime() : null;
            _anchorTimestamp = _lastTimestamp = now;
        }
    }

    public bool TryGetAnchorTimestamp(DateTimeOffset verifiedServerTime, out TimeSpan timestamp)
    {
        lock (_gate)
        {
            timestamp = default;
            if (_anchor != verifiedServerTime || !ReadTime(_monotonicTime()).HasValue)
                return false;
            timestamp = _anchorTimestamp;
            return true;
        }
    }

    /// <summary>The caller must authenticate the anchor and verify that its monotonic source has not restarted.</summary>
    public bool TryRestoreServerTime(DateTimeOffset verifiedServerTime, TimeSpan anchorTimestamp)
    {
        lock (_gate)
        {
            var now = _monotonicTime();
            if (_anchor.HasValue || anchorTimestamp < TimeSpan.Zero || now < anchorTimestamp)
                return false;
            _anchor = verifiedServerTime.ToUniversalTime();
            _anchorTimestamp = _lastTimestamp = anchorTimestamp;
            return ReadTime(now).HasValue;
        }
    }

    internal DateTimeOffset? UtcNowForAnchor(DateTimeOffset serverTime)
    {
        lock (_gate)
            return _anchor == serverTime ? ReadTime(_monotonicTime()) : null;
    }

    public void Invalidate()
    {
        lock (_gate)
            _anchor = null;
    }

    private DateTimeOffset? ReadTime(TimeSpan timestamp)
    {
        if (timestamp < _lastTimestamp)
        {
            _anchor = null;
            return null;
        }
        var anchor = _anchor!.Value;
        var elapsed = timestamp - _anchorTimestamp;
        if (elapsed.Ticks > DateTimeOffset.MaxValue.Ticks - anchor.Ticks)
        {
            _anchor = null;
            return null;
        }
        _lastTimestamp = timestamp;
        return anchor.Add(elapsed);
    }
}

internal static class JournalValue
{
    public static string Required(string value, string parameter) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("A value is required.", parameter) : value;

    public static Guid Required(Guid value, string parameter) =>
        value == Guid.Empty ? throw new ArgumentException("A nonempty ID is required.", parameter) : value;
}
