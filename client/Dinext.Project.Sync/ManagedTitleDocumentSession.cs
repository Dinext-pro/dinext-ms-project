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
        var operationId = _workflow.Prepare(_sessionId, taskId, originalTitle, title, before.Fingerprint, expected.Fingerprint);

        _requiresRecovery = true;
        _document.Rename(taskId, title);
        _workflow.MarkApplied(_sessionId, operationId, _document.Capture().Fingerprint);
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
            freshWorkflow.VerifyConflictAuthority();
            _document.Rename(update.TaskId, update.Title);
            if (_document.Capture().Fingerprint != update.AfterFingerprint)
                throw new JournalException("checkpoint_mismatch");
        }
        freshWorkflow.VerifyConflictAuthority();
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
