using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;

namespace Dinext.Project.Sync;

public sealed partial class ManagedTitleWorkflow
{
    internal bool SharesJournal(ManagedTitleWorkflow other) => ReferenceEquals(_journal, other._journal);

    internal ManagedTitleConflict ReadConflict(Guid rejectedId, PlanCheckpoint checkpoint) =>
        _journal.ReadTitleConflict(rejectedId, checkpoint, Policy, _snapshotGeneration, _snapshotServerTime, _clock, BuildConflict);

    internal (PlanCheckpoint Checkpoint, PendingTitleConflict Resolution) StageConflict(Guid sessionId,
        PlanCheckpoint checkpoint, ManagedTitleConflict preview, IReadOnlyList<ManagedTitleConflictChoice> choices,
        ManagedTitleDocumentState document)
    {
        if (!ReferenceEquals(preview.Workflow, this))
            throw new JournalException("conflict_preview_changed");
        return _journal.StageTitleConflict(sessionId, preview.BatchId, checkpoint, Policy, _snapshotGeneration,
            _snapshotServerTime, _clock, (rejected, edits) =>
            {
                var current = BuildConflict(rejected, edits);
                if (!preview.LaterSavedOperationIds.SequenceEqual(current.LaterSavedOperationIds))
                    throw new JournalException("conflict_preview_changed");
                return PlanConflict(current, choices, document);
            });
    }

    internal FrozenBatch ReadReplacement(Guid batchId) =>
        _journal.ReadBatch(batchId) ?? throw new JournalException("batch_missing");

    private ManagedTitleConflict BuildConflict(FrozenBatch rejected, IReadOnlyList<JournalEdit> edits)
    {
        using var request = JsonDocument.Parse(rejected.RequestJson);
        var batch = request.RootElement;
        if (!ScopedJournal.PropertyGuidMatches(batch, "batchId", rejected.BatchId) ||
            !ScopedJournal.PropertyStringMatches(batch, "siteId", Policy.Scope.Site) ||
            !ScopedJournal.PropertyStringMatches(batch, "userId", Policy.Scope.User) ||
            !ScopedJournal.PropertyStringMatches(batch, "planId", Policy.Scope.PlanId))
            throw new JournalException("managed_batch_scope_mismatch");
        var revision = FrozenString(batch, "baseRevision");
        if (!batch.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
            throw new JournalException("batch_request_mismatch");

        var byTask = edits.GroupBy(edit => edit.Change.EntityId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        if (operations.GetArrayLength() != byTask.Count || byTask.Count > 100)
            throw new JournalException("batch_request_mismatch");

        var entries = new List<ManagedTitleConflictEntry>(byTask.Count);
        var versionChanged = false;
        foreach (var operation in operations.EnumerateArray())
        {
            var taskId = FrozenString(operation, "taskId");
            var task = EditableTask(taskId);
            if (!byTask.TryGetValue(taskId, out var taskEdits))
                throw new JournalException("batch_request_mismatch");
            byTask.Remove(taskId);

            var frozenCount = taskEdits.TakeWhile(edit => edit.State == EditState.Queued).Count();
            if (frozenCount == 0 || taskEdits.Skip(frozenCount).Any(edit => edit.State != EditState.Saved))
                throw new JournalException("reconciliation_required");
            var first = taskEdits[0];
            var baseTitle = ReadTitle(TitleChange(first).OriginalJson);
            var localTitle = baseTitle;
            foreach (var edit in taskEdits)
            {
                var change = TitleChange(edit);
                if (edit.Snapshot.Scope.Key != Policy.Scope.Key || edit.Snapshot.Revision != first.Snapshot.Revision ||
                    !edit.Snapshot.SamePolicy(first.Snapshot) ||
                    edit.Change.ExpectedEntityVersion != first.Change.ExpectedEntityVersion ||
                    ReadTitle(change.OriginalJson) != localTitle)
                    throw new JournalException("reconciliation_required");
                localTitle = ReadTitle(change.ProposedJson);
            }

            var frozenVersion = FrozenString(operation, "expectedVersion");
            var lastFrozen = TitleChange(taskEdits[frozenCount - 1]);
            if (!ScopedJournal.PropertyGuidMatches(operation, "opId", taskEdits[frozenCount - 1].Change.OpId) ||
                !ScopedJournal.PropertyStringMatches(operation, "title", ReadTitle(lastFrozen.ProposedJson)))
                throw new JournalException("batch_request_mismatch");
            versionChanged |= task.Version != frozenVersion;
            entries.Add(new ManagedTitleConflictEntry(taskId, baseTitle, localTitle, task.Title));
        }
        if (revision == Policy.Revision && (rejected.ConflictCode == "stale_revision" || !versionChanged))
            throw new JournalException("conflict_requires_current_snapshot");
        return new ManagedTitleConflict(rejected.BatchId, this, entries,
            edits.Where(edit => edit.State == EditState.Saved).Select(edit => edit.Change.OpId).ToArray());
    }

    private PendingTitleConflict PlanConflict(ManagedTitleConflict current, IReadOnlyList<ManagedTitleConflictChoice> choices,
        ManagedTitleDocumentState document)
    {
        var byTask = new Dictionary<string, ManagedTitleConflictChoice>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            if (choice is null || byTask.ContainsKey(choice.TaskId))
                throw new JournalException("invalid_conflict_choice");
            byTask.Add(choice.TaskId, choice);
        }
        if (byTask.Count != current.Entries.Count)
            throw new JournalException("invalid_conflict_choice");

        var updates = new List<ResolvedManagedTitle>(current.Entries.Count);
        var operations = new List<RenameTask>(current.Entries.Count);
        foreach (var entry in current.Entries)
        {
            if (!byTask.TryGetValue(entry.TaskId, out var choice))
                throw new JournalException("invalid_conflict_choice");
            if (document.TitleOf(entry.TaskId) != entry.LocalTitle)
                throw new JournalException("title_baseline_mismatch");

            var title = ChosenTitle(entry, choice);
            LocalChange? change = null;
            if (choice.Resolution != TitleConflictResolution.UseServer)
            {
                var task = CheckProposal(entry.TaskId, title);
                change = new LocalChange(Guid.NewGuid(), "Task", task.TaskId, task.Version, new[]
                {
                    new FieldChange(TitleField, JsonSerializer.Serialize(entry.ServerTitle), JsonSerializer.Serialize(title)),
                });
                operations.Add(new RenameTask(change.OpId, task.TaskId, task.Version, title));
            }

            var next = document.WithTitle(entry.TaskId, title);
            updates.Add(new ResolvedManagedTitle(entry.TaskId, title, choice.Resolution,
                document.Fingerprint, next.Fingerprint, change));
            document = next;
        }

        Guid? replacement = null;
        string? request = null;
        if (operations.Count > 0)
        {
            replacement = Guid.NewGuid();
            request = ExchangeClient.PrepareManagedTitleBatch(_authorization, new TitleBatch(replacement.Value, Policy.Revision, operations));
        }
        return new PendingTitleConflict(current.BatchId, _snapshotGeneration, _snapshotServerTime, Policy, updates.ToArray(),
            replacement, request, current.LaterSavedOperationIds);
    }

    private static string ChosenTitle(ManagedTitleConflictEntry entry, ManagedTitleConflictChoice choice)
    {
        var title = choice.Resolution switch
        {
            TitleConflictResolution.KeepLocal when choice.CorrectedTitle is null => entry.LocalTitle,
            TitleConflictResolution.UseServer when choice.CorrectedTitle is null => entry.ServerTitle,
            TitleConflictResolution.UseCorrected when choice.CorrectedTitle is not null => choice.CorrectedTitle,
            _ => throw new JournalException("invalid_conflict_choice"),
        };
        return IsTitle(title) ? title : throw new JournalException("invalid_title");
    }

    private static string FrozenString(JsonElement json, string field)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || string.IsNullOrWhiteSpace(text))
            throw new JournalException("batch_request_mismatch");
        return text;
    }
}
