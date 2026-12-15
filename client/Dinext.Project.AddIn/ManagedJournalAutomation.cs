using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    // Exposed only when the Windows acceptance runner explicitly supplies a configuration.
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ManagedJournalAutomation : StandardOleMarshalObject
    {
        private readonly MSP.Application application;
        private readonly ProjectJournalRibbon ribbon;
        private readonly ProbeConfiguration configuration;
        private readonly ProjectJournalConnection connection;
        private readonly TraceScenario trace;
        private ProjectJournalHost host;
        private ManagedTitleConflict conflict;

        internal ManagedJournalAutomation(MSP.Application application, ProjectJournalRibbon ribbon,
            string configurationPath, string token)
        {
            this.application = application;
            this.ribbon = ribbon;
            var path = Path.GetFullPath(configurationPath);
            configuration = new JavaScriptSerializer().Deserialize<ProbeConfiguration>(File.ReadAllText(path));
            var directory = Path.GetDirectoryName(path);
            var filename = configuration.BindVerifiedExport ? Path.GetFileName(configuration.VerifiedExportFileName) : "journal-probe.mpp";
            trace = new TraceScenario(Path.Combine(directory, filename),
                Path.Combine(directory, "journal-vsto.jsonl"), "journal-2019", null, null);
            connection = new ProjectJournalConnection
            {
                Site = "http://localhost:8000/",
                SiteId = configuration.SiteId, UserId = configuration.UserId,
                ProjectId = configuration.ProjectId, ProfileId = configuration.ProfileId,
                PlanId = configuration.BindVerifiedExport ? Guid.Empty : Guid.ParseExact(configuration.PlanId, "D"),
                OAuth = string.IsNullOrWhiteSpace(token) ? null : new JournalOAuthTokens
                    { AccessToken = token, ExpiresAtUtc = DateTimeOffset.MaxValue },
                TaskIds = configuration.TaskIds?.ToDictionary(item => int.Parse(item.Key, NumberStyles.None,
                    CultureInfo.InvariantCulture), item => item.Value),
            };
        }

        public string Open() => OpenCore(offline: false);

        public string OpenOffline() => OpenCore(offline: true);

        public string OpenOfflineWithoutTransport() => OpenCore(offline: true, blockTransport: true);

        public void RestoreTransport() => RequireHost().ProbeBlocksTransport = false;

        public string RefreshOnline()
        {
            var current = RequireHost();
            return current.Open(offline: false, confirmDirtySource: ConfirmSyntheticSource)
                ? current.Recovery.ToString() : "OnlineSnapshotUnavailable";
        }

        public void ShowGantt() => ShowPrimaryView(MSP.PjViewScreen.pjGantt);

        public void ShowTaskSheet() => ShowPrimaryView(MSP.PjViewScreen.pjTaskSheet);

        public void PinBeforeCheckpoint()
        {
            if (!configuration.Working || host != null || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic MPP before testing its initial checkpoint.");
            PinWorkingDocument(new ProjectJournalFiles(trace.PlanPath));
        }

        private void ShowPrimaryView(MSP.PjViewScreen screen)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic MPP to change its view.");
            ribbon.ApplyPrimaryView(screen);
        }

        private string OpenCore(bool offline, bool blockTransport = false)
        {
            if (host != null)
                throw new InvalidOperationException("The journal probe is already open.");
            if (configuration.Working)
            {
                var files = new ProjectJournalFiles(trace.PlanPath);
                if (!files.HasConnection && !offline)
                    PinWorkingDocument(files);
                host = ribbon.GetHost(files);
            }
            else
            {
                if (offline)
                    throw new InvalidOperationException("Use the working journal mode for an offline restart.");
                host = new ProjectJournalHost(application, connection, trace);
            }
            try
            {
                host.ProbeBlocksTransport = blockTransport;
                return host.Open(offline, ConfirmSyntheticSource) ? host.Recovery.ToString() : "OfflineSnapshotUnavailable";
            }
            catch
            {
                Detach();
                throw;
            }
        }

        private void PinWorkingDocument(ProjectJournalFiles files)
        {
            var project = application.ActiveProject;
            ProjectJournalView.RequireSupportedLayout(project);
            if (configuration.BindVerifiedExport)
            {
                var account = new JournalOAuthAccount { SiteId = connection.SiteId, UserId = connection.UserId };
                files.Save(ProjectJournalConnection.BindExport(project, files.PlanPath, connection.Site,
                    connection.OAuth, account), replace: false);
                return;
            }
            ProjectJournalConnection.RequireNewBinding(project, files.PlanPath);
            using var server = new ProjectJournalServer(connection);
            var authorized = server.GetSnapshot(connection);
            connection.PinNewDocument(project, authorized);
            files.Save(connection, replace: false);
        }

        public void Rename(int uniqueId, string title) => RequireHost().Rename(uniqueId, title);

        public void SetTaskType(int uniqueId, string typeId, string title) =>
            RequireHost().SetTaskType(uniqueId, string.IsNullOrEmpty(typeId) ? null : typeId, title);

        public int RenameMany(string text) => RequireHost().EditTasks(text);

        public string Save() => RequireHost().Save().Id.ToString("D");

        public string SavedHistory() => RequireHost().SavedHistory.ToString();

        public int UndoSavedTitles() => RequireHost().UndoSavedTitles();

        public int RedoSavedTitles() => RequireHost().RedoSavedTitles();

        public void SimulateInterruptedSave() => RequireHost().SaveWithInterruption();

        public string CreateTask(string title, string interruptAfter)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to test task creation.");
            var receipt = RequireHost().CreateTask(title, state =>
            {
                if (state == interruptAfter)
                    throw new IOException("Simulated interruption after task creation stage " + state);
            }, ConfirmSyntheticSource);
            return receipt == null ? "" : new JavaScriptSerializer().Serialize(new
            {
                BatchId = receipt.BatchId, receipt.CreatedTask.TaskId, receipt.CreatedTask.TaskUid, receipt.CreatedTask.Creation,
            });
        }

        public string DeleteSelectedTask(bool confirm, string interruptAfter)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to test task deletion.");
            var receipt = RequireHost().DeleteSelectedTask(_ => confirm, state =>
            {
                if (state == interruptAfter)
                    throw new IOException("Simulated interruption after task deletion stage " + state);
            }, ConfirmSyntheticSource);
            return receipt?.BatchId.ToString("D") ?? "";
        }

        public string AssignSelectedTask(int resourceUid, int minutes, bool confirm, string interruptAfter)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to test assignment.");
            var current = RequireHost();
            var receipt = current.AssignSelectedTask((_, options) => confirm
                ? (options.Choices.Single(choice => choice.ResourceUid == resourceUid), minutes)
                : ((Dinext.Project.Protocol.AssignmentChoice, int)?)null, state =>
            {
                if (state == interruptAfter)
                    throw new IOException("Simulated interruption after assignment stage " + state);
            }, ConfirmSyntheticSource);
            return ReportAssignment(current, receipt);
        }

        public string CheckRecoveredAssignmentCapacity()
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to check the recovered assignment.");
            string processed = "";
            RequireHost().CheckAssignmentCapacities((receipt, capacity) => processed = SerializeAssignment(receipt, capacity));
            return processed;
        }

        public string PendingAssignmentState() => RequireHost().PendingAssignment?.State.ToString() ?? "";

        public string PendingTaskCreationState() => RequireHost().PendingTaskCreation?.State.ToString() ?? "";

        public string PendingTaskDeletionState() => RequireHost().PendingTaskDeletion?.State.ToString() ?? "";

        public string MoveSelectedTask(int parentUid, int beforeUid, string interruptAfter)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to test a task move.");
            var parent = parentUid > 0 ? configuration.TaskIds[parentUid.ToString(CultureInfo.InvariantCulture)] : null;
            var before = beforeUid > 0 ? configuration.TaskIds[beforeUid.ToString(CultureInfo.InvariantCulture)] : null;
            return RequireHost().MoveSelectedTask((_, __) => (parent, before), state =>
            {
                if (state == interruptAfter)
                    throw new IOException("Simulated interruption after task move stage " + state);
            }, ConfirmSyntheticSource)?.BatchId.ToString("D") ?? "";
        }

        public string PendingTaskMoveState() => RequireHost().PendingTaskMove?.State.ToString() ?? "";

        public string ChangeSelectedDuration(int minutes)
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to test duration changes.");
            return RequireHost().ChangeSelectedDuration((_, __) => minutes,
                confirmDirtySource: ConfirmSyntheticSource)?.BatchId.ToString("D") ?? "";
        }

        public string PendingDurationState() => RequireHost().PendingDuration?.State.ToString() ?? "";

        public string PendingDurationConflict() => RequireHost().PendingDuration?.ConflictCode ?? "";

        public string SavedDurationContentDigest()
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to read its content digest.");
            return MppCheckpointStorage.ReadOpenContentDigest(trace.PlanPath);
        }

        public string PreviewDurationConflict() =>
            new JavaScriptSerializer().Serialize(RequireHost().PreviewDurationConflict());

        public string ResolveDurationConflict(bool useLocal, string interruptAfter)
        {
            var current = RequireHost();
            return current.ResolveDurationConflict(current.PreviewDurationConflict(), useLocal, ConfirmSyntheticSource, state =>
            {
                if (state == interruptAfter)
                    throw new IOException("Simulated interruption after duration resolution stage " + state);
            });
        }

        public string PendingAssignmentConflict() => RequireHost().PendingAssignment?.ConflictCode ?? "";

        public string PreviewAssignmentConflict() =>
            new JavaScriptSerializer().Serialize(RequireAssignmentHost().PreviewAssignmentConflict());

        public string ResolveAssignmentConflict(bool keepCurrent)
        {
            var current = RequireAssignmentHost();
            var preview = current.PreviewAssignmentConflict();
            return ReportAssignment(current, current.ResolveAssignmentConflict(preview, keepCurrent, ConfirmSyntheticSource));
        }

        public void DiscardAssignmentConflict()
        {
            var current = RequireAssignmentHost();
            var pending = current.PendingAssignment ?? throw new InvalidOperationException("There is no pending assignment.");
            current.DiscardAssignmentConflict(pending.BatchId);
        }

        private ProjectJournalHost RequireAssignmentHost()
        {
            if (!configuration.Working || !trace.MatchesPlan(application.ActiveProject?.FullName))
                throw new InvalidOperationException("Open the synthetic working MPP to resolve the assignment conflict.");
            return RequireHost();
        }

        private static string ReportAssignment(ProjectJournalHost current, Dinext.Project.Protocol.BatchReceipt receipt)
        {
            if (receipt == null)
                return "";
            string processed = "";
            current.CheckAssignmentCapacities((confirmed, capacity) =>
            {
                if (confirmed.BatchId == receipt.BatchId)
                    processed = SerializeAssignment(confirmed, capacity);
            });
            return processed;
        }

        private static string SerializeAssignment(Dinext.Project.Protocol.BatchReceipt receipt,
            Dinext.Project.Protocol.AssignmentCapacity capacity) =>
            new JavaScriptSerializer().Serialize(new { Receipt = receipt, Capacity = capacity });

        private bool ConfirmSyntheticSource() =>
            configuration.Working && trace.MatchesPlan(application.ActiveProject?.FullName);

        public string States() => string.Join(",", RequireHost().Edits.Select(edit => edit.State.ToString()));

        public string Freeze() => RequireHost().Freeze().BatchId.ToString("D");

        public string Deliver()
        {
            var delivery = RequireHost().Deliver();
            return string.IsNullOrEmpty(delivery.Code) ? delivery.Status.ToString() : $"{delivery.Status}/{delivery.Code}";
        }

        public void Confirm() => RequireHost().Confirm();

        public string PreviewConflict()
        {
            conflict = RequireHost().PreviewConflict();
            return new JavaScriptSerializer().Serialize(conflict.Entries);
        }

        public string ResolveConflict(string taskId, string selected, string correctedTitle)
        {
            if (conflict == null || !Enum.TryParse(selected, out TitleConflictResolution choice))
                throw new InvalidOperationException("Preview the conflict and choose a valid resolution.");
            var result = RequireHost().ResolveConflict(conflict, new[]
            {
                new ManagedTitleConflictChoice(taskId, choice,
                    choice == TitleConflictResolution.UseCorrected ? correctedTitle : null),
            });
            conflict = null;
            return result?.BatchId.ToString("D") ?? "";
        }

        public string ResolveTaskTypeConflict(string taskId, string selected, string correctedTypeId)
        {
            if (conflict == null || !Enum.TryParse(selected, out TitleConflictResolution choice))
                throw new InvalidOperationException("Preview the conflict and choose a valid resolution.");
            var result = RequireHost().ResolveConflict(conflict, new[]
            {
                new ManagedTitleConflictChoice(taskId, TitleConflictResolution.UseServer,
                    taskType: new ManagedTaskTypeConflictChoice(choice, string.IsNullOrEmpty(correctedTypeId) ? null : correctedTypeId)),
            });
            conflict = null;
            return result?.BatchId.ToString("D") ?? "";
        }

        public void DetachClosedDocument()
        {
            if (host?.OwnsOpenProject == true)
                throw new InvalidOperationException("Close the synthetic MPP before detaching its journal.");
            Detach();
        }

        private void Detach()
        {
            if (host == null)
                return;
            if (configuration.Working)
                ribbon.ReleaseHost(trace.PlanPath);
            else
                host.Dispose();
            host = null;
            conflict = null;
        }

        internal void Shutdown() => Detach();

        private ProjectJournalHost RequireHost() =>
            host ?? throw new InvalidOperationException("Open the synthetic MPP journal first.");

        public sealed class ProbeConfiguration
        {
            public string SiteId { get; set; }
            public string UserId { get; set; }
            public string ProjectId { get; set; }
            public string PlanId { get; set; }
            public string ProfileId { get; set; }
            public Dictionary<string, string> TaskIds { get; set; }
            public bool Working { get; set; }
            public bool BindVerifiedExport { get; set; }
            public string VerifiedExportFileName { get; set; }
        }
    }
}
