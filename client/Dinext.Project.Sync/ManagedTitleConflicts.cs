using System;
using System.Collections.Generic;

namespace Dinext.Project.Sync;

public enum TitleConflictResolution
{
    KeepLocal = 1,
    UseServer,
    UseCorrected,
}

public sealed class ManagedTitleConflictChoice
{
    public string TaskId { get; }
    public TitleConflictResolution Resolution { get; }
    public string? CorrectedTitle { get; }

    public ManagedTitleConflictChoice(string taskId, TitleConflictResolution resolution, string? correctedTitle = null)
    {
        TaskId = JournalValue.Required(taskId, nameof(taskId));
        Resolution = resolution;
        CorrectedTitle = correctedTitle;
    }
}

public sealed class ManagedTitleConflictEntry
{
    public string TaskId { get; }
    public string BaseTitle { get; }
    public string LocalTitle { get; }
    public string ServerTitle { get; }

    internal ManagedTitleConflictEntry(string taskId, string baseTitle, string localTitle, string serverTitle)
    {
        TaskId = taskId;
        BaseTitle = baseTitle;
        LocalTitle = localTitle;
        ServerTitle = serverTitle;
    }
}

public sealed class ManagedTitleConflict
{
    public Guid BatchId { get; }
    public string ServerRevision { get; }
    public IReadOnlyList<ManagedTitleConflictEntry> Entries { get; }
    internal ManagedTitleWorkflow Workflow { get; }
    internal Guid[] LaterSavedOperationIds { get; }

    internal ManagedTitleConflict(Guid batchId, ManagedTitleWorkflow workflow, List<ManagedTitleConflictEntry> entries,
        Guid[] laterSavedOperationIds)
    {
        BatchId = batchId;
        Workflow = workflow;
        ServerRevision = workflow.Policy.Revision;
        Entries = entries.AsReadOnly();
        LaterSavedOperationIds = laterSavedOperationIds;
    }
}

internal sealed class PendingTitleConflict
{
    public Guid RejectedBatchId { get; }
    public Guid Generation { get; }
    public DateTimeOffset ServerTime { get; }
    public OfflineSnapshot Snapshot { get; }
    public ResolvedManagedTitle[] Updates { get; }
    public Guid? ReplacementBatchId { get; }
    public string? ReplacementRequest { get; }
    public Guid[] LaterSavedOperationIds { get; }

    public PendingTitleConflict(Guid rejectedBatchId, Guid generation, DateTimeOffset serverTime, OfflineSnapshot snapshot,
        ResolvedManagedTitle[] updates, Guid? replacementBatchId, string? replacementRequest,
        Guid[]? laterSavedOperationIds = null)
    {
        RejectedBatchId = rejectedBatchId;
        Generation = generation;
        ServerTime = serverTime;
        Snapshot = snapshot;
        Updates = updates;
        ReplacementBatchId = replacementBatchId;
        ReplacementRequest = replacementRequest;
        LaterSavedOperationIds = laterSavedOperationIds ?? Array.Empty<Guid>();
    }
}

internal sealed class ResolvedManagedTitle
{
    public string TaskId { get; }
    public string Title { get; }
    public TitleConflictResolution Resolution { get; }
    public string BeforeFingerprint { get; }
    public string AfterFingerprint { get; }
    public LocalChange? Change { get; }

    public ResolvedManagedTitle(string taskId, string title, TitleConflictResolution resolution,
        string beforeFingerprint, string afterFingerprint, LocalChange? change)
    {
        TaskId = taskId;
        Title = title;
        Resolution = resolution;
        BeforeFingerprint = beforeFingerprint;
        AfterFingerprint = afterFingerprint;
        Change = change;
    }
}
