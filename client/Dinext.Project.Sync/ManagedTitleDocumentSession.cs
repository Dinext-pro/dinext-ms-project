using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Dinext.Project.Sync;

public interface IManagedTitleDocument
{
    ManagedTitleDocumentState Capture();
    void Rename(string taskId, string title);

    /// <summary>Save the native file and return its checkpoint after reading it back from persistent storage.</summary>
    PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected);
}

public interface IManagedTaskTypeDocument : IManagedTitleDocument
{
    void SetTaskType(string taskId, string? typeId);
}

public sealed class ManagedTaskEdit
{
    public string TaskId { get; }
    public string? Title { get; }
    public bool IncludesTitle { get; }
    public string? TypeId { get; }
    public bool IncludesType { get; }

    public ManagedTaskEdit(string taskId, string title)
    {
        TaskId = taskId;
        Title = title;
        IncludesTitle = true;
    }

    public ManagedTaskEdit(string taskId, string? typeId, string? title)
    {
        TaskId = taskId;
        Title = title;
        IncludesTitle = title is not null;
        TypeId = typeId;
        IncludesType = true;
    }
}

internal sealed class ManagedTaskProposal
{
    public ManagedTaskProposal(string taskId, string originalTitle, string proposedTitle, string beforeFingerprint,
        string afterFingerprint, int? row = null, IReadOnlyDictionary<string, string?>? nativeTaskTypes = null,
        bool includesType = false, string? originalType = null, string? proposedType = null)
    {
        TaskId = taskId;
        OriginalTitle = originalTitle;
        ProposedTitle = proposedTitle;
        BeforeFingerprint = beforeFingerprint;
        AfterFingerprint = afterFingerprint;
        Row = row;
        NativeTaskTypes = nativeTaskTypes;
        IncludesType = includesType;
        OriginalType = originalType;
        ProposedType = proposedType;
    }

    public string TaskId { get; }
    public string OriginalTitle { get; }
    public string ProposedTitle { get; }
    public string BeforeFingerprint { get; }
    public string AfterFingerprint { get; }
    public int? Row { get; }
    public IReadOnlyDictionary<string, string?>? NativeTaskTypes { get; }
    public bool IncludesType { get; }
    public bool ChangesType => IncludesType && OriginalType != ProposedType;
    public bool ChangesTitle => OriginalTitle != ProposedTitle;
    public string? OriginalType { get; }
    public string? ProposedType { get; }
}

public sealed class ManagedTitleDocumentState
{
    private readonly string _nonTitleFingerprint;
    private readonly SortedDictionary<string, string> _titles;
    private readonly SortedDictionary<string, string?>? _taskTypes;

    public string Fingerprint { get; }
    public IReadOnlyDictionary<string, string> Titles { get; }
    public IReadOnlyDictionary<string, string?>? TaskTypes { get; }

    public ManagedTitleDocumentState(string nonTitleFingerprint, IReadOnlyDictionary<string, string> titles,
        IReadOnlyDictionary<string, string?>? taskTypes = null)
        : this(nonTitleFingerprint, Order(titles), taskTypes is null ? null : Order(taskTypes))
    {
    }

    private ManagedTitleDocumentState(string nonTitleFingerprint, SortedDictionary<string, string> titles,
        SortedDictionary<string, string?>? taskTypes)
    {
        _nonTitleFingerprint = JournalValue.Required(nonTitleFingerprint, nameof(nonTitleFingerprint));
        _titles = titles;
        _taskTypes = taskTypes;
        Titles = new ReadOnlyDictionary<string, string>(_titles);
        if (taskTypes is not null)
            TaskTypes = new ReadOnlyDictionary<string, string?>(taskTypes);

        var model = taskTypes is null
            ? JsonSerializer.SerializeToUtf8Bytes(new { nonTitleFingerprint, titles })
            : JsonSerializer.SerializeToUtf8Bytes(new { nonTitleFingerprint, titles, taskTypes });
        using var sha256 = SHA256.Create();
        Fingerprint = BitConverter.ToString(sha256.ComputeHash(model)).Replace("-", "").ToLowerInvariant();
    }

    internal string TitleOf(string taskId)
    {
        if (string.IsNullOrEmpty(taskId) || !_titles.TryGetValue(taskId, out var title))
            throw new JournalException("offline_edit_forbidden");
        return title;
    }

    internal ManagedTitleDocumentState WithTitle(string taskId, string title)
    {
        var titles = new SortedDictionary<string, string>(_titles, StringComparer.Ordinal) { [taskId] = title };
        return new ManagedTitleDocumentState(_nonTitleFingerprint, titles, _taskTypes);
    }

    internal string? TaskTypeOf(string taskId)
    {
        if (_taskTypes is null || string.IsNullOrEmpty(taskId) || !_taskTypes.TryGetValue(taskId, out var typeId))
            throw new JournalException("task_type_context_unavailable");
        return typeId;
    }

    internal ManagedTitleDocumentState WithTaskType(string taskId, string? typeId)
    {
        TaskTypeOf(taskId);
        var taskTypes = new SortedDictionary<string, string?>(_taskTypes!, StringComparer.Ordinal) { [taskId] = typeId };
        return new ManagedTitleDocumentState(_nonTitleFingerprint, _titles, taskTypes);
    }

    private static SortedDictionary<string, TValue> Order<TValue>(IReadOnlyDictionary<string, TValue> values)
    {
        var ordered = new SortedDictionary<string, TValue>(StringComparer.Ordinal);
        foreach (var entry in values)
            ordered.Add(entry.Key, entry.Value);
        return ordered;
    }
}

/// <summary>Coordinates serial operations while the caller holds the managed file exclusively.</summary>
public sealed class ManagedTitleDocumentSession
{
    private readonly Guid _sessionId = Guid.NewGuid();
    private ManagedTitleWorkflow _workflow;
    private readonly IManagedTitleDocument _document;
    private ManagedTitleDocumentState _appliedState;
    private bool _requiresRecovery;

    public RecoveryResult Recovery { get; }
    public PlanCheckpoint Checkpoint { get; private set; }

    /// <summary>Open from the native document and its independently read persisted checkpoint.</summary>
    public ManagedTitleDocumentSession(ScopedJournal journal, ManagedTitleWorkflow workflow,
        IManagedTitleDocument document, PlanCheckpoint persistedCheckpoint, bool promoteActivationAuthority = true,
        ManagedTitleDocumentState? verifiedSavedState = null)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _document = document ?? throw new ArgumentNullException(nameof(document));
        Checkpoint = persistedCheckpoint ?? throw new ArgumentNullException(nameof(persistedCheckpoint));
        _appliedState = verifiedSavedState ?? _document.Capture();
        if (_appliedState.Fingerprint != persistedCheckpoint.Fingerprint)
            throw new JournalException("checkpoint_mismatch");

        Recovery = _workflow.OpenDocument(journal, persistedCheckpoint, promoteActivationAuthority);
        if (Recovery == RecoveryResult.ReconciliationRequired)
            throw new JournalException("reconciliation_required");
    }

    public void Rename(string taskId, string title)
    {
        EnsureActive();
        var before = _document.Capture();
        var originalTitle = before.TitleOf(taskId);
        var expected = before.WithTitle(taskId, title);
        ApplyProposals(new[] { new ManagedTaskProposal(taskId, originalTitle, title, before.Fingerprint, expected.Fingerprint,
            nativeTaskTypes: before.TaskTypes) });
    }

    public void SetTaskType(string taskId, string? typeId, string? title = null)
    {
        EnsureActive();
        var before = _document.Capture();
        var originalType = before.TaskTypeOf(taskId);
        var originalTitle = before.TitleOf(taskId);
        var proposedTitle = title ?? originalTitle;
        var after = before.WithTaskType(taskId, typeId).WithTitle(taskId, proposedTitle);
        ApplyProposals(new[] { new ManagedTaskProposal(taskId, originalTitle, proposedTitle, before.Fingerprint, after.Fingerprint,
            includesType: true, originalType: originalType, proposedType: typeId) });
    }

    /// <summary>Validates and records the entire ordered set before changing any title in Project.</summary>
    public int RenameMany(IReadOnlyList<KeyValuePair<string, string>> titles)
    {
        EnsureActive();
        if (titles is null)
            throw new ArgumentNullException(nameof(titles));
        if (titles.Count > ManagedTitleWorkflow.MaximumBatchSize)
            throw new JournalException("batch_too_large");
        return EditTasks(titles.Select(item => new ManagedTaskEdit(item.Key, item.Value)).ToArray());
    }

    /// <summary>Validates and stages the whole ordered range of task edits before changing Project.</summary>
    public int EditTasks(IReadOnlyList<ManagedTaskEdit> edits)
    {
        EnsureActive();
        if (edits is null)
            throw new ArgumentNullException(nameof(edits));
        if (edits.Count > ManagedTitleWorkflow.MaximumBatchSize)
            throw new JournalException("batch_too_large");
        if (edits.Count == 0)
            return 0;

        var state = _document.Capture();
        var proposals = new List<ManagedTaskProposal>();
        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < edits.Count; index++)
        {
            var row = index + 1;
            var edit = edits[index] ?? throw new JournalException("invalid_task_edit", row);
            var taskId = edit.TaskId;
            if (!taskIds.Add(taskId))
                throw new JournalException("duplicate_title_task", row);
            if (string.IsNullOrEmpty(taskId) || !state.Titles.TryGetValue(taskId, out var originalTitle))
                throw new JournalException("offline_edit_forbidden", row);

            string? originalType = null;
            if (edit.IncludesType && (state.TaskTypes is null || !state.TaskTypes.TryGetValue(taskId, out originalType)))
                throw new JournalException("task_type_context_unavailable", row);
            var title = edit.IncludesTitle ? edit.Title! : originalTitle;
            if (originalTitle == title && !edit.IncludesType)
                continue;

            var expected = state.WithTitle(taskId, title);
            if (edit.IncludesType && originalType != edit.TypeId)
                expected = expected.WithTaskType(taskId, edit.TypeId);
            proposals.Add(new ManagedTaskProposal(taskId, originalTitle, title, state.Fingerprint, expected.Fingerprint,
                row, state.TaskTypes, edit.IncludesType, originalType, edit.TypeId));
            state = expected;
        }
        return proposals.Count == 0 ? 0 : ApplyProposals(proposals);
    }

    /// <summary>Records the permitted title and type changes already applied in the native document.</summary>
    public bool TryRecordNativeTaskEdits()
    {
        EnsureActive();
        var observed = _document.Capture();
        var state = _appliedState;
        if (state.Fingerprint == observed.Fingerprint)
            return true;
        if (!state.Titles.Keys.SequenceEqual(observed.Titles.Keys, StringComparer.Ordinal) ||
            (state.TaskTypes is null) != (observed.TaskTypes is null) ||
            (state.TaskTypes is not null && !state.TaskTypes.Keys.SequenceEqual(observed.TaskTypes!.Keys, StringComparer.Ordinal)))
            return false;

        var proposals = new List<ManagedTaskProposal>();
        foreach (var entry in observed.Titles)
        {
            var id = entry.Key;
            var title = entry.Value;
            var originalTitle = state.TitleOf(id);
            var hasType = observed.TaskTypes?.ContainsKey(id) == true;
            var originalType = hasType ? state.TaskTypeOf(id) : null;
            var type = hasType ? observed.TaskTypeOf(id) : null;
            var changesType = originalType != type;
            if (originalTitle == title && !changesType)
                continue;
            var expected = state.WithTitle(id, title);
            if (changesType)
                expected = expected.WithTaskType(id, type);
            proposals.Add(new ManagedTaskProposal(id, originalTitle, title, state.Fingerprint, expected.Fingerprint,
                nativeTaskTypes: state.TaskTypes, includesType: changesType, originalType: originalType, proposedType: type));
            state = expected;
        }
        if (state.Fingerprint != observed.Fingerprint)
            return false;
        if (proposals.Count > ManagedTitleWorkflow.MaximumBatchSize)
            throw new JournalException("batch_too_large");

        var operationIds = _workflow.PrepareTaskEdits(_sessionId, proposals);
        _requiresRecovery = true;
        _workflow.VerifyApplyAuthority();
        for (var index = 0; index < operationIds.Length; index++)
            _workflow.MarkApplied(_sessionId, operationIds[index], proposals[index].AfterFingerprint);
        _appliedState = observed;
        _requiresRecovery = false;
        return true;
    }

    private int ApplyProposals(IReadOnlyList<ManagedTaskProposal> proposals)
    {
        var typedDocument = _document as IManagedTaskTypeDocument;
        var writes = proposals.Where(proposal => proposal.ChangesTitle || proposal.ChangesType).ToArray();
        if (typedDocument is null && writes.Any(proposal => proposal.ChangesType))
            throw new JournalException("task_type_context_unavailable");
        var operationIds = _workflow.PrepareTaskEdits(_sessionId, proposals);
        _requiresRecovery = true;
        for (var index = 0; index < writes.Length; index++)
        {
            var proposal = writes[index];
            if (proposal.ChangesType)
            {
                _workflow.VerifyApplyAuthority();
                typedDocument!.SetTaskType(proposal.TaskId, proposal.ProposedType);
            }
            if (proposal.ChangesTitle)
            {
                _workflow.VerifyApplyAuthority();
                _document.Rename(proposal.TaskId, proposal.ProposedTitle);
            }
            var observed = _document.Capture();
            _workflow.MarkApplied(_sessionId, operationIds[index], observed.Fingerprint);
            _appliedState = observed;
        }
        _requiresRecovery = false;
        return writes.Length;
    }

    public PlanCheckpoint Save()
    {
        EnsureActive();
        var expected = _workflow.BeginSave(_sessionId, _document.Capture().Fingerprint);
        return PersistCheckpoint(_workflow, expected);
    }

    private PlanCheckpoint PersistCheckpoint(ManagedTitleWorkflow workflow, PlanCheckpoint expected)
    {
        _requiresRecovery = true;
        var persisted = _document.SaveCheckpoint(expected);
        var observed = _document.Capture();
        if (persisted is null || !expected.Matches(persisted) || observed.Fingerprint != expected.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        workflow.CompleteSave(_sessionId, persisted);
        Checkpoint = persisted;
        _appliedState = observed;
        _requiresRecovery = false;
        return persisted;
    }

    /// <summary>Reports the latest structurally eligible saved command. Executing it also checks authority and native values.</summary>
    public SavedTitleHistoryAction AvailableSavedTitleHistoryAction() => _requiresRecovery
        ? SavedTitleHistoryAction.None
        : _workflow.AvailableSavedTitleHistoryAction(Checkpoint);

    /// <summary>Restores every title in the latest saved, unfrozen command and saves the native document.</summary>
    public int UndoSavedTitles() => ApplySavedTitleHistory(SavedTitleHistoryAction.Undo);

    /// <summary>Reapplies the undone command after validating all its titles under the current snapshot.</summary>
    public int RedoSavedTitles() => ApplySavedTitleHistory(SavedTitleHistoryAction.Redo);

    private int ApplySavedTitleHistory(SavedTitleHistoryAction action)
    {
        EnsureActive();
        var (checkpoint, transition) = _workflow.StageSavedTitleHistory(_sessionId, Checkpoint, action, _document.Capture());
        _requiresRecovery = true;
        foreach (var update in transition.Updates)
            ApplySavedTask(_workflow, update.TaskId, update.Title, update.ChangesType, update.TypeId, update.AfterFingerprint);
        _workflow.VerifyApplyAuthority();
        PersistCheckpoint(_workflow, checkpoint);
        return transition.Updates.Length;
    }

    /// <summary>Shows a rejected batch against a newly accepted authenticated snapshot and the saved document.</summary>
    public ManagedTitleConflict PreviewConflict(ManagedTitleWorkflow freshWorkflow, Guid rejectedBatchId)
    {
        var document = CaptureConflictDocument(freshWorkflow);
        var preview = freshWorkflow.ReadConflict(rejectedBatchId, Checkpoint);
        foreach (var entry in preview.Entries)
        {
            if (entry.HasTitle && document.TitleOf(entry.TaskId) != entry.LocalTitle)
                throw new JournalException("title_baseline_mismatch");
            if (entry.TaskType is { } taskType && document.TaskTypeOf(entry.TaskId) != taskType.LocalTypeId)
                throw new JournalException("task_type_baseline_mismatch");
        }
        return preview;
    }

    /// <summary>Applies one explicit choice per task and queues outgoing titles after the native save is verified.</summary>
    public FrozenBatch? ResolveConflict(ManagedTitleWorkflow freshWorkflow, ManagedTitleConflict preview,
        IReadOnlyList<ManagedTitleConflictChoice> choices)
    {
        if (preview is null)
            throw new ArgumentNullException(nameof(preview));
        if (choices is null)
            throw new ArgumentNullException(nameof(choices));
        var document = CaptureConflictDocument(freshWorkflow);
        var (checkpoint, resolution) = freshWorkflow.StageConflict(_sessionId, Checkpoint, preview, choices, document);

        _requiresRecovery = true;
        foreach (var update in resolution.Updates)
        {
            if (update.BeforeFingerprint == update.AfterFingerprint)
                continue;
            ApplySavedTask(freshWorkflow, update.TaskId, update.Title, update.ChangesType, update.TypeId, update.AfterFingerprint);
        }
        freshWorkflow.VerifyApplyAuthority();
        if (_document.Capture().Fingerprint != checkpoint.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        PersistCheckpoint(freshWorkflow, checkpoint);
        _workflow = freshWorkflow;
        return resolution.ReplacementBatchId is { } id ? freshWorkflow.ReadReplacement(id) : null;
    }

    private void ApplySavedTask(ManagedTitleWorkflow workflow, string taskId, string title,
        bool changesType, string? typeId, string expectedFingerprint)
    {
        var state = _document.Capture();
        if (changesType && state.TaskTypeOf(taskId) != typeId)
        {
            if (_document is not IManagedTaskTypeDocument typedDocument)
                throw new JournalException("task_type_context_unavailable");
            workflow.VerifyApplyAuthority();
            typedDocument.SetTaskType(taskId, typeId);
        }
        if (state.TitleOf(taskId) != title)
        {
            workflow.VerifyApplyAuthority();
            _document.Rename(taskId, title);
        }
        if (_document.Capture().Fingerprint != expectedFingerprint)
            throw new JournalException("checkpoint_mismatch");
    }

    private ManagedTitleDocumentState CaptureConflictDocument(ManagedTitleWorkflow freshWorkflow)
    {
        if (freshWorkflow is null)
            throw new ArgumentNullException(nameof(freshWorkflow));
        EnsureActive();
        if (!freshWorkflow.SharesJournal(_workflow))
            throw new JournalException("journal_mismatch");
        var document = _document.Capture();
        if (document.Fingerprint != Checkpoint.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        return document;
    }

    private void EnsureActive()
    {
        if (_requiresRecovery)
            throw new JournalException("recovery_required");
    }
}
