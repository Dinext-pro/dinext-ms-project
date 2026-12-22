using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal BatchReceipt MoveSelectedTask(
            Func<string, IReadOnlyList<TaskMoveTarget>, (string ParentTaskId, string BeforeTaskId)?> choose,
            Action<string> afterStage = null, Func<bool> confirmDirtySource = null)
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Перенос доступен в рабочем журнале Dinext.");
            if (session == null || Offline)
                Open(offline: false, confirmDirtySource: confirmDirtySource);
            RequireSession();
            var original = VerifySavedDocument();
            var target = document.SelectedMappedTask();
            var uid = target.UniqueID;
            var taskId = connection.TaskIds[uid];
            var checkpoint = session.Checkpoint;
            document.VerifyStructuralSource(checkpoint);
            var fileHash = FileSha256(planPath);
            var selection = choose(target.Name, document.ReadTaskMoveTargets(uid));
            if (!selection.HasValue)
                return null;
            var selected = selection.Value;
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(original, snapshot.Snapshot);
            if (snapshot.TaskMoveScheduleRevisionId == null)
                throw new InvalidOperationException("Профиль рабочего MPP не разрешает перенос задач.");
            if (snapshot.TaskMoveScheduleRevisionId != connection.CurrentScheduleRevisionId)
                throw new InvalidOperationException("Минутная редакция изменилась. Откройте актуальный рабочий MPP из Dinext.");
            var batchId = Guid.NewGuid();
            var preview = server.Run(() => server.Client.PreviewManagedTaskMoveAsync(snapshot, batchId, taskId,
                selected.ParentTaskId, selected.BeforeTaskId));
            if (!ConfirmSourceClose(confirmDirtySource))
                return null;
            if (FileSha256(planPath) != fileHash || document.SelectedMappedTask().UniqueID != uid)
                throw new InvalidDataException("Выбранная задача или рабочий MPP изменились во время переноса.");
            document.VerifyStructuralSource(checkpoint);
            var originalDigest = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var path = files.TaskMoveCandidatePath(batchId);

            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest)
                    throw new InvalidDataException("Рабочий MPP изменился после закрытия.");
                journal.BeginTaskMove(batchId, checkpoint, originalDigest);
                afterStage?.Invoke(nameof(TaskMoveState.Prepared));
                try
                {
                    var (saved, command) = CreateTaskMoveCandidate(path, checkpoint, originalDigest, uid,
                        selected.ParentTaskId, selected.BeforeTaskId, preview);
                    journal.SaveTaskMoveCandidate(batchId, saved, MppCheckpointStorage.ReadContentDigest(path), command);
                }
                catch
                {
                    journal.DiscardTaskMove(batchId);
                    DeleteTemporaryFile(path);
                    throw;
                }
                afterStage?.Invoke(nameof(TaskMoveState.CandidateSaved));
                try { return ConfirmTaskMove(PendingTaskMove, afterStage); }
                catch (Exception error) when (error is HttpRequestException || error is TaskCanceledException ||
                    error is ExchangeException unavailable && unavailable.StatusCode >= 500)
                {
                    return null;
                }
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
        }

        private (PlanCheckpoint Checkpoint, string Command) CreateTaskMoveCandidate(string path, PlanCheckpoint source,
            string originalDigest, int uid, string parentTaskId, string beforeTaskId, TaskMovePreview preview,
            Action<MSP.Project> verifyNativeDraft = null)
        {
            CopyStructuralSource(planPath, path, originalDigest);
            var editing = false;
            var normalizingWbs = false;
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, changedUid, value) =>
            {
                if (editing && changedUid.HasValue && connection.TaskIds.ContainsKey(changedUid.Value) &&
                    (action == "Task.Name" || action == "Task.Outline"))
                    return false;
                if (normalizingWbs && action == "Project.Save")
                    return false;
                return saving?.CancelCommand(action, changedUid, value) ?? action != "Project.Close";
            }, exactTaskMoveFields: true);
            try
            {
                OpenPlan(path);
                guard.ApplyPrimaryView(MSP.PjViewScreen.pjGantt);
                var binding = CurrentTaskBinding();
                ManagedMppDocument.TaskMoveProjection baseline;
                using (var candidate = OpenStructuralDocument(path, binding, connection.CalendarFingerprint))
                {
                    candidate.VerifySavedCheckpoint(source);
                    baseline = candidate.CaptureTaskMoveSource(uid, parentTaskId, preview);
                    editing = true;
                    try { candidate.MoveNativeTask(uid, parentTaskId, beforeTaskId); }
                    finally { editing = false; }
                }
                if (!application.CalculateProject())
                    throw new IOException("Project не пересчитал график после переноса.");
                (DurationScheduleChange[] Changes, TaskMoveSummaryProgress[] SummaryProgress, bool ReopenForWbs) checkedMove;
                using (var candidate = OpenStructuralDocument(path, binding, calendar: null))
                {
                    checkedMove = candidate.VerifyTaskMove(baseline, allowGeneratedCodesBeforeSave: true);
                    verifyNativeDraft?.Invoke(application.ActiveProject);
                }
                if (checkedMove.ReopenForWbs)
                {
                    // Project 2019 refreshes generated WBS codes when it opens a reordered MPP.
                    normalizingWbs = true;
                    try
                    {
                        if (!application.FileSave())
                            throw new IOException("Project не сохранил копию для обновления кодов СДР.");
                    }
                    finally { normalizingWbs = false; }
                    CloseActivePlan(path);
                    OpenPlan(path);
                }
                PlanCheckpoint checkpoint;
                string command;
                using (var candidate = OpenStructuralDocument(path, binding, calendar: null))
                {
                    var verified = checkedMove.ReopenForWbs ? candidate.VerifyTaskMove(baseline) : checkedMove;
                    command = ExchangeClient.PrepareManagedTaskMove(preview, verified.Changes, verified.SummaryProgress);
                    saving = candidate;
                    checkpoint = candidate.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), candidate.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenStructuralDocument(path, binding, calendar: null);
                reopened.VerifySavedCheckpoint(checkpoint);
                var result = reopened.VerifyTaskMove(baseline);
                if (ExchangeClient.PrepareManagedTaskMove(preview, result.Changes, result.SummaryProgress) != command)
                    throw new InvalidDataException("После повторного открытия MPP изменился результат переноса.");
                return (checkpoint, command);
            }
            finally
            {
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private void RecoverTaskMove(bool offline, Func<bool> confirmDirtySource)
        {
            var move = PendingTaskMove;
            if (move == null)
                return;
            var path = files.TaskMoveCandidatePath(move.BatchId);
            if (move.State == TaskMoveState.Prepared)
            {
                journal.DiscardTaskMove(move.BatchId);
                DeleteTemporaryFile(path);
                return;
            }
            if (offline && move.Receipt == null || move.ConflictCode != null)
            {
                VerifyTaskMoveFiles(move, path, MppCheckpointStorage.ReadOpenContentDigest(planPath));
                return;
            }

            processingStructureChange = true;
            DisableEditing();
            try
            {
                var installed = move.Receipt != null && ManagedMppDocument.HasCheckpointId(planPath, move.CandidateCheckpoint);
                using (var checkedSource = OpenStructuralDocument(planPath, CurrentTaskBinding(),
                    installed ? null : connection.CalendarFingerprint))
                {
                    var original = installed ? move.CandidateCheckpoint : move.OriginalCheckpoint;
                    checkedSource.VerifyStructuralSource(original);
                    if (!ConfirmSourceClose(confirmDirtySource))
                        throw new OperationCanceledException("Рабочий MPP остался открытым. Перенос ждёт завершения.");
                    checkedSource.VerifyStructuralSource(original);
                }
                CloseLinkedPlan();
                try { ConfirmTaskMove(move); }
                catch (ExchangeException error) when (PendingTaskMove?.ConflictCode == error.Code) { }
                finally { ReopenLinkedPlan(); }
            }
            finally { processingStructureChange = false; }
        }

        private BatchReceipt ConfirmTaskMove(TaskMoveEntry move, Action<string> afterStage = null)
        {
            var path = files.TaskMoveCandidatePath(move.BatchId);
            var installed = VerifyTaskMoveFiles(move, path, MppCheckpointStorage.ReadContentDigest(planPath));
            var receipt = move.Receipt;
            if (receipt == null)
            {
                var outbox = new ManagedTaskMoveOutbox(journal, server.Client,
                    token => server.Client.VerifyManagedIdentityAsync(connection.ProjectId, connection.PlanId,
                        connection.SiteId, connection.UserId, token));
                receipt = server.Run(() => outbox.SendAsync());
                afterStage?.Invoke(nameof(TaskMoveState.ReceiptStored));
            }

            const string operation = "move";
            if (!installed)
            {
                ReplaceWithConfirmedCandidate(move.BatchId, path, move.OriginalSha256, move.CandidateSha256, operation);
                afterStage?.Invoke("FileReplaced");
            }
            var backup = PlanReplacementPath(move.BatchId, ".bak", operation);
            if (!File.Exists(backup) || MppCheckpointStorage.ReadContentDigest(backup) != move.OriginalSha256 ||
                MppCheckpointStorage.ReadContentDigest(planPath) != move.CandidateSha256)
                throw new InvalidDataException("Рабочий MPP или резервная копия расходятся с журналом переноса.");

            OpenPlan(planPath);
            using var verified = OpenStructuralDocument(planPath, CurrentTaskBinding(), calendar: null);
            verified.VerifySavedCheckpoint(move.CandidateCheckpoint);
            connection.CalendarFingerprint = MppCalendarFingerprint.Capture(application.ActiveProject);
            connection.AppliedScheduleRevisionId = receipt.ScheduleRevisionId;
            files.Save(connection, replace: true);
            journal.CompleteTaskMove(move.BatchId, verified.ReadCheckpoint());
            DeleteTemporaryFile(path);
            DeleteTemporaryFile(backup);
            return receipt;
        }

        private static bool VerifyTaskMoveFiles(TaskMoveEntry move, string path, string workingDigest)
        {
            if (move.Receipt != null && workingDigest == move.CandidateSha256)
                return true;
            if (workingDigest != move.OriginalSha256 || !File.Exists(path) ||
                MppCheckpointStorage.ReadContentDigest(path) != move.CandidateSha256)
                throw new InvalidDataException("Файл рабочего графика или сохранённая копия переноса изменились.");
            return false;
        }

        internal void DiscardRejectedTaskMove()
        {
            var move = PendingTaskMove;
            if (move?.ConflictCode == null)
                throw new InvalidOperationException("Отменить можно перенос, который отклонил Dinext.");
            var path = files.TaskMoveCandidatePath(move.BatchId);
            VerifyTaskMoveFiles(move, path, MppCheckpointStorage.ReadOpenContentDigest(planPath));
            journal.DiscardTaskMove(move.BatchId);
            DeleteTemporaryFile(path);
        }
    }
}
