using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal BatchReceipt CreateTask(string title, Action<string> afterStage = null,
            Func<bool> confirmDirtySource = null)
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Создание доступно в рабочем журнале Dinext.");
            if (string.IsNullOrWhiteSpace(title))
                throw new ArgumentException("Введите название задачи.", nameof(title));
            if (session == null || Offline)
                Open(offline: false, confirmDirtySource: confirmDirtySource);

            var original = VerifySavedDocument();
            var checkpoint = session.Checkpoint;
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(original, snapshot.Snapshot);
            if (!snapshot.CanWriteProject || !snapshot.EffectiveProfile.Profile.AllowTaskCreation)
                throw new ExchangeException(403, "task_creation_disabled");
            document.VerifyStructuralSource(checkpoint);
            if (!ConfirmSourceClose(confirmDirtySource))
                return null;
            document.VerifyStructuralSource(checkpoint);
            var originalDigest = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var batchId = Guid.NewGuid();
            var clientTaskId = Guid.NewGuid();
            var candidate = files.TaskCreationCandidatePath(batchId);

            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest)
                    throw new InvalidDataException("Рабочий MPP изменился после закрытия. Создание остановлено.");
                journal.BeginTaskCreation(batchId, clientTaskId, title, checkpoint, originalDigest);
                afterStage?.Invoke(nameof(TaskCreationState.Prepared));
                try
                {
                    var pending = journal.ReadTaskCreation(batchId);
                    var (uid, digest) = CreateProvisionalTask(pending, candidate);
                    VerifyCreationCandidate(candidate, digest);
                    var request = server.Run(() =>
                        server.Client.PrepareManagedTaskCreationAsync(snapshot, uid, clientTaskId, title, batchId));
                    journal.SaveTaskCreationCandidate(batchId, digest, request);
                }
                catch
                {
                    journal.DiscardTaskCreation(batchId);
                    DeleteTemporaryFile(candidate);
                    throw;
                }
                afterStage?.Invoke(nameof(TaskCreationState.CandidateSaved));
                return ConfirmTaskCreation(journal.ReadTaskCreation(batchId), afterStage);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
        }

        private void RecoverTaskCreation(bool offline, Func<bool> confirmDirtySource)
        {
            var pending = journal.ReadPendingTaskCreation();
            if (pending == null)
                return;

            processingStructureChange = true;
            DisableEditing();
            try
            {
                if (pending.State == TaskCreationState.Prepared)
                {
                    journal.DiscardTaskCreation(pending.BatchId);
                    DeleteTemporaryFile(files.TaskCreationCandidatePath(pending.BatchId));
                    return;
                }
                if (offline && pending.State != TaskCreationState.ReceiptStored)
                    throw new InvalidOperationException("Создание ждёт подтверждения. Подключитесь к Dinext и откройте журнал.");
                CloseCreationSourceForRecovery(pending, confirmDirtySource);
                try { ConfirmTaskCreation(pending); }
                finally { ReopenLinkedPlan(); }
            }
            finally
            {
                processingStructureChange = false;
            }
        }

        private (int TaskUid, string Digest) CreateProvisionalTask(TaskCreationEntry pending, string path,
            Action<MSP.Project> verifyNativeDraft = null)
        {
            CopyStructuralSource(planPath, path, pending.OriginalSha256);
            var allowNew = false;
            int? setupUid = null;
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, uid, value) =>
            {
                if (allowNew && action == "Task.New")
                {
                    allowNew = false;
                    return false;
                }
                if (setupUid.HasValue && uid == setupUid &&
                    (action == "Task.Change" || action == "Task.Name" && Equals(value, pending.Title)))
                    return false;
                return saving?.CancelCommand(action, uid, value) ?? action != "Project.Close";
            });
            try
            {
                OpenPlan(path);
                var native = application.ActiveProject;
                var metadata = ManagedMppDocument.CaptureStructuralMetadata(native);
                int taskUid;
                using (var before = OpenStructuralDocument(path, CurrentTaskBinding(), connection.CalendarFingerprint))
                {
                    before.VerifySavedCheckpoint(pending.OriginalCheckpoint);
                    allowNew = true;
                    var added = before.AppendUnscheduledTask(pending.Title, uid => setupUid = uid);
                    setupUid = null;
                    if (allowNew)
                        throw new IOException("Project не подтвердил событие создания задачи.");
                    before.VerifyTasksBeforeAppend(added, pending.OriginalCheckpoint.Fingerprint, metadata);
                    taskUid = added.UniqueID;
                }

                var binding = BindingWithCreatedTask(taskUid, pending.ClientTaskId.ToString("D"));
                PlanCheckpoint checkpoint;
                string calendar;
                using (var after = OpenStructuralDocument(path, binding, calendar: null))
                {
                    calendar = after.CalendarFingerprint;
                    verifyNativeDraft?.Invoke(application.ActiveProject);
                    saving = after;
                    checkpoint = after.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), after.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenStructuralDocument(path, binding, calendar);
                reopened.VerifySavedCheckpoint(checkpoint);
                ManagedMppDocument.VerifyUnscheduledTask(application.ActiveProject, taskUid, pending.Title);
                if (ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject, taskUid) != metadata)
                    throw new InvalidDataException("Project изменил свойства MPP при сохранении новой задачи.");
                return (taskUid, MppCheckpointStorage.ReadOpenContentDigest(path));
            }
            finally
            {
                allowNew = false;
                setupUid = null;
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private BatchReceipt ConfirmTaskCreation(TaskCreationEntry pending, Action<string> afterStage = null)
        {
            var originalHash = MppCheckpointStorage.ReadContentDigest(planPath);
            var installed = pending.ConfirmedSha256 != null && originalHash == pending.ConfirmedSha256;
            if (!installed && originalHash != pending.OriginalSha256)
                throw new InvalidDataException("Рабочий MPP изменился. Для восстановления создания нужен файл из операции журнала.");
            var provisional = files.TaskCreationCandidatePath(pending.BatchId);
            var receipt = pending.Receipt;
            if (receipt == null)
            {
                var outbox = new ManagedTaskCreationOutbox(journal, server.Client,
                    token => server.Client.VerifyManagedIdentityAsync(connection.ProjectId, connection.PlanId,
                        connection.SiteId, connection.UserId, token));
                VerifyCreationCandidate(provisional, pending.CandidateSha256);
                try { receipt = server.Run(() => outbox.SendAsync()); }
                catch
                {
                    if (journal.ReadTaskCreation(pending.BatchId).State == TaskCreationState.Discarded)
                        DeleteTemporaryFile(provisional);
                    throw;
                }
                pending = journal.ReadTaskCreation(pending.BatchId);
                afterStage?.Invoke(nameof(TaskCreationState.ReceiptStored));
            }

            var created = receipt.CreatedTask ?? throw new InvalidDataException("Квитанция не содержит идентификатора новой задачи.");
            var mapped = files.TaskCreationCandidatePath(pending.BatchId, mapped: true);
            if (pending.ConfirmedCheckpoint == null)
            {
                VerifyCreationCandidate(provisional, pending.CandidateSha256);
                // A previous attempt can stop after saving this private file but before recording its digest.
                DeleteTemporaryFile(mapped);
                var (checkpoint, digest) = CreateMappedTaskCandidate(pending, created, provisional, mapped);
                VerifyCreationCandidate(mapped, digest);
                journal.SaveConfirmedTaskCreationCandidate(pending.BatchId, checkpoint, digest);
                pending = journal.ReadTaskCreation(pending.BatchId);
                afterStage?.Invoke("MappedCandidateSaved");
            }

            if (!installed)
            {
                VerifyCreationCandidate(mapped, pending.ConfirmedSha256);
                ReplaceWithConfirmedCandidate(pending.BatchId, mapped, pending.OriginalSha256, pending.ConfirmedSha256, "create");
                afterStage?.Invoke("FileReplaced");
            }
            var backup = PlanReplacementPath(pending.BatchId, ".bak", "create");
            if (!File.Exists(backup) || MppCheckpointStorage.ReadContentDigest(backup) != pending.OriginalSha256)
                throw new InvalidDataException("Резервная копия не совпадает с исходной редакцией. Файлы оставлены для сверки.");
            VerifyCreationCandidate(planPath, pending.ConfirmedSha256);
            OpenPlan(planPath);
            var binding = BindingWithCreatedTask(created.TaskUid, created.TaskId);
            using var verified = OpenStructuralDocument(planPath, binding, calendar: null);
            verified.VerifySavedCheckpoint(pending.ConfirmedCheckpoint);
            ManagedMppDocument.VerifyUnscheduledTask(application.ActiveProject, created.TaskUid, pending.Title);
            var generations = new Dictionary<int, string>(connection.CreatedTaskGenerations ?? new Dictionary<int, string>());
            if (generations.TryGetValue(created.TaskUid, out var stored) && stored != created.Creation)
                throw new InvalidDataException("Поколение привязанной задачи не совпадает с квитанцией.");
            generations[created.TaskUid] = created.Creation;
            connection.TaskIds = binding.TaskIds;
            connection.CreatedTaskGenerations = generations;
            connection.ProtectedTaskText = binding.ProtectedText;
            connection.TypedProtectedTaskText = binding.TypedText;
            connection.TaskTypes = binding.Types;
            connection.CalendarFingerprint = verified.CalendarFingerprint;
            files.Save(connection, replace: true);
            journal.CompleteTaskCreation(pending.BatchId, verified.ReadCheckpoint());
            DeleteTemporaryFile(provisional);
            DeleteTemporaryFile(mapped);
            DeleteTemporaryFile(backup);
            return receipt;
        }

        private (PlanCheckpoint Checkpoint, string Digest) CreateMappedTaskCandidate(
            TaskCreationEntry pending, CreatedTask created, string source, string path)
        {
            CopyStructuralSource(source, path, pending.CandidateSha256);
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, uid, value) =>
                saving?.CancelCommand(action, uid, value) ?? action != "Project.Close");
            try
            {
                OpenPlan(path);
                ManagedMppDocument.VerifyUnscheduledTask(application.ActiveProject, created.TaskUid, pending.Title);
                var binding = BindingWithCreatedTask(created.TaskUid, created.TaskId);
                var metadata = ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject);
                PlanCheckpoint checkpoint;
                string calendar;
                using (var document = OpenStructuralDocument(path, binding, calendar: null))
                {
                    calendar = document.CalendarFingerprint;
                    saving = document;
                    checkpoint = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), document.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenStructuralDocument(path, binding, calendar);
                reopened.VerifySavedCheckpoint(checkpoint);
                ManagedMppDocument.VerifyUnscheduledTask(application.ActiveProject, created.TaskUid, pending.Title);
                if (ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject) != metadata)
                    throw new InvalidDataException("Project изменил свойства MPP при сохранении привязки задачи.");
                return (checkpoint, MppCheckpointStorage.ReadOpenContentDigest(path));
            }
            finally
            {
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private void CloseCreationSourceForRecovery(TaskCreationEntry pending, Func<bool> confirmDirtySource)
        {
            var installed = pending.ConfirmedSha256 != null &&
                MppCheckpointStorage.ReadOpenContentDigest(planPath) == pending.ConfirmedSha256;
            var created = pending.Receipt?.CreatedTask;
            var binding = installed ? BindingWithCreatedTask(created.TaskUid, created.TaskId) : CurrentTaskBinding();
            var expected = installed ? pending.ConfirmedCheckpoint : pending.OriginalCheckpoint;
            using var opened = OpenStructuralDocument(planPath, binding, installed ? null : connection.CalendarFingerprint);
            opened.VerifyStructuralSource(expected);
            if (!ConfirmSourceClose(confirmDirtySource))
                throw new OperationCanceledException("Рабочий MPP оставлен открытым. Создание можно продолжить после проверки изменений.");
            opened.VerifyStructuralSource(expected);
            CloseLinkedPlan();
        }

        private (Dictionary<int, string> TaskIds, Dictionary<int, string> ProtectedText, Dictionary<int, string> TypedText,
            ManagedMppTaskTypes Types) BindingWithCreatedTask(int uid, string taskId)
        {
            if (connection.TaskIds.TryGetValue(uid, out var previousId) ? previousId != taskId :
                connection.TaskIds.ContainsValue(taskId))
                throw new InvalidDataException("UID или ID новой задачи уже используется в привязке MPP.");

            var native = application.ActiveProject;
            var taskIds = new Dictionary<int, string>(connection.TaskIds) { [uid] = taskId };
            var types = connection.TaskTypes;
            if (types != null && types.GetTypeId(native.Tasks.get_UniqueID(uid)) != null)
                throw new InvalidDataException("Project присвоил новой задаче тип вне журнала.");
            if (types != null && !types.Contains(uid))
                types = new ManagedMppTaskTypes
                {
                    Field = types.Field, Catalog = types.Catalog, Entries = types.Entries,
                    TaskUids = types.TaskUids.Append(uid).ToArray(),
                };
            var observedPlain = ManagedMppDocument.CaptureTaskText(native);
            if (types == null)
            {
                VerifyCreatedTaskText(connection.ProtectedTaskText, observedPlain, uid);
                return (taskIds, observedPlain, null, null);
            }
            var typed = ManagedMppDocument.CaptureTaskText(native, types);
            VerifyCreatedTaskText(connection.TypedProtectedTaskText, typed, uid);
            var plain = new Dictionary<int, string>(connection.ProtectedTaskText) { [uid] = observedPlain[uid] };
            return (taskIds, plain, typed, types);
        }

        private static void VerifyCreatedTaskText(IReadOnlyDictionary<int, string> previous,
            IReadOnlyDictionary<int, string> observed, int uid)
        {
            if (previous == null || observed.Count != previous.Count + (previous.ContainsKey(uid) ? 0 : 1) ||
                !observed.ContainsKey(uid) ||
                previous.Any(pair => !observed.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw new InvalidDataException("Поля существующих задач MPP изменились во время создания.");
        }

        private static void VerifyCreationCandidate(string path, string sha)
        {
            if (sha == null || !File.Exists(path) || MppCheckpointStorage.ReadContentDigest(path) != sha)
                throw new InvalidDataException("Редакция MPP для восстановления создания повреждена или отсутствует.");
        }
    }
}
