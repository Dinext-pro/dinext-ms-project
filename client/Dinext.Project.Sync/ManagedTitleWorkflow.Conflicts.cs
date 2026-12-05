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
            if (!_tasks.TryGetValue(taskId, out var task))
                throw new JournalException("offline_edit_forbidden");
            if (!byTask.TryGetValue(taskId, out var taskEdits))
                throw new JournalException("batch_request_mismatch");
            byTask.Remove(taskId);

            var frozenCount = taskEdits.TakeWhile(edit => edit.State == EditState.Queued).Count();
            if (frozenCount == 0 || taskEdits.Skip(frozenCount).Any(edit => edit.State != EditState.Saved))
                throw new JournalException("reconciliation_required");
            var first = taskEdits[0];
            var fields = new Dictionary<string, (string? Original, string? Local)>(StringComparer.Ordinal);
            for (var index = 0; index < taskEdits.Length; index++)
            {
                var edit = taskEdits[index];
                if (edit.Snapshot.Scope.Key != Policy.Scope.Key || edit.Snapshot.Revision != first.Snapshot.Revision ||
                    !edit.Snapshot.SamePolicy(first.Snapshot) ||
                    edit.Change.ExpectedEntityVersion != first.Change.ExpectedEntityVersion)
                    throw new JournalException("reconciliation_required");
                foreach (var field in ManagedFields(edit))
                {
                    EditableTask(taskId, field.FieldKey);
                    var from = ReadField(field.FieldKey, field.OriginalJson);
                    var to = ReadField(field.FieldKey, field.ProposedJson);
                    if (fields.TryGetValue(field.FieldKey, out var previous))
                    {
                        if (from != previous.Local)
                            throw new JournalException("reconciliation_required");
                        from = previous.Original;
                    }
                    fields[field.FieldKey] = (from, to);
                }
                if (index == frozenCount - 1 &&
                    (!ScopedJournal.PropertyGuidMatches(operation, "opId", edit.Change.OpId) ||
                     !FrozenFieldMatches(operation, "title", fields, TitleField) ||
                     !FrozenFieldMatches(operation, "typeId", fields, TypeField)))
                    throw new JournalException("batch_request_mismatch");
            }

            var frozenVersion = FrozenString(operation, "expectedVersion");
            versionChanged |= task.Version != frozenVersion;
            var hasTitle = fields.TryGetValue(TitleField, out var titles);
            var types = fields.TryGetValue(TypeField, out var typeIds)
                ? new ManagedTaskTypeConflictValues(typeIds.Original, typeIds.Local, _taskTypeIds[taskId])
                : null;
            entries.Add(new ManagedTitleConflictEntry(taskId, titles.Original ?? task.Title, titles.Local ?? task.Title,
                task.Title, hasTitle, types));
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
        var operations = new List<Dictionary<string, object?>>(current.Entries.Count);
        foreach (var entry in current.Entries)
        {
            if (!byTask.TryGetValue(entry.TaskId, out var choice))
                throw new JournalException("invalid_conflict_choice");
            if (entry.HasTitle && document.TitleOf(entry.TaskId) != entry.LocalTitle)
                throw new JournalException("title_baseline_mismatch");
            if ((entry.TaskType is null) != (choice.TaskType is null) ||
                (!entry.HasTitle && (choice.Resolution != TitleConflictResolution.UseServer || choice.CorrectedTitle is not null)))
                throw new JournalException("invalid_conflict_choice");

            var task = _tasks[entry.TaskId];
            var title = entry.HasTitle ? ChosenTitle(entry, choice) : document.TitleOf(entry.TaskId);
            _taskTypeIds.TryGetValue(task.TaskId, out var typeId);
            var next = document.WithTitle(entry.TaskId, title);
            var fields = new List<FieldChange>();
            var sendTitle = entry.HasTitle && choice.Resolution != TitleConflictResolution.UseServer;
            var sendType = false;
            if (sendTitle)
                fields.Add(ChangeField(TitleField, entry.ServerTitle, title));
            if (entry.TaskType is { } types && choice.TaskType is { } typeChoice)
            {
                if (document.TaskTypeOf(entry.TaskId) != types.LocalTypeId)
                    throw new JournalException("task_type_baseline_mismatch");
                typeId = ChosenType(types, typeChoice);
                CheckTypeId(typeId);
                next = next.WithTaskType(entry.TaskId, typeId);
                sendType = typeChoice.Resolution != TitleConflictResolution.UseServer;
                if (sendType)
                    fields.Add(ChangeField(TypeField, types.ServerTypeId, typeId));
            }
            var nativeType = next.TaskTypes != null && next.TaskTypes.TryGetValue(entry.TaskId, out var observed)
                ? observed : typeId;
            if (next.TaskTypes is not null && next.Fingerprint != document.Fingerprint)
                CheckRules(entry.TaskId, title, nativeType);
            LocalChange? change = null;
            if (fields.Count != 0)
            {
                var serverTitle = entry.HasTitle ? title : entry.ServerTitle;
                CheckRules(entry.TaskId, serverTitle, typeId);
                change = new LocalChange(Guid.NewGuid(), "Task", task.TaskId, task.Version, fields);
                operations.Add(BuildTaskOperation(change.OpId, task, sendTitle ? title : null, sendType, typeId));
            }

            updates.Add(new ResolvedManagedTitle(entry.TaskId, title, choice.Resolution,
                document.Fingerprint, next.Fingerprint, change, entry.TaskType is not null, typeId));
            document = next;
        }

        Guid? replacement = null;
        string? request = null;
        if (operations.Count > 0)
        {
            replacement = Guid.NewGuid();
            request = ExchangeClient.PrepareManagedTaskBatch(_authorization, replacement.Value, Policy.Revision, operations);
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

    private static string? ChosenType(ManagedTaskTypeConflictValues entry, ManagedTaskTypeConflictChoice choice) =>
        choice.Resolution switch
        {
            TitleConflictResolution.KeepLocal when choice.CorrectedTypeId is null => entry.LocalTypeId,
            TitleConflictResolution.UseServer when choice.CorrectedTypeId is null => entry.ServerTypeId,
            TitleConflictResolution.UseCorrected => choice.CorrectedTypeId,
            _ => throw new JournalException("invalid_conflict_choice"),
        };

    private static bool FrozenFieldMatches(JsonElement operation, string property,
        Dictionary<string, (string? Original, string? Local)> fields, string field)
    {
        var hasProperty = operation.TryGetProperty(property, out var value);
        if (!fields.TryGetValue(field, out var expected))
            return !hasProperty;
        return hasProperty && (expected.Local is null ? value.ValueKind == JsonValueKind.Null
            : value.ValueKind == JsonValueKind.String && value.GetString() == expected.Local);
    }

    private static string FrozenString(JsonElement json, string field)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(field, out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || string.IsNullOrWhiteSpace(text))
            throw new JournalException("batch_request_mismatch");
        return text;
    }
}
