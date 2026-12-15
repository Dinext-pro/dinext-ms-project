using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Forms;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal BatchReceipt DeleteSelectedTask(Func<string, bool> confirm, Action<string> afterStage = null,
            Func<bool> confirmDirtySource = null)
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Удаление доступно в рабочем журнале Dinext.");
            if (session == null || Offline)
                Open(offline: false, confirmDirtySource: confirmDirtySource);

            var original = VerifySavedDocument();
            var target = document.SelectedTaskForDeletion();
            var uid = target.UniqueID;
            var taskId = connection.TaskIds[uid];
            var checkpoint = session.Checkpoint;
            document.VerifyStructuralSource(checkpoint);
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(original, snapshot.Snapshot);
            var batchId = Guid.NewGuid();
            var command = server.Run(() => server.Client.PrepareManagedTaskDeletionAsync(snapshot, taskId, batchId));

            var openFileSha = FileSha256(planPath);
            if (!confirm(target.Name) || !ConfirmSourceClose(confirmDirtySource))
                return null;
            if (!string.Equals(FileSha256(planPath), openFileSha, StringComparison.Ordinal) ||
                document.SelectedTaskForDeletion().UniqueID != uid)
                throw new InvalidDataException("Выбранная задача или файл MPP изменились во время подтверждения.");
            document.VerifyStructuralSource(checkpoint);
            var originalDigest = MppCheckpointStorage.ReadOpenContentDigest(planPath);

            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest)
                    throw new InvalidDataException("Рабочий MPP изменился после закрытия. Удаление остановлено.");
                journal.BeginTaskDeletion(batchId, uid, checkpoint, originalDigest, command);
                afterStage?.Invoke(nameof(TaskDeletionState.Prepared));
                var candidatePath = files.TaskDeletionCandidatePath(batchId);
                try
                {
                    var pending = journal.ReadPendingTaskDeletion();
                    var sealedCandidate = CreateDeletionCandidate(pending, candidatePath);
                    journal.SaveTaskDeletionCandidate(batchId, sealedCandidate, MppCheckpointStorage.ReadContentDigest(candidatePath));
                }
                catch
                {
                    journal.DiscardTaskDeletion(batchId);
                    DeleteTemporaryFile(candidatePath);
                    throw;
                }
                afterStage?.Invoke(nameof(TaskDeletionState.CandidateSaved));
                return ConfirmTaskDeletion(journal.ReadPendingTaskDeletion(), afterStage);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
        }

        private void RecoverTaskDeletion(bool offline, Func<bool> confirmDirtySource)
        {
            var pending = journal.ReadPendingTaskDeletion();
            if (pending == null)
                return;

            processingStructureChange = true;
            DisableEditing();
            try
            {
                if (pending.State == TaskDeletionState.Prepared)
                {
                    journal.DiscardTaskDeletion(pending.BatchId);
                    DeleteTemporaryFile(files.TaskDeletionCandidatePath(pending.BatchId));
                    return;
                }
                if (offline && pending.State != TaskDeletionState.ReceiptStored)
                    throw new InvalidOperationException("Удаление ждёт подтверждения. Подключитесь к Dinext и получите снимок в журнале.");
                CloseSourceForRecovery(pending, confirmDirtySource);
                try { ConfirmTaskDeletion(pending); }
                finally { ReopenLinkedPlan(); }
            }
            finally
            {
                processingStructureChange = false;
            }
        }

        private BatchReceipt ConfirmTaskDeletion(TaskDeletionEntry pending, Action<string> afterStage = null)
        {
            var path = files.TaskDeletionCandidatePath(pending.BatchId);
            var originalHash = MppCheckpointStorage.ReadContentDigest(planPath);
            if (originalHash != pending.OriginalSha256 && originalHash != pending.CandidateSha256)
                throw new InvalidDataException("Рабочий MPP изменился. Для восстановления удаления нужен файл из операции журнала.");
            if (originalHash != pending.CandidateSha256 &&
                (!File.Exists(path) || MppCheckpointStorage.ReadContentDigest(path) != pending.CandidateSha256))
                throw new InvalidDataException("Сохранённая копия MPP для восстановления удаления повреждена или отсутствует.");

            var receipt = pending.Receipt;
            if (receipt == null)
            {
                if (originalHash != pending.OriginalSha256)
                    throw new InvalidDataException("Исходная редакция MPP нужна до получения квитанции об удалении.");
                var outbox = new ManagedTaskDeletionOutbox(journal, server.Client,
                    token => server.Client.VerifyManagedIdentityAsync(connection.ProjectId, connection.PlanId,
                        connection.SiteId, connection.UserId, token));
                try { receipt = server.Run(() => outbox.SendAsync()); }
                catch
                {
                    if (journal.ReadTaskDeletion(pending.BatchId).State == TaskDeletionState.Discarded)
                        DeleteTemporaryFile(path);
                    throw;
                }
                pending = journal.ReadTaskDeletion(pending.BatchId);
                afterStage?.Invoke(nameof(TaskDeletionState.ReceiptStored));
            }

            var binding = RemainingTaskBinding(pending);
            if (originalHash != pending.CandidateSha256)
            {
                ReplaceWithConfirmedCandidate(pending.BatchId, path, pending.OriginalSha256, pending.CandidateSha256, "delete");
                afterStage?.Invoke("FileReplaced");
            }
            var backup = PlanReplacementPath(pending.BatchId, ".bak");
            if (!File.Exists(backup) || MppCheckpointStorage.ReadContentDigest(backup) != pending.OriginalSha256)
                throw new InvalidDataException("Резервная копия не совпадает с исходной редакцией. Файлы оставлены для сверки.");
            if (MppCheckpointStorage.ReadContentDigest(planPath) != pending.CandidateSha256)
                throw new InvalidDataException("Установленная редакция MPP изменилась. Резервная копия сохранена.");
            OpenPlan(planPath);
            using var verified = OpenStructuralDocument(planPath, binding, calendar: null);
            verified.VerifySavedCheckpoint(pending.CandidateCheckpoint);
            connection.TaskIds = binding.TaskIds;
            connection.CreatedTaskGenerations = WithoutTask(connection.CreatedTaskGenerations, pending.TaskUid);
            connection.ProtectedTaskText = binding.ProtectedText;
            connection.TypedProtectedTaskText = binding.TypedText;
            connection.TaskTypes = binding.Types;
            connection.CalendarFingerprint = verified.CalendarFingerprint;
            files.Save(connection, replace: true);
            journal.CompleteTaskDeletion(pending.BatchId, verified.ReadCheckpoint());
            DeleteTemporaryFile(path);
            DeleteTemporaryFile(backup);
            return receipt;
        }

        private PlanCheckpoint CreateDeletionCandidate(TaskDeletionEntry pending, string path,
            Action<MSP.Project> verifyNativeDraft = null)
        {
            var binding = RemainingTaskBinding(pending);
            CopyStructuralSource(planPath, path, pending.OriginalSha256);

            var deleting = false;
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, uid, value) =>
            {
                if (deleting && action == "Task.Delete" && uid == pending.TaskUid)
                {
                    deleting = false;
                    return false;
                }
                return saving?.CancelCommand(action, uid, value) ?? action != "Project.Close";
            });
            try
            {
                OpenPlan(path);
                string expectedFingerprint;
                string projectedCalendar;
                string projectedMetadata;
                using (var before = OpenStructuralDocument(path, CurrentTaskBinding(), connection.CalendarFingerprint))
                {
                    before.VerifySavedCheckpoint(pending.OriginalCheckpoint);
                    projectedCalendar = MppCalendarFingerprint.Capture(application.ActiveProject, pending.TaskUid);
                    projectedMetadata = ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject, pending.TaskUid);
                    expectedFingerprint = before.FingerprintAfterDeletion(binding.TaskIds, binding.Types, pending.TaskUid);
                    if (!ProjectJournalView.IsSinglePane(application.ActiveWindow))
                        guard.ApplyPrimaryView(MSP.PjViewScreen.pjGantt);
                    before.DeleteNativeTask(pending.TaskUid, () => deleting = true);
                    if (deleting)
                        throw new IOException("Project не подтвердил событие удаления выбранной задачи.");
                }

                PlanCheckpoint checkpoint;
                using (var after = OpenStructuralDocument(path, binding, projectedCalendar))
                {
                    if (after.FingerprintAfterDeletion(binding.TaskIds, binding.Types) != expectedFingerprint ||
                        ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject) != projectedMetadata)
                        throw new InvalidDataException("При удалении Project изменил данные оставшихся задач.");
                    verifyNativeDraft?.Invoke(application.ActiveProject);
                    saving = after;
                    checkpoint = after.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), after.Capture().Fingerprint));
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                using var reopened = OpenStructuralDocument(path, binding, projectedCalendar);
                reopened.VerifySavedCheckpoint(checkpoint);
                if (ManagedMppDocument.CaptureStructuralMetadata(application.ActiveProject) != projectedMetadata)
                    throw new InvalidDataException("Project изменил свойства MPP при сохранении копии.");
                return checkpoint;
            }
            finally
            {
                deleting = false;
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private void ReplaceWithConfirmedCandidate(Guid batchId, string path, string originalDigest, string candidateDigest,
            string operation)
        {
            var stage = PlanReplacementPath(batchId, ".tmp", operation);
            var backup = PlanReplacementPath(batchId, ".bak", operation);
            try
            {
                var candidateBytes = FileSha256(path);
                File.Copy(path, stage, overwrite: true);
                if (FileSha256(stage) != candidateBytes || MppCheckpointStorage.ReadContentDigest(stage) != candidateDigest)
                    throw new InvalidDataException("Копия MPP изменилась при подготовке к замене.");
                if (MppCheckpointStorage.ReadContentDigest(planPath) != originalDigest || File.Exists(backup))
                    throw new InvalidDataException("Рабочий MPP изменился перед заменой.");
                var originalBytes = FileSha256(planPath);
                File.Replace(stage, planPath, backup);
                if (FileSha256(backup) != originalBytes || FileSha256(planPath) != candidateBytes)
                    throw new InvalidDataException("Файлы MPP изменились во время замены. Резервная копия сохранена.");
            }
            finally { DeleteTemporaryFile(stage); }
        }

        private void CloseSourceForRecovery(TaskDeletionEntry pending, Func<bool> confirmDirtySource)
        {
            var candidate = pending.CandidateCheckpoint;
            var installed = pending.Receipt != null && ManagedMppDocument.HasCheckpointId(planPath, candidate);
            var binding = installed ? RemainingTaskBinding(pending) : CurrentTaskBinding();
            using var opened = OpenStructuralDocument(planPath, binding, installed ? null : connection.CalendarFingerprint);
            var expected = installed ? candidate : pending.OriginalCheckpoint;
            opened.VerifyStructuralSource(expected);
            if (!ConfirmSourceClose(confirmDirtySource))
                throw new OperationCanceledException("Рабочий MPP оставлен открытым. Удаление можно продолжить после проверки изменений.");
            opened.VerifyStructuralSource(expected);
            CloseLinkedPlan();
        }

        private bool ConfirmSourceClose(Func<bool> confirmDirtySource)
        {
            if (application.ActiveProject.Saved)
                return true;
            return confirmDirtySource?.Invoke() ?? MessageBox.Show(
                "Project сообщает о несохранённом состоянии. Продолжить с сохранённой редакцией MPP? Несохранённые изменения будут отброшены.",
                "Dinext", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private void CloseLinkedPlan()
        {
            CloseActivePlan(planPath);
            document?.Dispose();
            document = null;
        }

        private void ReopenLinkedPlan()
        {
            if (!HasPath(application.ActiveProject, planPath))
                OpenPlan(planPath);
        }

        private void OpenPlan(string path)
        {
            if (!application.FileOpenEx(Name: path, ReadOnly: false, NoAuto: true,
                    openPool: MSP.PjPoolOpen.pjDoNotOpenPool, IgnoreReadOnlyRecommended: true, DoNotLoadFromEnterprise: true) ||
                !HasPath(application.ActiveProject, path) || application.ActiveProject.ReadOnly)
                throw new IOException("Project не открыл нужный MPP для записи.");
        }

        private void CloseActivePlan(string path)
        {
            if (!HasPath(application.ActiveProject, path) ||
                !application.FileCloseEx(Save: MSP.PjSaveType.pjDoNotSave) ||
                application.Projects.Cast<MSP.Project>().Any(project => HasPath(project, path)))
                throw new IOException("Project не закрыл нужный MPP перед переходом между редакциями.");
        }

        private static bool HasPath(MSP.Project project, string path) =>
            string.Equals(project?.FullName, path, StringComparison.OrdinalIgnoreCase);

        private string PlanReplacementPath(Guid batchId, string extension, string operation = "delete") =>
            Path.Combine(Path.GetDirectoryName(planPath), ".dinext-" + operation + "-" + batchId.ToString("N") + extension);

        private ManagedMppDocument OpenStructuralDocument(string path,
            (Dictionary<int, string> TaskIds, Dictionary<int, string> ProtectedText, Dictionary<int, string> TypedText,
                ManagedMppTaskTypes Types) binding, string calendar) =>
            new ManagedMppDocument(application, path, connection.Scope(), binding.TaskIds, calendar, binding.ProtectedText,
                connection.TaskLookupFingerprint, binding.Types, binding.TypedText, connection.InitialScheduleFingerprint != null);

        private (Dictionary<int, string> TaskIds, Dictionary<int, string> ProtectedText, Dictionary<int, string> TypedText,
            ManagedMppTaskTypes Types) CurrentTaskBinding() =>
            (connection.TaskIds, connection.ProtectedTaskText, connection.TypedProtectedTaskText, connection.TaskTypes);

        private (Dictionary<int, string> TaskIds, Dictionary<int, string> ProtectedText, Dictionary<int, string> TypedText,
            ManagedMppTaskTypes Types) RemainingTaskBinding(TaskDeletionEntry pending)
        {
            var uid = pending.TaskUid;
            if (connection.TaskIds.TryGetValue(uid, out var mapped) ? mapped != pending.TaskId
                : connection.TaskIds.ContainsValue(pending.TaskId))
                throw new InvalidDataException("Привязка удаляемой задачи MPP изменилась.");

            var types = connection.TaskTypes;
            return (WithoutTask(connection.TaskIds, uid), WithoutTask(connection.ProtectedTaskText, uid),
                WithoutTask(connection.TypedProtectedTaskText, uid), types == null ? null : new ManagedMppTaskTypes
                {
                    Field = types.Field, Catalog = types.Catalog, Entries = types.Entries,
                    TaskUids = types.TaskUids.Where(item => item != uid).ToArray(),
                });
        }

        private static Dictionary<int, string> WithoutTask(Dictionary<int, string> values, int uid) =>
            values?.Where(pair => pair.Key != uid).ToDictionary(pair => pair.Key, pair => pair.Value);

        private static FileStream OpenPlanFile(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        private static void CopyStructuralSource(string source, string destination, string digest)
        {
            using (var input = OpenPlanFile(source))
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (MppCheckpointStorage.ReadContentDigest(destination) != digest)
                throw new InvalidDataException("Рабочий MPP изменился при создании копии.");
        }

        private static string FileSha256(string path)
        {
            using var input = OpenPlanFile(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        private static void DeleteTemporaryFile(string path)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not remove a Dinext task journal file: {0}", error.Message);
            }
        }
    }
}
