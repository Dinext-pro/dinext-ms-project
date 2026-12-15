using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal BatchReceipt ChangeSelectedDuration(Func<string, int, int?> choose, Action<string> afterStage = null,
            Func<bool> confirmDirtySource = null)
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Изменение длительности доступно в рабочем журнале Dinext.");
            if (session == null && !Open(Offline, confirmDirtySource))
                throw new InvalidOperationException(ProjectJournalWindow.ExplainOfflineFailure(OfflineFailure));
            RequireSession();
            var queuedOffline = Offline;
            var original = VerifySavedDocument();
            var uid = document.SelectedMappedTask().UniqueID;
            var currentMinutes = document.SelectedDurationMinutes();
            var taskId = connection.TaskIds[uid];
            var checkpoint = session.Checkpoint;
            document.VerifyStructuralSource(checkpoint);
            var snapshot = queuedOffline ? ReadOfflineAssignmentSnapshot() : GetAuthorizedSnapshot();
            VerifyTitles(original, snapshot.Snapshot);
            var options = snapshot.DurationOptions;
            if (options == null || !options.EditableTaskIds.Contains(taskId))
                throw new InvalidOperationException("Снимок Dinext не разрешает менять длительность выбранной задачи.");
            if (options.ScheduleRevisionId != connection.CurrentScheduleRevisionId)
                throw new InvalidOperationException("Минутная редакция в Dinext изменилась. Откройте актуальный рабочий MPP.");

            var fileHash = FileSha256(planPath);
            var minutes = choose(original.Titles[taskId], currentMinutes);
            if (!minutes.HasValue || minutes.Value == currentMinutes || !ConfirmSourceClose(confirmDirtySource))
                return null;
            if (minutes.Value <= 0)
                throw new InvalidOperationException("Укажите длительность больше нуля.");
            if (queuedOffline && ReadOfflineAssignmentSnapshot().ServerTime != snapshot.ServerTime)
                throw new InvalidOperationException("Снимок Dinext изменился. Повторите команду.");
            if (FileSha256(planPath) != fileHash || document.SelectedMappedTask().UniqueID != uid)
                throw new InvalidDataException("Выбранная задача или MPP изменились во время правки.");
            document.VerifyStructuralSource(checkpoint);
            var originalDigest = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var batchId = Guid.NewGuid();
            var path = files.DurationCandidatePath(batchId);

            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest)
                    throw new InvalidDataException("Рабочий MPP изменился после закрытия.");
                journal.BeginDurationChange(batchId, checkpoint, originalDigest);
                afterStage?.Invoke(nameof(DurationChangeState.Prepared));
                try
                {
                    var (sealedCheckpoint, command) = CreateDurationCandidate(path, batchId, planPath, connection,
                        checkpoint, originalDigest, snapshot, uid, minutes.Value);
                    journal.SaveDurationCandidate(batchId, sealedCheckpoint, MppCheckpointStorage.ReadContentDigest(path), command);
                }
                catch
                {
                    journal.DiscardDurationChange(batchId);
                    DeleteTemporaryFile(path);
                    throw;
                }
                afterStage?.Invoke(nameof(DurationChangeState.CandidateSaved));
                if (!queuedOffline)
                    return ConfirmDuration(journal.ReadPendingDurationChange(), afterStage);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
            Open(offline: true, confirmDirtySource: confirmDirtySource);
            return null;
        }

        private (PlanCheckpoint Checkpoint, string Command) CreateDurationCandidate(string path, Guid batchId,
            string sourcePath, ProjectJournalConnection binding, PlanCheckpoint source, string digest,
            ManagedPlanSnapshot snapshot, int uid, int minutes, Action<MSP.Project> verifyNativeDraft = null)
        {
            CopyStructuralSource(sourcePath, path, digest);
            var editing = false;
            var durationEventObserved = false;
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, taskUid, value) =>
            {
                if (editing && taskUid == uid && action == "Task.Duration")
                {
                    durationEventObserved = true;
                    return false;
                }
                return saving?.CancelCommand(action, taskUid, value) ?? action != "Project.Close";
            }, exactDurationField: true);
            var taskId = binding.TaskIds[uid];
            try
            {
                OpenPlan(path);
                string expectedCommand;
                string metadata;
                IReadOnlyDictionary<string, (string Before, string After)> linkedSummary;
                PlanCheckpoint checkpoint;
                MppDurationProjection projection;
                using (var candidate = OpenBoundDocument(path, binding))
                {
                    candidate.VerifySavedCheckpoint(source);
                    var plan = application.ActiveProject;
                    var summary = plan.ProjectSummaryTask;
                    var fields = new[] { MSP.PjField.pjTaskStart, MSP.PjField.pjTaskFinish,
                        MSP.PjField.pjTaskDuration, MSP.PjField.pjTaskPercentComplete };
                    var originalValues = fields.ToDictionary(field => field, summary.GetField);
                    var projections = new Dictionary<string, (string Before, string After)>(StringComparer.Ordinal);
                    metadata = ManagedMppDocument.CaptureStructuralMetadata(plan, linkedProjections: projections);
                    projection = candidate.CaptureDurationSource(uid);
                    editing = true;
                    try
                    {
                        candidate.SetNativeDuration(uid, minutes);
                        if (!durationEventObserved)
                            throw new InvalidDataException("Project не подтвердил событие изменения длительности.");
                    }
                    finally { editing = false; }
                    if (!application.CalculateProject())
                        throw new IOException("Project не пересчитал график.");
                    // Project refreshes custom properties linked to its calculated summary during FileSave.
                    foreach (var field in fields)
                        projections.Add(application.FieldConstantToFieldName(field), (summary.GetField(field), originalValues[field]));
                    linkedSummary = projections;
                    expectedCommand = FreezeDuration(candidate, projection, snapshot, batchId, taskId, minutes, metadata, linkedSummary);
                    verifyNativeDraft?.Invoke(plan);
                    saving = candidate;
                    checkpoint = candidate.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), candidate.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenBoundDocument(path, binding);
                reopened.VerifySavedCheckpoint(checkpoint);
                if (FreezeDuration(reopened, projection, snapshot, batchId, taskId, minutes, metadata, linkedSummary) != expectedCommand)
                    throw new InvalidDataException("Рассчитанные даты изменились после повторного открытия MPP.");
                return (checkpoint, expectedCommand);
            }
            finally
            {
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private string FreezeDuration(ManagedMppDocument candidate, MppDurationProjection projection, ManagedPlanSnapshot snapshot,
            Guid batchId, string taskId, int minutes, string metadata,
            IReadOnlyDictionary<string, (string Before, string After)> linkedSummary)
        {
            var (start, finish, changes) = candidate.VerifyDurationResult(projection, minutes, snapshot.DurationOptions);
            if (ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject, linkedProjections: linkedSummary) != metadata)
                throw new InvalidDataException("При изменении длительности Project изменил другие свойства MPP.");
            return ExchangeClient.PrepareManagedDuration(snapshot, batchId, taskId, minutes, start, finish, changes);
        }

        private void RecoverDuration(bool offline, Func<bool> confirmDirtySource)
        {
            var pending = PendingDuration;
            if (pending == null)
                return;
            var path = files.DurationCandidatePath(pending.BatchId);
            if (pending.State == DurationChangeState.Prepared)
            {
                journal.DiscardDurationChange(pending.BatchId);
                DeleteTemporaryFile(path);
                return;
            }
            if (pending.ConflictCode != null || offline && pending.Receipt == null)
            {
                VerifyDurationFiles(pending, path, MppCheckpointStorage.ReadOpenContentDigest(planPath));
                return;
            }

            processingStructureChange = true;
            DisableEditing();
            try
            {
                var installed = pending.Receipt != null && ManagedMppDocument.HasCheckpointId(planPath, pending.CandidateCheckpoint);
                using (var source = OpenStructuralDocument(planPath, CurrentTaskBinding(), connection.CalendarFingerprint))
                {
                    var checkpoint = installed ? pending.CandidateCheckpoint : pending.OriginalCheckpoint;
                    source.VerifyStructuralSource(checkpoint);
                    if (!ConfirmSourceClose(confirmDirtySource))
                        throw new OperationCanceledException("Рабочий MPP оставлен открытым. Правка длительности ждёт отправки.");
                    source.VerifyStructuralSource(checkpoint);
                }
                CloseLinkedPlan();
                try { ConfirmDuration(pending); }
                catch (ExchangeException error) when (PendingDuration?.ConflictCode == error.Code) { }
                finally { ReopenLinkedPlan(); }
            }
            finally { processingStructureChange = false; }
        }

        private BatchReceipt ConfirmDuration(DurationChange pending, Action<string> afterStage = null)
        {
            var path = files.DurationCandidatePath(pending.BatchId);
            var file = MppCheckpointStorage.ReadContentDigest(planPath);
            var installed = VerifyDurationFiles(pending, path, file);
            var receipt = pending.Receipt;
            if (receipt == null)
            {
                var outbox = new ManagedDurationOutbox(journal, server.Client,
                    token => server.Client.VerifyManagedIdentityAsync(connection.ProjectId, connection.PlanId,
                        connection.SiteId, connection.UserId, token));
                receipt = server.Run(() => outbox.SendAsync());
                afterStage?.Invoke(nameof(DurationChangeState.ReceiptStored));
            }
            const string operation = "duration";
            if (!installed)
            {
                ReplaceWithConfirmedCandidate(pending.BatchId, path, pending.OriginalSha256, pending.CandidateSha256, operation);
                afterStage?.Invoke("FileReplaced");
            }
            var backup = PlanReplacementPath(pending.BatchId, ".bak", operation);
            if (!File.Exists(backup) || MppCheckpointStorage.ReadContentDigest(backup) != pending.OriginalSha256 ||
                MppCheckpointStorage.ReadContentDigest(planPath) != pending.CandidateSha256)
                throw new InvalidDataException("Рабочий MPP или резервная копия расходятся с журналом. Файлы сохранены для сверки.");

            OpenPlan(planPath);
            using var verified = OpenStructuralDocument(planPath, CurrentTaskBinding(), connection.CalendarFingerprint);
            verified.VerifySavedCheckpoint(pending.CandidateCheckpoint);
            connection.AppliedScheduleRevisionId = receipt.ScheduleRevisionId;
            files.Save(connection, replace: true);
            journal.CompleteDurationChange(pending.BatchId, verified.ReadCheckpoint());
            DeleteTemporaryFile(path);
            DeleteTemporaryFile(backup);
            return receipt;
        }

        private static bool VerifyDurationFiles(DurationChange pending, string path, string originalHash)
        {
            if (pending.Receipt != null && originalHash == pending.CandidateSha256)
                return true;
            if (originalHash != pending.OriginalSha256 || !File.Exists(path) ||
                MppCheckpointStorage.ReadContentDigest(path) != pending.CandidateSha256)
                throw new InvalidDataException("Исходный MPP или сохранённая копия с новой длительностью изменились.");
            return false;
        }

        internal (int Minutes, string ConflictCode) ReadPendingDurationDetails()
        {
            var pending = PendingDuration;
            if (pending?.RequestJson == null)
                throw new InvalidOperationException("В журнале нет сохранённого изменения длительности.");
            using var command = JsonDocument.Parse(pending.RequestJson);
            return (command.RootElement.GetProperty("durationMinutes").GetInt32(), pending.ConflictCode);
        }

        internal void DiscardDurationConflict()
        {
            var pending = PendingDuration;
            if (pending?.ConflictCode == null)
                throw new InvalidOperationException("В журнале нет отклонённого изменения длительности.");
            AttachDocument();
            document.VerifyStructuralSource(pending.OriginalCheckpoint);
            journal.DiscardDurationChange(pending.BatchId);
            DeleteTemporaryFile(files.DurationCandidatePath(pending.BatchId));
        }
    }
}
