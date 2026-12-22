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
        private PlanCheckpoint SaveNativeDraft()
        {
            if (processingStructureChange)
                throw new InvalidOperationException("Дождитесь проверки текущей правки Dinext.");
            if (session == null && !Open(offline: true))
                Open(offline: false);
            if (HasPendingNativeChange)
                throw new InvalidOperationException("Завершите отправку предыдущей правки в журнале Dinext.");

            var current = RequireSession(verifyProtectedFields: false);
            var checkpoint = current.Checkpoint;
            var persisted = document.ReadCheckpoint(requireCalendar: false, verifyProtectedFields: false);
            if (persisted == null || persisted.Id != checkpoint.Id || persisted.Fingerprint != checkpoint.Fingerprint)
                throw new InvalidDataException("Сохранённый MPP изменился. Откройте связанный файл заново.");
            var digest = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var (baseline, before) = document.ReadNativeBaseline(checkpoint);
            var after = NativePlanShape.Read(application.ActiveProject);
            var oldIds = new HashSet<int>(before.Rows.Select(task => task.Uid));
            var newIds = new HashSet<int>(after.Rows.Select(task => task.Uid));
            var added = newIds.Except(oldIds).ToArray();
            var removed = oldIds.Except(newIds).ToArray();

            if (added.Length == 1 && removed.Length == 0)
                StageNativeCreation(added[0], baseline, checkpoint, digest);
            else if (removed.Length == 1 && added.Length == 0)
                StageNativeDeletion(removed[0], baseline, checkpoint, digest);
            else if (added.Length != 0 || removed.Length != 0)
                throw UnsupportedNativeEdit();
            else if (!before.Rows.Select(row => (row.Uid, row.Parent)).SequenceEqual(after.Rows.Select(row => (row.Uid, row.Parent))))
                StageNativeMove(before, after, baseline, checkpoint, digest);
            else if (!before.Assignments.SequenceEqual(after.Assignments))
            {
                var assignments = after.Assignments.Where(row => before.Assignments.All(old => old.Uid != row.Uid)).ToArray();
                if (assignments.Length != 1 || after.Assignments.Length != before.Assignments.Length + 1)
                    throw UnsupportedNativeEdit();
                StageNativeAssignment(assignments[0], baseline, checkpoint, digest);
            }
            else
            {
                var durations = after.Rows.Zip(before.Rows, (row, old) => (Row: row, Old: old))
                    .Where(pair => !pair.Old.Summary && pair.Row.Duration != pair.Old.Duration).ToArray();
                if (durations.Length == 1 && durations[0].Row.Duration is int minutes)
                    StageNativeDuration(durations[0].Row.Uid, minutes, baseline, checkpoint, digest);
                else
                {
                    document.VerifyProtectedFields();
                    document.VerifyUnchangedNativeMetadata();
                    if (MppCheckpointStorage.ReadOpenContentDigest(planPath) != digest)
                        throw new InvalidDataException("Рабочий MPP изменился во время проверки.");
                    if (durations.Length != 0 || !current.TryRecordNativeTaskEdits())
                        throw UnsupportedNativeEdit();
                    return current.Save();
                }
            }
            return checkpoint;
        }

        private static InvalidOperationException UnsupportedNativeEdit() => new InvalidOperationException(
            "Изменения MPP не прошли проверку Dinext. Отмените непроверенные правки или сохраните одну операцию графика за раз.");

        private void StageNativeCreation(int uid, ManagedTitleDocumentState baseline, PlanCheckpoint checkpoint, string digest)
        {
            var plan = application.ActiveProject;
            var added = plan.Tasks.get_UniqueID(uid);
            var title = added.Name;
            if (string.IsNullOrWhiteSpace(title))
                throw new InvalidOperationException("Введите название задачи.");
            ManagedMppDocument.VerifyUnscheduledTask(plan, uid, title);
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(baseline, snapshot.Snapshot);
            if (!snapshot.CanWriteProject || !snapshot.EffectiveProfile.Profile.AllowTaskCreation)
                throw new ExchangeException(403, "task_creation_disabled");
            var batchId = Guid.NewGuid();
            var clientId = Guid.NewGuid();
            var binding = BindingWithCreatedTask(uid, clientId.ToString("D"));
            var verify = document.VerifyNativeCandidate(binding.TaskIds, binding.Types);
            var path = files.TaskCreationCandidatePath(batchId);
            StageNativeCandidate(path, digest, () => journal.BeginTaskCreation(batchId, clientId, title, checkpoint, digest),
                () =>
                {
                    var (taskUid, candidateDigest) = CreateProvisionalTask(journal.ReadTaskCreation(batchId), path, verify);
                    if (taskUid != uid)
                        throw UnsupportedNativeEdit();
                    var request = server.Run(() =>
                        server.Client.PrepareManagedTaskCreationAsync(snapshot, uid, clientId, title, batchId));
                    journal.SaveTaskCreationCandidate(batchId, candidateDigest, request);
                }, () => journal.DiscardTaskCreation(batchId));
        }

        private void StageNativeDeletion(int uid, ManagedTitleDocumentState baseline, PlanCheckpoint checkpoint, string digest)
        {
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(baseline, snapshot.Snapshot);
            var batchId = Guid.NewGuid();
            var taskId = connection.TaskIds[uid];
            var request = server.Run(() => server.Client.PrepareManagedTaskDeletionAsync(snapshot, taskId, batchId));
            var path = files.TaskDeletionCandidatePath(batchId);
            StageNativeCandidate(path, digest, () => journal.BeginTaskDeletion(batchId, uid, checkpoint, digest, request),
                () =>
                {
                    var pending = journal.ReadPendingTaskDeletion();
                    var binding = RemainingTaskBinding(pending);
                    var verify = document.VerifyNativeCandidate(binding.TaskIds, binding.Types);
                    var candidate = CreateDeletionCandidate(pending, path, verify);
                    journal.SaveTaskDeletionCandidate(batchId, candidate, MppCheckpointStorage.ReadContentDigest(path));
                }, () => journal.DiscardTaskDeletion(batchId));
        }

        private void StageNativeDuration(int uid, int minutes, ManagedTitleDocumentState baseline, PlanCheckpoint checkpoint, string digest)
        {
            var taskId = connection.TaskIds[uid];
            var snapshot = Offline ? ReadOfflineAssignmentSnapshot() : GetAuthorizedSnapshot();
            VerifyTitles(baseline, snapshot.Snapshot);
            var options = snapshot.DurationOptions;
            if (options == null || !options.EditableTaskIds.Contains(taskId) || minutes <= 0)
                throw new InvalidOperationException("Снимок Dinext не разрешает указанную длительность задачи.");
            if (options.ScheduleRevisionId != connection.CurrentScheduleRevisionId)
                throw new InvalidOperationException("Минутная редакция изменилась. Откройте актуальный рабочий MPP из Dinext.");
            var batchId = Guid.NewGuid();
            var path = files.DurationCandidatePath(batchId);
            var verify = document.VerifyNativeCandidate(connection.TaskIds, document.TaskTypes);
            StageNativeCandidate(path, digest, () => journal.BeginDurationChange(batchId, checkpoint, digest), () =>
            {
                var (candidate, request) = CreateDurationCandidate(path, batchId, planPath, connection, checkpoint,
                    digest, snapshot, uid, minutes, verify);
                journal.SaveDurationCandidate(batchId, candidate, MppCheckpointStorage.ReadContentDigest(path), request);
            }, () => journal.DiscardDurationChange(batchId));
        }

        private void StageNativeAssignment((int Uid, int Task, int Resource, int? Minutes) added,
            ManagedTitleDocumentState baseline, PlanCheckpoint checkpoint, string digest)
        {
            if (connection.InitialArtifactSha256 != null && !connection.AssignmentResourcesVerified)
                throw new InvalidOperationException("В выданном MPP не подтверждена привязка ресурсов.");
            if (!(added.Minutes is int minutes) || minutes <= 0)
                throw new InvalidOperationException("Укажите плановые трудозатраты назначения в целых минутах.");
            var taskId = connection.TaskIds[added.Task];
            var snapshot = Offline ? ReadOfflineAssignmentSnapshot() : GetAuthorizedSnapshot();
            VerifyTitles(baseline, snapshot.Snapshot);
            var options = Offline ? snapshot.AssignmentOptions?.SingleOrDefault(item => item.TaskId == taskId)
                : server.Run(() => server.Client.GetManagedAssignmentOptionsAsync(snapshot, taskId));
            if (options == null || options.TaskUid != added.Task || options.ScheduleRevisionId != connection.CurrentScheduleRevisionId)
                throw new InvalidOperationException("Минутная редакция или права назначения изменились. Получите новый снимок Dinext.");
            var choices = options.Choices.Where(choice => choice.ResourceUid == added.Resource).ToArray();
            if (choices.Length != 1 || Offline && choices[0].ResourceBinding == null)
                throw new InvalidOperationException("Для ресурса нужна одна действующая роль команды проекта и подтверждённая привязка.");
            var selected = choices[0];
            var start = DateTime.ParseExact(options.Start, "s", CultureInfo.InvariantCulture);
            var finish = DateTime.ParseExact(options.Finish, "s", CultureInfo.InvariantCulture);
            var batchId = Guid.NewGuid();
            var path = files.AssignmentCandidatePath(batchId);
            var verify = document.VerifyNativeCandidate(connection.TaskIds, document.TaskTypes);
            StageNativeCandidate(path, digest, () => journal.BeginAssignment(batchId, checkpoint, digest, queuedOffline: Offline), () =>
            {
                var (candidate, assignment) = CreateAssignmentCandidate(path, checkpoint, digest,
                    added.Task, added.Resource, start, finish, minutes, verify);
                if (assignment.UniqueId != added.Uid)
                    throw UnsupportedNativeEdit();
                var request = ExchangeClient.PrepareManagedAssignment(snapshot, options.ScheduleRevisionId, batchId,
                    Guid.NewGuid(), taskId, selected.RoleId, start, finish, assignment, selected.ResourceBinding);
                journal.SaveAssignmentCandidate(batchId, candidate, MppCheckpointStorage.ReadContentDigest(path), request);
            }, () => journal.DiscardAssignment(batchId));
        }

        private void StageNativeMove(NativePlanShape before, NativePlanShape after, ManagedTitleDocumentState baseline,
            PlanCheckpoint checkpoint, string digest)
        {
            var original = before.Rows.ToDictionary(row => row.Uid);
            if (after.Rows.Any(row => row.Wbs != original[row.Uid].Wbs &&
                (original[row.Uid].Wbs != original[row.Uid].Outline || row.Wbs != row.Outline)))
                throw UnsupportedNativeEdit();
            var changedParents = after.Rows.Where(row => original[row.Uid].Parent != row.Parent).Select(row => row.Uid).ToArray();
            if (changedParents.Length > 1)
                throw UnsupportedNativeEdit();
            var available = changedParents.Length == 1 ? changedParents : FindSiblingMove(before, after);
            if (available.Length == 0)
                throw UnsupportedNativeEdit();
            var uid = available.Length == 1 ? available[0] : SelectNativeMove(available);
            var parent = after.Rows.Single(row => row.Uid == uid).Parent;
            var siblings = after.Rows.Where(row => row.Parent == parent).Select(row => row.Uid).ToArray();
            var index = Array.IndexOf(siblings, uid);
            var parentId = parent.HasValue ? connection.TaskIds[parent.Value] : null;
            var nextId = index + 1 < siblings.Length ? connection.TaskIds[siblings[index + 1]] : null;
            var snapshot = GetAuthorizedSnapshot();
            VerifyTitles(baseline, snapshot.Snapshot);
            if (snapshot.TaskMoveScheduleRevisionId == null || snapshot.TaskMoveScheduleRevisionId != connection.CurrentScheduleRevisionId)
                throw new InvalidOperationException("Снимок Dinext не разрешает перенос в этой минутной редакции.");
            var batchId = Guid.NewGuid();
            var preview = server.Run(() => server.Client.PreviewManagedTaskMoveAsync(snapshot, batchId, connection.TaskIds[uid], parentId, nextId));
            var path = files.TaskMoveCandidatePath(batchId);
            var verify = document.VerifyNativeCandidate(connection.TaskIds, document.TaskTypes, compareMove: true);
            StageNativeCandidate(path, digest, () => journal.BeginTaskMove(batchId, checkpoint, digest), () =>
            {
                var (candidate, request) = CreateTaskMoveCandidate(path, checkpoint, digest, uid, parentId, nextId, preview, verify);
                journal.SaveTaskMoveCandidate(batchId, candidate, MppCheckpointStorage.ReadContentDigest(path), request);
            }, () => journal.DiscardTaskMove(batchId));
        }

        private int SelectNativeMove(int[] available)
        {
            var selected = application.ActiveSelection?.Tasks?.Cast<MSP.Task>().Where(task => task != null).ToArray();
            if (selected?.Length == 1 && available.Contains(selected[0].UniqueID))
                return selected[0].UniqueID;
            throw new InvalidOperationException("Выберите перенесённую строку задачи в Project и повторите сохранение.");
        }

        private static int[] FindSiblingMove(NativePlanShape before, NativePlanShape after)
        {
            var old = before.Rows.ToLookup(row => row.Parent, row => row.Uid);
            var changed = after.Rows.ToLookup(row => row.Parent, row => row.Uid)
                .Where(group => !group.SequenceEqual(old[group.Key])).Take(2).ToArray();
            if (changed.Length != 1)
                return Array.Empty<int>();

            var original = old[changed[0].Key].ToArray();
            var moved = changed[0].ToArray();
            var firstChange = 0;
            while (original[firstChange] == moved[firstChange])
                firstChange++;
            return new[] { original[firstChange], moved[firstChange] }
                .Where(uid => original.Where(id => id != uid).SequenceEqual(moved.Where(id => id != uid))).ToArray();
        }

        private void StageNativeCandidate(string path, string digest, Action prepare, Action save, Action discard)
        {
            var sourceWindow = application.ActiveWindow;
            processingStructureChange = true;
            try
            {
                prepare();
                try
                {
                    save();
                }
                catch
                {
                    discard();
                    DeleteTemporaryFile(path);
                    throw;
                }
                finally { sourceWindow.Activate(); }

                if (MppCheckpointStorage.ReadOpenContentDigest(planPath) != digest)
                    throw new InvalidDataException("Рабочий MPP поменялся во время проверки. Правка сохранена для сверки в журнале.");
                // The private candidate and its immutable command are durable before Project closes the live draft.
                CloseLinkedPlan();
                DisableEditing();
                ReopenLinkedPlan();
            }
            finally { processingStructureChange = false; }
        }
    }
}
