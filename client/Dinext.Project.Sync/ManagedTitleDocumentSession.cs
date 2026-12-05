using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

internal sealed class ManagedTitleProposal
{
    public ManagedTitleProposal(string taskId, string originalTitle, string proposedTitle, string beforeFingerprint,
        string afterFingerprint, int? row = null)
    {
        TaskId = taskId;
        OriginalTitle = originalTitle;
        ProposedTitle = proposedTitle;
        BeforeFingerprint = beforeFingerprint;
        AfterFingerprint = afterFingerprint;
        Row = row;
    }

    public string TaskId { get; }
    public string OriginalTitle { get; }
    public string ProposedTitle { get; }
    public string BeforeFingerprint { get; }
    public string AfterFingerprint { get; }
    public int? Row { get; }
}

public sealed class ManagedTitleDocumentState
{
    private readonly string _nonTitleFingerprint;
    private readonly SortedDictionary<string, string> _titles;

    public string Fingerprint { get; }
    public IReadOnlyDictionary<string, string> Titles { get; }

    public ManagedTitleDocumentState(string nonTitleFingerprint, IReadOnlyDictionary<string, string> titles)
        : this(nonTitleFingerprint, OrderTitles(titles))
    {
    }

    private ManagedTitleDocumentState(string nonTitleFingerprint, SortedDictionary<string, string> titles)
    {
        _nonTitleFingerprint = JournalValue.Required(nonTitleFingerprint, nameof(nonTitleFingerprint));
        _titles = titles;
        Titles = new ReadOnlyDictionary<string, string>(_titles);

        var model = JsonSerializer.SerializeToUtf8Bytes(new { nonTitleFingerprint, titles });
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
        return new ManagedTitleDocumentState(_nonTitleFingerprint, titles);
    }

    private static SortedDictionary<string, string> OrderTitles(IReadOnlyDictionary<string, string> titles)
    {
        var ordered = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in titles)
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
    private bool _requiresRecovery;

    public RecoveryResult Recovery { get; }
    public PlanCheckpoint Checkpoint { get; private set; }

    /// <summary>Open from the native document and its independently read persisted checkpoint.</summary>
    public ManagedTitleDocumentSession(ScopedJournal journal, ManagedTitleWorkflow workflow,
        IManagedTitleDocument document, PlanCheckpoint persistedCheckpoint)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _document = document ?? throw new ArgumentNullException(nameof(document));
        Checkpoint = persistedCheckpoint ?? throw new ArgumentNullException(nameof(persistedCheckpoint));
        if (_document.Capture().Fingerprint != persistedCheckpoint.Fingerprint)
            throw new JournalException("checkpoint_mismatch");

        Recovery = _workflow.OpenDocument(journal, persistedCheckpoint);
        if (Recovery == RecoveryResult.ReconciliationRequired)
            throw new JournalException("reconciliation_required");
    }

    public void Rename(string taskId, string title)
    {
        EnsureActive();
        var before = _document.Capture();
        var originalTitle = before.TitleOf(taskId);
        var expected = before.WithTitle(taskId, title);
        ApplyTitles(new[] { new ManagedTitleProposal(taskId, originalTitle, title, before.Fingerprint, expected.Fingerprint) });
    }

    /// <summary>Validates and records the entire ordered set before changing any title in Project.</summary>
    public int RenameMany(IReadOnlyList<KeyValuePair<string, string>> titles)
    {
        EnsureActive();
        if (titles is null)
            throw new ArgumentNullException(nameof(titles));
        if (titles.Count > ManagedTitleWorkflow.MaximumBatchSize)
            throw new JournalException("batch_too_large");
        if (titles.Count == 0)
            return 0;

        var state = _document.Capture();
        var proposals = new List<ManagedTitleProposal>();
        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < titles.Count; index++)
        {
            var row = index + 1;
            var (taskId, title) = (titles[index].Key, titles[index].Value);
            if (!taskIds.Add(taskId))
                throw new JournalException("duplicate_title_task", row);
            if (string.IsNullOrEmpty(taskId) || !state.Titles.TryGetValue(taskId, out var originalTitle))
                throw new JournalException("offline_edit_forbidden", row);
            if (originalTitle == title)
                continue;

            var expected = state.WithTitle(taskId, title);
            proposals.Add(new ManagedTitleProposal(taskId, originalTitle, title, state.Fingerprint, expected.Fingerprint, row));
            state = expected;
        }
        if (proposals.Count != 0)
            ApplyTitles(proposals);
        return proposals.Count;
    }

    private void ApplyTitles(IReadOnlyList<ManagedTitleProposal> proposals)
    {
        var operationIds = _workflow.PrepareTitles(_sessionId, proposals);
        _requiresRecovery = true;
        for (var index = 0; index < proposals.Count; index++)
        {
            var proposal = proposals[index];
            _workflow.VerifyApplyAuthority();
            _document.Rename(proposal.TaskId, proposal.ProposedTitle);
            _workflow.MarkApplied(_sessionId, operationIds[index], _document.Capture().Fingerprint);
        }
        _requiresRecovery = false;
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
        if (persisted is null || !expected.Matches(persisted) || _document.Capture().Fingerprint != expected.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        workflow.CompleteSave(_sessionId, persisted);
        Checkpoint = persisted;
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
        {
            _workflow.VerifyApplyAuthority();
            _document.Rename(update.TaskId, update.Title);
            if (_document.Capture().Fingerprint != update.AfterFingerprint)
                throw new JournalException("checkpoint_mismatch");
        }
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
            if (document.TitleOf(entry.TaskId) != entry.LocalTitle)
                throw new JournalException("title_baseline_mismatch");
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
            freshWorkflow.VerifyApplyAuthority();
            _document.Rename(update.TaskId, update.Title);
            if (_document.Capture().Fingerprint != update.AfterFingerprint)
                throw new JournalException("checkpoint_mismatch");
        }
        freshWorkflow.VerifyApplyAuthority();
        if (_document.Capture().Fingerprint != checkpoint.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        PersistCheckpoint(freshWorkflow, checkpoint);
        _workflow = freshWorkflow;
        return resolution.ReplacementBatchId is { } id ? freshWorkflow.ReadReplacement(id) : null;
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
