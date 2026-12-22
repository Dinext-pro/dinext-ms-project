using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal BatchReceipt AssignSelectedTask(Func<string, AssignmentOptions, (AssignmentChoice Choice, int Minutes)?> choose,
            Action<string> afterStage = null, Func<bool> confirmDirtySource = null)
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Назначение доступно в рабочем журнале Dinext.");
            if (connection.InitialArtifactSha256 != null && !connection.AssignmentResourcesVerified)
                throw new InvalidOperationException("Идентификаторы ресурсов MPP изменились при выдаче. Назначение в этом файле недоступно.");
            if (session == null && !Open(Offline, confirmDirtySource))
                throw new InvalidOperationException(ProjectJournalWindow.ExplainOfflineFailure(OfflineFailure));
            if (PendingAssignment != null)
                throw new InvalidOperationException("Откройте журнал, чтобы завершить сохранение назначения.");

            var queuedOffline = Offline;
            var original = VerifySavedDocument();
            var checkpoint = session.Checkpoint;
            var target = document.SelectedMappedTask();
            var uid = target.UniqueID;
            var taskId = connection.TaskIds[uid];
            document.VerifyStructuralSource(checkpoint);
            var snapshot = queuedOffline ? ReadOfflineAssignmentSnapshot() : GetAuthorizedSnapshot();
            VerifyTitles(original, snapshot.Snapshot);
            var options = queuedOffline
                ? snapshot.AssignmentOptions?.SingleOrDefault(option => option.TaskId == taskId)
                    ?? throw new InvalidOperationException("В сохранённом снимке нет разрешения на назначение для этой задачи.")
                : server.Run(() => server.Client.GetManagedAssignmentOptionsAsync(snapshot, taskId));
            var start = DateTime.ParseExact(options.Start, "s", CultureInfo.InvariantCulture);
            var finish = DateTime.ParseExact(options.Finish, "s", CultureInfo.InvariantCulture);
            if (options.TaskUid != uid || !Equals(target.Start, start) || !Equals(target.Finish, finish))
                throw new InvalidDataException("Даты или UID задачи в MPP расходятся с минутной редакцией Dinext.");
            if (options.Choices.Count == 0)
                throw new InvalidOperationException("На эти даты нет свободной пары ресурса и роли в команде проекта.");

            var openFileSha = FileSha256(planPath);
            var selected = choose(target.Name, options);
            if (selected == null || !ConfirmSourceClose(confirmDirtySource))
                return null;
            var (choice, minutes) = selected.Value;
            if (!options.Choices.Contains(choice) || minutes <= 0)
                throw new InvalidOperationException("Выберите предложенный ресурс и укажите трудозатраты в минутах.");
            if (queuedOffline && choice.ResourceBinding == null)
                throw new InvalidOperationException("Получите новый снимок Dinext с привязкой ресурса.");
            if (queuedOffline && ReadOfflineAssignmentSnapshot().ServerTime != snapshot.ServerTime)
                throw new InvalidOperationException("Снимок Dinext изменился. Повторите выбор ресурса.");
            if (FileSha256(planPath) != openFileSha || document.SelectedMappedTask().UniqueID != uid)
                throw new InvalidDataException("Задача или MPP изменились во время выбора ресурса.");
            document.VerifyStructuralSource(checkpoint);
            var originalDigest = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var batchId = Guid.NewGuid();
            var path = files.AssignmentCandidatePath(batchId);
            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest)
                    throw new InvalidDataException("Рабочий MPP изменился после закрытия.");
                journal.BeginAssignment(batchId, checkpoint, originalDigest, queuedOffline);
                afterStage?.Invoke(nameof(AssignmentState.Prepared));
                try
                {
                    var (candidate, assignment) = CreateAssignmentCandidate(path, checkpoint, originalDigest,
                        options.TaskUid, choice.ResourceUid, start, finish, minutes);
                    var command = ExchangeClient.PrepareManagedAssignment(snapshot, options.ScheduleRevisionId, batchId,
                        Guid.NewGuid(), taskId, choice.RoleId, start, finish, assignment, choice.ResourceBinding);
                    journal.SaveAssignmentCandidate(batchId, candidate, MppCheckpointStorage.ReadContentDigest(path), command);
                }
                catch
                {
                    journal.DiscardAssignment(batchId);
                    DeleteTemporaryFile(path);
                    throw;
                }
                afterStage?.Invoke(nameof(AssignmentState.CandidateSaved));
                if (!queuedOffline)
                    return ConfirmAssignment(journal.ReadPendingAssignment(), afterStage);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
            Open(offline: true, confirmDirtySource: confirmDirtySource);
            return null;
        }

        private ManagedPlanSnapshot ReadOfflineAssignmentSnapshot()
        {
            if (authority == null)
                throw new InvalidOperationException(ProjectJournalWindow.ExplainOfflineFailure(null));
            if (!authority.TryRestore(journal, connection.Scope(), out var snapshot, out _, out var reason,
                    connection.ProfileId, document.TaskTypes != null))
                throw new InvalidOperationException(ProjectJournalWindow.ExplainOfflineFailure(reason));
            return snapshot;
        }

        internal void CheckAssignmentCapacities(Action<BatchReceipt, AssignmentCapacity> report)
        {
            if (journal == null || Offline)
                return;
            foreach (var receipt in journal.ReadAssignmentsAwaitingCapacity())
            {
                AssignmentCapacity capacity;
                try { capacity = server.Run(() => server.Client.GetAssignmentCapacityAsync(receipt.Assignment.AssignmentId)); }
                catch (ExchangeException error) when (error.StatusCode == 403 && error.HasServerCode &&
                    error.Code == "assignment_not_accessible")
                {
                    journal.CompleteAssignmentCapacityCheck(receipt.BatchId);
                    continue;
                }
                report(receipt, capacity);
                journal.CompleteAssignmentCapacityCheck(receipt.BatchId);
            }
        }

        internal void DiscardAssignmentConflict(Guid batchId)
        {
            var pending = RequireAssignmentConflict(batchId);
            journal.DiscardAssignment(batchId);
            DeleteTemporaryFile(files.AssignmentCandidatePath(pending.BatchId));
        }

        internal AssignmentConflictPreview PreviewAssignmentConflict() =>
            ReadAssignmentConflict(RequireAssignmentConflict());

        internal BatchReceipt ResolveAssignmentConflict(AssignmentConflictPreview preview, bool keepCurrent,
            Func<bool> confirmDirtySource = null)
        {
            var pending = RequireAssignmentConflict(preview.BatchId);
            var current = ReadAssignmentConflict(pending);
            var saved = current.CurrentAssignment;
            if (saved == null || current.CurrentScheduleRevisionId != preview.CurrentScheduleRevisionId ||
                current.CurrentRevision != preview.CurrentRevision ||
                saved.AssignmentId != preview.CurrentAssignment?.AssignmentId || saved.Version != preview.CurrentAssignment?.Version ||
                (keepCurrent ? !current.CanUseCurrent : !current.CanUseLocal))
                throw new InvalidOperationException("Назначение или редакция Dinext изменились. Откройте конфликт заново.");

            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(document.Capture(), snapshot.Snapshot);
            if (snapshot.Snapshot.Revision != current.CurrentRevision)
                throw new InvalidOperationException("Редакция Dinext изменилась. Откройте конфликт заново.");
            if (!ConfirmSourceClose(confirmDirtySource))
                return null;
            document.VerifyStructuralSource(pending.OriginalCheckpoint);
            if (MppCheckpointStorage.ReadOpenContentDigest(planPath) != pending.OriginalSha256)
                throw new InvalidDataException("Рабочий MPP изменился после создания черновика.");

            var start = DateTime.ParseExact(saved.Start, "s", CultureInfo.InvariantCulture);
            var finish = DateTime.ParseExact(saved.Finish, "s", CultureInfo.InvariantCulture);
            var minutes = keepCurrent ? saved.WorkMinutes : current.LocalWorkMinutes;
            var batchId = Guid.NewGuid();
            var path = files.AssignmentCandidatePath(batchId);
            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                try
                {
                    var (candidate, native) = CreateAssignmentCandidate(path, pending.OriginalCheckpoint, pending.OriginalSha256,
                        saved.TaskUid, saved.ResourceUid, start, finish, minutes);
                    var command = ExchangeClient.PrepareManagedAssignmentResolution(snapshot, current, pending.RequestJson,
                        batchId, Guid.NewGuid(), keepCurrent, native);
                    journal.ResolveAssignmentConflict(pending.BatchId, batchId, candidate,
                        MppCheckpointStorage.ReadContentDigest(path), command);
                }
                catch
                {
                    DeleteTemporaryFile(path);
                    throw;
                }
                var receipt = ConfirmAssignment(journal.ReadPendingAssignment());
                Offline = false;
                return receipt;
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
        }

        private AssignmentConflictPreview ReadAssignmentConflict(AssignmentEntry pending) =>
            server.Run(() => server.Client.GetAssignmentConflictAsync(connection.ProjectId, connection.PlanId,
                pending.BatchId, pending.RequestJson));

        private AssignmentEntry RequireAssignmentConflict(Guid? batchId = null)
        {
            if (files == null || processingStructureChange || !HasPath(application.ActiveProject, planPath))
                throw new InvalidOperationException("Откройте рабочий MPP, к которому относится черновик назначения.");
            OpenLocal();
            AttachDocument();
            var pending = PendingAssignment;
            if (pending?.ConflictCode == null || (batchId.HasValue && pending.BatchId != batchId.Value))
                throw new InvalidOperationException("В журнале нет отклонённого черновика назначения.");
            document.VerifyStructuralSource(pending.OriginalCheckpoint);
            return pending;
        }

        private void RecoverAssignment(bool offline, Func<bool> confirmDirtySource)
        {
            var pending = journal.ReadPendingAssignment();
            if (pending == null || pending.ConflictCode != null)
                return;
            if (offline && pending.QueuedOffline &&
                (pending.State == AssignmentState.CandidateSaved || pending.State == AssignmentState.Submitted))
                return;
            processingStructureChange = true;
            DisableEditing();
            try
            {
                if (pending.State == AssignmentState.Prepared)
                {
                    journal.DiscardAssignment(pending.BatchId);
                    DeleteTemporaryFile(files.AssignmentCandidatePath(pending.BatchId));
                    return;
                }
                if (offline && pending.State != AssignmentState.ReceiptStored)
                    throw new InvalidOperationException("Назначение ждёт подтверждения Dinext. Подключитесь к журналу.");

                var installed = pending.Receipt != null &&
                    ManagedMppDocument.HasCheckpointId(planPath, pending.CandidateCheckpoint);
                var checkpoint = installed ? pending.CandidateCheckpoint : pending.OriginalCheckpoint;
                using (var source = OpenStructuralDocument(planPath, CurrentTaskBinding(), connection.CalendarFingerprint))
                {
                    source.VerifyStructuralSource(checkpoint);
                    if (!ConfirmSourceClose(confirmDirtySource))
                        throw new OperationCanceledException("Рабочий MPP оставлен открытым. Назначение ждёт восстановления.");
                    source.VerifyStructuralSource(checkpoint);
                }
                CloseLinkedPlan();
                try { ConfirmAssignment(pending); }
                catch (ExchangeException error) when (pending.QueuedOffline &&
                    journal.ReadAssignment(pending.BatchId)?.ConflictCode == error.Code) { }
                finally { ReopenLinkedPlan(); }
            }
            finally { processingStructureChange = false; }
        }

        private BatchReceipt ConfirmAssignment(AssignmentEntry pending, Action<string> afterStage = null)
        {
            var path = files.AssignmentCandidatePath(pending.BatchId);
            var originalHash = MppCheckpointStorage.ReadContentDigest(planPath);
            var installed = originalHash == pending.CandidateSha256;
            if (!installed && (originalHash != pending.OriginalSha256 || !File.Exists(path) ||
                MppCheckpointStorage.ReadContentDigest(path) != pending.CandidateSha256))
                throw new InvalidDataException("Исходный MPP или копия с назначением изменились. Требуется сверка.");

            var receipt = pending.Receipt;
            if (receipt == null)
            {
                if (installed)
                    throw new InvalidDataException("Для установки копии с назначением требуется квитанция Dinext.");
                using var assignmentServer = CreateServer(TimeSpan.FromSeconds(30));
                var outbox = new ManagedAssignmentOutbox(journal, assignmentServer.Client,
                    token => assignmentServer.Client.VerifyManagedIdentityAsync(connection.ProjectId, connection.PlanId,
                        connection.SiteId, connection.UserId, token));
                try { receipt = assignmentServer.Run(() => outbox.SendAsync()); }
                catch
                {
                    if (journal.ReadAssignment(pending.BatchId).State == AssignmentState.Discarded)
                        DeleteTemporaryFile(path);
                    throw;
                }
                pending = journal.ReadAssignment(pending.BatchId);
                afterStage?.Invoke(nameof(AssignmentState.ReceiptStored));
            }

            const string operation = "assign";
            if (!installed)
            {
                ReplaceWithConfirmedCandidate(pending.BatchId, path, pending.OriginalSha256, pending.CandidateSha256, operation);
                afterStage?.Invoke("FileReplaced");
            }
            var backup = PlanReplacementPath(pending.BatchId, ".bak", operation);
            if (!File.Exists(backup) || MppCheckpointStorage.ReadContentDigest(backup) != pending.OriginalSha256 ||
                MppCheckpointStorage.ReadContentDigest(planPath) != pending.CandidateSha256)
                throw new InvalidDataException("MPP или резервная копия расходятся с журналом. Файлы сохранены для сверки.");

            OpenPlan(planPath);
            using var verified = OpenStructuralDocument(planPath, CurrentTaskBinding(), connection.CalendarFingerprint);
            verified.VerifySavedCheckpoint(pending.CandidateCheckpoint);
            verified.VerifyConfirmedAssignment(receipt.Assignment);
            journal.CompleteAssignment(pending.BatchId, verified.ReadCheckpoint());
            DeleteTemporaryFile(path);
            DeleteTemporaryFile(backup);
            if (pending.SourceConflictBatchId is Guid sourceId)
                DeleteTemporaryFile(files.AssignmentCandidatePath(sourceId));
            return receipt;
        }

        private (PlanCheckpoint Checkpoint, NativeAssignment Assignment) CreateAssignmentCandidate(string path,
            PlanCheckpoint source, string sourceDigest, int taskUid, int resourceUid, DateTime start, DateTime finish, int minutes,
            Action<MSP.Project> verifyNativeDraft = null)
        {
            CopyStructuralSource(planPath, path, sourceDigest);
            var adding = false;
            int? settingWork = null;
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, uid, field) =>
            {
                if (adding && action == "Assignment.New")
                {
                    adding = false;
                    return false;
                }
                if (settingWork.HasValue && uid == settingWork && action == "Assignment.Change" &&
                    field is MSP.PjAssignmentField assignmentField && assignmentField == MSP.PjAssignmentField.pjAssignmentWork)
                {
                    settingWork = null;
                    return false;
                }
                return saving?.CancelCommand(action, uid, field) ?? action != "Project.Close";
            });
            var binding = CurrentTaskBinding();
            var calendar = connection.CalendarFingerprint;
            try
            {
                OpenPlan(path);
                string savedMetadata;
                PlanCheckpoint checkpoint;
                MppAssignmentAddition addition;
                var observeLinkedProperties = new Dictionary<string, (string Before, string After)>();
                using (var candidate = OpenStructuralDocument(path, binding, calendar))
                {
                    candidate.VerifySavedCheckpoint(source);
                    var plan = application.ActiveProject;
                    var metadata = ManagedMppDocument.CaptureStructuralMetadata(plan, linkedProjections: observeLinkedProperties);
                    var summary = plan.ProjectSummaryTask;
                    var fields = new[] { MSP.PjField.pjTaskWork, MSP.PjField.pjTaskCost };
                    var originalTotals = fields.ToDictionary(field => field, summary.GetField);
                    try
                    {
                        addition = candidate.AddNativeAssignment(taskUid, resourceUid, start, finish, minutes,
                            () => adding = true, uid => { adding = false; settingWork = uid; });
                    }
                    finally
                    {
                        adding = false;
                        settingWork = null;
                    }
                    candidate.VerifyAssignmentAddition(addition, source.Fingerprint);
                    VerifyAssignmentMetadata(metadata, observeLinkedProperties);
                    // Project refreshes its linked summary properties on disk when the plan is saved.
                    var projectedTotals = fields.ToDictionary(field => application.FieldConstantToFieldName(field),
                        field => (originalTotals[field], summary.GetField(field)), StringComparer.Ordinal);
                    savedMetadata = ManagedMppDocument.CaptureStructuralMetadata(plan, linkedProjections: projectedTotals);
                    verifyNativeDraft?.Invoke(plan);
                    saving = candidate;
                    checkpoint = candidate.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), candidate.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenStructuralDocument(path, binding, calendar);
                reopened.VerifySavedCheckpoint(checkpoint);
                var assignment = reopened.VerifyAssignmentAddition(addition, source.Fingerprint);
                VerifyAssignmentMetadata(savedMetadata, observeLinkedProperties);
                return (checkpoint, assignment);
            }
            finally
            {
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private void VerifyAssignmentMetadata(string expected,
            IReadOnlyDictionary<string, (string Before, string After)> observedProperties)
        {
            if (ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject, linkedProjections: observedProperties) != expected)
                throw new InvalidDataException("При назначении ресурса Project изменил другие свойства MPP.");
        }
    }
}
