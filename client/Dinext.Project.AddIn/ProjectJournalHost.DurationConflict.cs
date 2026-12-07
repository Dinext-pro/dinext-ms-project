using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost
    {
        internal DurationConflictPreview PreviewDurationConflict()
        {
            var rejected = ReadRejectedDuration();
            return WithDurationAccess(() => server.Run(() => server.Client.GetDurationConflictAsync(
                connection.ProjectId, connection.PlanId, rejected.BatchId, rejected.RequestJson)));
        }

        internal string DurationConflictTaskTitle(DurationConflictPreview conflict)
        {
            var uid = connection.TaskIds.Single(pair => pair.Value == conflict.TaskId).Key;
            return Tasks().Single(task => task.Key == uid).Value;
        }

        internal string ResolveDurationConflict(DurationConflictPreview preview, bool useLocal,
            Func<bool> confirmDirtySource = null, Action<string> afterStage = null)
        {
            var rejected = ReadRejectedDuration();
            if (rejected.BatchId != preview.BatchId || useLocal && !preview.CanUseLocal)
                throw new ExchangeException(409, "duration_conflict_changed");
            var mpp = WithDurationAccess(() => server.Run(() => server.Client.PrepareDurationConflictMppAsync(
                connection.ProjectId, connection.PlanId, preview, Guid.NewGuid(), rejected.RequestJson)));
            var status = ReadDurationMppStatus(mpp);
            if (status.State != "ready")
                return status.State;
            var (source, bytes) = WithDurationAccess(() => server.Run(() =>
                server.Client.DownloadDurationConflictMppAsync(connection.ProjectId, mpp, status)));
            if (!ConfirmSourceClose(confirmDirtySource))
                return "cancelled";
            document.VerifyStructuralSource(rejected.OriginalCheckpoint);
            var view = application.ActiveWindow.TopPane.View().Screen;

            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                var resolution = StageDurationResolution(rejected, preview, mpp, status, source, bytes, useLocal, view);
                afterStage?.Invoke("ResolutionStored");
                InstallDurationResolution(rejected, resolution, afterStage);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }

            Open(offline: false, confirmDirtySource: confirmDirtySource);
            return PendingDuration == null ? "ready" : "recalculated_pending";
        }

        private DurationChange ReadRejectedDuration()
        {
            if (files == null || processingStructureChange)
                throw new InvalidOperationException("Откройте рабочий MPP с журналом Dinext.");
            OpenLocal();
            var rejected = PendingDuration;
            if (rejected?.ConflictCode == null || rejected.Resolution != null)
                throw new InvalidOperationException("В журнале нет изменения длительности, ожидающего выбора редакции.");
            AttachDocument();
            document.VerifyStructuralSource(rejected.OriginalCheckpoint);
            VerifyDurationFiles(rejected, files.DurationCandidatePath(rejected.BatchId),
                MppCheckpointStorage.ReadOpenContentDigest(planPath));
            return rejected;
        }

        private DurationConflictMppStatus ReadDurationMppStatus(DurationConflictMpp mpp) =>
            WithDurationAccess(() => server.Run(() =>
                server.Client.GetDurationConflictMppStatusAsync(connection.ProjectId, connection.PlanId, mpp)));

        private T WithDurationAccess<T>(Func<T> action)
        {
            try { return action(); }
            catch (ExchangeException error) when (error.StatusCode == 403 || error.StatusCode == 404)
            {
                // A failed export or a missing file only invalidates offline authority if plan access was lost.
                try
                {
                    if (!GetAuthorizedSnapshot().CanWriteProject)
                        InvalidateAuthority();
                }
                catch (Exception verification) when (verification is ExchangeException || verification is InvalidDataException ||
                    verification is HttpRequestException || verification is TaskCanceledException) { }
                throw;
            }
        }

        private DurationConflictResolution StageDurationResolution(DurationChange rejected, DurationConflictPreview preview,
            DurationConflictMpp mpp, DurationConflictMppStatus status, WorkingMppSource source, byte[] bytes, bool useLocal,
            MSP.PjViewScreen view)
        {
            if (MppCheckpointStorage.ReadContentDigest(planPath) != rejected.OriginalSha256)
                throw new InvalidDataException("Рабочий MPP изменился после закрытия.");
            var id = Guid.NewGuid();
            var currentPath = files.DurationCurrentPath(id);
            var candidatePath = files.DurationCandidatePath(id);
            try
            {
                using (var output = new FileStream(currentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(flushToDisk: true);
                }
                var downloadedDigest = MppCheckpointStorage.ReadContentDigest(bytes);
                var (binding, snapshot, checkpoint) = WithDurationAccess(() =>
                    SealCurrentDurationMpp(currentPath, source, downloadedDigest, view));
                RemapDurationTaskGenerations(binding, snapshot.Snapshot, useLocal ? preview.TaskId : null);
                var digest = MppCheckpointStorage.ReadContentDigest(currentPath);
                PlanCheckpoint recalculated = null;
                string recalculatedSha256 = null;
                string command = null;
                if (useLocal && preview.LocalMinutes != preview.CurrentMinutes)
                {
                    var uid = binding.TaskIds.Single(pair => pair.Value == preview.TaskId).Key;
                    if (snapshot.DurationOptions?.EditableTaskIds.Contains(preview.TaskId) != true ||
                        snapshot.DurationOptions.ScheduleRevisionId != mpp.ScheduleRevisionId)
                        throw new ExchangeException(409, "duration_conflict_changed");
                    (recalculated, command) = CreateDurationCandidate(candidatePath, id, currentPath, binding,
                        checkpoint, digest, snapshot, uid, preview.LocalMinutes);
                    recalculatedSha256 = MppCheckpointStorage.ReadContentDigest(candidatePath);
                }
                if (ReadDurationMppStatus(mpp).ArtifactSha256 != status.ArtifactSha256)
                    throw new ExchangeException(409, "duration_conflict_changed");
                files.SaveDurationBinding(id, binding);
                var resolution = new DurationConflictResolution(id, mpp.ScheduleRevisionId, mpp.SourceRevision, mpp.ExportId,
                    status.ArtifactSha256, checkpoint, digest, recalculated, recalculatedSha256, command);
                journal.StageDurationConflictResolution(rejected.BatchId, resolution);
                return resolution;
            }
            catch
            {
                if (PendingDuration?.Resolution?.Id != id)
                {
                    DeleteTemporaryFile(currentPath);
                    DeleteTemporaryFile(candidatePath);
                    DeleteTemporaryFile(files.DurationBindingPath(id));
                }
                throw;
            }
        }

        private void RemapDurationTaskGenerations(ProjectJournalConnection binding, ProjectSnapshot current, string localTaskId)
        {
            if (connection.CreatedTaskGenerations == null || connection.CreatedTaskGenerations.Count == 0)
                return;
            var original = connection.CreatedTaskGenerations.ToDictionary(pair => connection.TaskIds[pair.Key], pair => pair.Value);
            var observed = current.Tasks.ToDictionary(task => task.TaskId, task => task.Creation);
            if (localTaskId != null && original.TryGetValue(localTaskId, out var previous) &&
                (!observed.TryGetValue(localTaskId, out var generation) || previous != generation))
                throw new InvalidDataException("Задача была заменена в Dinext. Выберите текущую редакцию, чтобы открыть её в MPP.");
            binding.CreatedTaskGenerations = binding.TaskIds
                .Where(pair => original.ContainsKey(pair.Value) && observed.TryGetValue(pair.Value, out var generation) &&
                    !string.IsNullOrEmpty(generation))
                .ToDictionary(pair => pair.Key, pair => observed[pair.Value]);
        }

        private (ProjectJournalConnection Binding, ManagedPlanSnapshot Snapshot, PlanCheckpoint Checkpoint)
            SealCurrentDurationMpp(string path, WorkingMppSource source, string contentSha256, MSP.PjViewScreen view)
        {
            ManagedMppDocument saving = null;
            using var guard = new ProjectEventTrace(application, project => HasPath(project, path), (_, action, uid, value) =>
                saving?.CancelCommand(action, uid, value) ?? action != "Project.Close");
            try
            {
                OpenPlan(path);
                var (binding, snapshot) = connection.BindCurrentExport(application.ActiveProject, path, server, source, contentSha256);
                // Carry the supported working view into the replacement file before sealing it.
                guard.ApplyPrimaryView(view);
                ProjectJournalView.RequireSupportedLayout(application.ActiveProject);
                PlanCheckpoint checkpoint;
                using (var current = OpenBoundDocument(path, binding))
                {
                    saving = current;
                    var initial = current.TaskTypes == null ? current.Capture() : current.InitializeVerifiedTaskTypes(snapshot.TaskTypes);
                    VerifyTitles(initial, snapshot.Snapshot);
                    checkpoint = current.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), initial.Fingerprint), enableProperties: true);
                    saving = null;
                }
                CloseActivePlan(path);
                OpenPlan(path);
                ProjectJournalView.RequireSupportedLayout(application.ActiveProject);
                using var reopened = OpenBoundDocument(path, binding);
                reopened.VerifySavedCheckpoint(checkpoint);
                return (binding, snapshot, checkpoint);
            }
            finally
            {
                saving = null;
                if (HasPath(application.ActiveProject, path))
                    CloseActivePlan(path);
            }
        }

        private void RecoverDurationResolution(bool offline, Func<bool> confirmDirtySource)
        {
            var rejected = PendingDuration;
            var resolution = rejected?.Resolution;
            if (resolution == null)
                return;
            var observed = MppCheckpointStorage.ReadOpenContentDigest(planPath);
            var installed = observed == resolution.CurrentSha256;
            var binding = installed ? LoadDurationBinding(resolution) : connection;
            var checkpoint = installed ? resolution.CurrentCheckpoint : rejected.OriginalCheckpoint;
            using var original = OpenBoundDocument(planPath, binding);
            original.VerifyStructuralSource(checkpoint);
            if (!installed && offline)
                return;
            if (!ConfirmSourceClose(confirmDirtySource))
                throw new OperationCanceledException("Выбранная редакция сохранена в журнале. Закройте несохранённые правки, чтобы применить её.");
            original.VerifyStructuralSource(checkpoint);
            if (!installed && !RecheckDurationResolution(rejected, resolution))
                return;
            processingStructureChange = true;
            try
            {
                CloseLinkedPlan();
                DisableEditing();
                InstallDurationResolution(rejected, resolution);
            }
            finally
            {
                try { ReopenLinkedPlan(); }
                finally { processingStructureChange = false; }
            }
        }

        private bool RecheckDurationResolution(DurationChange rejected, DurationConflictResolution resolution)
        {
            var source = new DurationConflictMpp
            {
                ExportId = resolution.ExportId, ScheduleRevisionId = resolution.ScheduleRevisionId,
                SourceRevision = resolution.SourceRevision,
            };
            try
            {
                var status = ReadDurationMppStatus(source);
                if (status.State != "ready")
                    return false;
                if (status.ArtifactSha256 != resolution.ArtifactSha256)
                    throw new ExchangeException(409, "duration_conflict_source_mismatch");
                return true;
            }
            catch (ExchangeException error) when (error.StatusCode == 403 || error.StatusCode == 404 ||
                error.Code == "duration_conflict_changed" || error.Code == "export_profile_changed" ||
                error.Code == "export_artifact_corrupt")
            {
                VerifyDurationFiles(rejected, files.DurationCandidatePath(rejected.BatchId),
                    MppCheckpointStorage.ReadOpenContentDigest(planPath));
                journal.ResetDurationConflictResolution(rejected.BatchId, resolution.Id, rejected.OriginalCheckpoint);
                DeleteTemporaryFile(files.DurationCurrentPath(resolution.Id));
                DeleteTemporaryFile(files.DurationCandidatePath(resolution.Id));
                DeleteTemporaryFile(files.DurationBindingPath(resolution.Id));
                if (error.StatusCode == 403)
                    throw;
                return false;
            }
        }

        private ProjectJournalConnection LoadDurationBinding(DurationConflictResolution resolution)
        {
            var binding = files.LoadDurationBinding(resolution.Id);
            if (!connection.OwnsSamePlan(binding) || binding.OAuth != null ||
                binding.InitialScheduleRevisionId != resolution.ScheduleRevisionId)
                throw new InvalidDataException("Привязка актуального MPP отличается от журнала.");
            return binding;
        }

        private void InstallDurationResolution(DurationChange rejected, DurationConflictResolution resolution,
            Action<string> afterStage = null)
        {
            var binding = LoadDurationBinding(resolution);
            var current = files.DurationCurrentPath(resolution.Id);
            var candidate = files.DurationCandidatePath(resolution.Id);
            if (resolution.RecalculatedSha256 != null &&
                MppCheckpointStorage.ReadContentDigest(candidate) != resolution.RecalculatedSha256)
                throw new InvalidDataException("Пересчитанный MPP изменился после сохранения решения.");
            const string operation = "duration-resolution";
            if (MppCheckpointStorage.ReadContentDigest(planPath) != resolution.CurrentSha256)
            {
                ReplaceWithConfirmedCandidate(resolution.Id, current, rejected.OriginalSha256, resolution.CurrentSha256, operation);
                afterStage?.Invoke("ResolutionFileReplaced");
            }
            var backup = PlanReplacementPath(resolution.Id, ".bak", operation);
            if (MppCheckpointStorage.ReadContentDigest(backup) != rejected.OriginalSha256)
                throw new InvalidDataException("Резервная копия рабочего MPP расходится с журналом.");

            OpenPlan(planPath);
            using var opened = OpenBoundDocument(planPath, binding);
            opened.VerifySavedCheckpoint(resolution.CurrentCheckpoint);
            binding.OAuth = connection.OAuth;
            files.Save(binding, replace: true);
            journal.CompleteDurationConflictResolution(rejected.BatchId, resolution.Id, opened.ReadCheckpoint());
            server.Dispose();
            connection = binding;
            server = CreateServer();
            DeleteTemporaryFile(files.DurationCandidatePath(rejected.BatchId));
            DeleteTemporaryFile(files.DurationBindingPath(resolution.Id));
            DeleteTemporaryFile(current);
            DeleteTemporaryFile(backup);
        }
    }
}
