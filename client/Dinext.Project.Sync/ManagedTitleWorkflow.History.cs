using System;
using System.Collections.Generic;

namespace Dinext.Project.Sync;

public sealed partial class ManagedTitleWorkflow
{
    internal SavedTitleHistoryAction AvailableSavedTitleHistoryAction(PlanCheckpoint checkpoint) =>
        _journal.AvailableSavedTitleHistoryAction(checkpoint);

    internal (PlanCheckpoint Checkpoint, PendingSavedTitleHistory Transition) StageSavedTitleHistory(Guid sessionId,
        PlanCheckpoint checkpoint, SavedTitleHistoryAction action, ManagedTitleDocumentState document) =>
        _journal.StageSavedTitleHistory(sessionId, checkpoint, document.Fingerprint, action, Policy, _snapshotGeneration,
            _snapshotServerTime, _clock, (source, retained) => PlanSavedTitleHistory(action, source, retained, document));

    private SavedTitleHistoryUpdate[] PlanSavedTitleHistory(SavedTitleHistoryAction action, IReadOnlyList<JournalEdit> source,
        IReadOnlyList<JournalEdit> retained, ManagedTitleDocumentState document)
    {
        var updates = new SavedTitleHistoryUpdate[source.Count];
        var redo = action == SavedTitleHistoryAction.Redo;
        for (var step = 0; step < source.Count; step++)
        {
            var index = redo ? step : source.Count - step - 1;
            var edit = source[index];
            try
            {
                var taskId = edit.Change.EntityId;
                var fields = ManagedFields(edit);
                var task = _tasks.TryGetValue(taskId, out var current) ? current
                    : throw new JournalException("offline_edit_forbidden");
                var next = document;
                var changesType = false;
                foreach (var field in fields)
                {
                    EditableTask(taskId, field.FieldKey);
                    var original = ReadField(field.FieldKey, field.OriginalJson);
                    var proposed = ReadField(field.FieldKey, field.ProposedJson);
                    var from = redo ? original : proposed;
                    var to = redo ? proposed : original;
                    if (field.FieldKey == TitleField)
                    {
                        if (document.TitleOf(taskId) != from || ReadCurrentLocalTitle(task, retained) != original)
                            throw new JournalException("title_baseline_mismatch");
                        next = next.WithTitle(taskId, to!);
                    }
                    else
                    {
                        if (document.TaskTypeOf(taskId) != from || ReadCurrentLocalType(task, retained) != original)
                            throw new JournalException("task_type_baseline_mismatch");
                        CheckTypeId(to);
                        next = next.WithTaskType(taskId, to);
                        changesType = true;
                    }
                }
                var typeId = changesType ? next.TaskTypeOf(taskId) : ReadTypeForTitleRules(task, retained, next.TaskTypes);
                var title = next.TitleOf(taskId);
                CheckRules(taskId, title, typeId);
                var before = redo ? edit.BeforeFingerprint : edit.ExpectedAfterFingerprint;
                var after = redo ? edit.ExpectedAfterFingerprint : edit.BeforeFingerprint;
                if (document.Fingerprint != before || next.Fingerprint != after)
                    throw new JournalException("checkpoint_mismatch");
                var replacement = redo ? new LocalChange(Guid.NewGuid(), "Task", taskId, task.Version, fields) : null;
                updates[step] = new SavedTitleHistoryUpdate(taskId, title, before, after, replacement, changesType, typeId);
                document = next;
            }
            catch (JournalException error)
            {
                throw new JournalException(error.Code, index + 1);
            }
        }
        return updates;
    }
}
