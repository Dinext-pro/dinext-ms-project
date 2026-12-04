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
    private readonly ManagedTitleWorkflow _workflow;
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

        _requiresRecovery = true;
        var persisted = _document.SaveCheckpoint(expected);
        if (persisted is null || !expected.Matches(persisted) || _document.Capture().Fingerprint != expected.Fingerprint)
            throw new JournalException("checkpoint_mismatch");
        _workflow.CompleteSave(_sessionId, persisted);
        Checkpoint = persisted;
        _requiresRecovery = false;
        return persisted;
    }

    private void EnsureActive()
    {
        if (_requiresRecovery)
            throw new JournalException("recovery_required");
    }
}
