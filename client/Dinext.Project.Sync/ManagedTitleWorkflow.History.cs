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
                var field = TitleChange(edit);
                var original = ReadTitle(field.OriginalJson);
                var proposed = ReadTitle(field.ProposedJson);
                var from = redo ? original : proposed;
                var to = redo ? proposed : original;

                var task = CheckProposal(taskId, to);
                if (document.TitleOf(taskId) != from || ReadCurrentLocalTitle(task, retained) != original)
                    throw new JournalException("title_baseline_mismatch");

                var next = document.WithTitle(taskId, to);
                var before = redo ? edit.BeforeFingerprint : edit.ExpectedAfterFingerprint;
                var after = redo ? edit.ExpectedAfterFingerprint : edit.BeforeFingerprint;
                if (document.Fingerprint != before || next.Fingerprint != after)
                    throw new JournalException("checkpoint_mismatch");
                updates[step] = new SavedTitleHistoryUpdate(taskId, to, before, after,
                    redo ? CreateTitleChange(task, original, proposed) : null);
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
