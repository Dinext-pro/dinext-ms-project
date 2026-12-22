using System;

namespace Dinext.Project.Sync;

public enum SavedTitleHistoryAction
{
    None,
    Undo,
    Redo,
}

internal sealed class SavedTitleHistoryUpdate
{
    public string TaskId { get; }
    public string Title { get; }
    public string BeforeFingerprint { get; }
    public string AfterFingerprint { get; }
    public LocalChange? Replacement { get; }
    public bool ChangesType { get; }
    public string? TypeId { get; }

    public SavedTitleHistoryUpdate(string taskId, string title, string beforeFingerprint, string afterFingerprint,
        LocalChange? replacement, bool changesType = false, string? typeId = null)
    {
        TaskId = taskId;
        Title = title;
        BeforeFingerprint = beforeFingerprint;
        AfterFingerprint = afterFingerprint;
        Replacement = replacement;
        ChangesType = changesType;
        TypeId = typeId;
    }
}

internal sealed class PendingSavedTitleHistory
{
    public SavedTitleHistoryAction Action { get; }
    public Guid[] SourceOperationIds { get; }
    public Guid Generation { get; }
    public DateTimeOffset ServerTime { get; }
    public OfflineSnapshot Snapshot { get; }
    public SavedTitleHistoryUpdate[] Updates { get; }

    public PendingSavedTitleHistory(SavedTitleHistoryAction action, Guid[] sourceOperationIds, Guid generation,
        DateTimeOffset serverTime, OfflineSnapshot snapshot, SavedTitleHistoryUpdate[] updates)
    {
        Action = action;
        SourceOperationIds = sourceOperationIds;
        Generation = generation;
        ServerTime = serverTime;
        Snapshot = snapshot;
        Updates = updates;
    }
}
