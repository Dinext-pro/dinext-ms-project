using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunTaskAssignment(MSP.Application app, string path, object service, string mode,
        Dictionary<string, object> config, List<string> proof)
    {
        var minutes = config.TryGetValue("AssignmentWorkMinutes", out var configuredMinutes) ? (int)configuredMinutes : 120;
        var phases = mode.Split('-');
        var phase = phases[2];
        var restarting = phase == "resume";
        var stage = phases[3];
        var offlineDraft = stage.StartsWith("Offline", StringComparison.Ordinal);
        var taskUid = (int)config["AssignmentTaskUid"];
        var resourceUid = (int)config["AssignmentResourceUid"];
        var directory = Path.GetDirectoryName(path);
        var shapePath = Path.Combine(directory, "assignment-original-schedule.json");
        var proofPath = Path.Combine(directory, "assignment-receipt.json");
        var serializer = new JavaScriptSerializer();
        MSP.Task Task() => Ready(() => app.ActiveProject.Tasks.get_UniqueID(taskUid));
        int Count() => Task().Assignments.Count;
        string Shape() => serializer.Serialize(app.ActiveProject.Tasks.Cast<MSP.Task>().Where(row => row != null)
            .Select(row => new
            {
                row.UniqueID, row.Name, row.Manual, row.OutlineLevel, row.Start, row.Finish, row.Duration,
                row.Predecessors, row.ActualWork, row.BaselineStart, row.BaselineFinish,
            }).ToArray());
        void Select() => Check(app.SelectRow(Task().ID, false), "selected the task in Project", proof);

        void Assign()
        {
            Select();
            CheckCapacity((string)Call(service, "AssignSelectedTask", resourceUid, minutes, true, ""));
        }

        Dictionary<string, object> CheckCapacity(string result)
        {
            var response = serializer.Deserialize<Dictionary<string, object>>(result);
            var receipt = (Dictionary<string, object>)response["Receipt"];
            var assignment = (Dictionary<string, object>)receipt["Assignment"];
            Check(Guid.TryParse((string)receipt["BatchId"], out _) && Convert.ToInt32(receipt["Applied"]) == 1 &&
                Convert.ToInt32(assignment["TaskUid"]) == taskUid && Convert.ToInt32(assignment["ResourceUid"]) == resourceUid &&
                Convert.ToInt32(assignment["WorkMinutes"]) == minutes, "Dinext returned the exact assignment receipt", proof);
            var capacity = (Dictionary<string, object>)response["Capacity"];
            var days = ((System.Collections.IEnumerable)capacity["Days"]).Cast<object>();
            if (config.TryGetValue("ExpectedAssignedHours", out var assignedHours))
            {
                var day = (Dictionary<string, object>)days.Single();
                Check(Convert.ToDecimal(day["CapacityHours"]) == 8 && Convert.ToDecimal(day["AssignedHours"]) ==
                    Convert.ToDecimal(assignedHours) && Convert.ToDecimal(day["ExcessHours"]) == Convert.ToDecimal(assignedHours) - 8,
                    "Project read the overload after saving the assignment", proof);
            }
            else
                Check(!days.Any(), "Project confirmed the assignment at capacity without a warning", proof);
            File.WriteAllText(proofPath, result);
            return assignment;
        }

        if (phase == "draft")
        {
            Check((string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" && Count() == 0,
                "started a new Project process with the protected snapshot and blocked HTTP transport", proof);
            Select();
            Check((string)Call(service, "AssignSelectedTask", resourceUid, minutes, true, "") == "" &&
                (string)Call(service, "PendingAssignmentState") == "CandidateSaved" &&
                Count() == 0 && Shape() == File.ReadAllText(shapePath),
                "saved the offline draft while the working MPP held the original schedule", proof);
            return;
        }

        if (!restarting)
        {
            Check(app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt),
                "selected the built-in single-pane Gantt", proof);
            var fixture = app.ActiveProject;
            fixture.GetType().InvokeMember("RemoveFileProperties", BindingFlags.SetProperty, null, fixture,
                new object[] { false });
            Check(app.FileSave() && (string)Call(service, "Open") == "Unchanged" && Count() == 0,
                "bound the original synthetic schedule to localhost", proof);
            File.WriteAllText(shapePath, Shape());
            if (offlineDraft)
                return;
            Select();
            Check((string)Call(service, "AssignSelectedTask", resourceUid, minutes, false, "") == "" && Count() == 0 &&
                Shape() == File.ReadAllText(shapePath), "canceling the choice leaves the MPP unchanged", proof);

            if (stage == "Normal")
                Assign();
            else
            {
                Reject("Simulated interruption after assignment stage " + stage,
                    () => Call(service, "AssignSelectedTask", resourceUid, minutes, true, stage));
                Check(Count() == (stage == "FileReplaced" ? 1 : 0) && Shape() == File.ReadAllText(shapePath),
                    "the interrupted phase left the expected saved MPP", proof);
                return;
            }
        }
        else
        {
            if (offlineDraft)
            {
                Check((string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" &&
                    (string)Call(service, "PendingAssignmentState") == "CandidateSaved" &&
                    (string)Call(service, "CheckRecoveredAssignmentCapacity") == "" &&
                    Count() == 0 && Shape() == File.ReadAllText(shapePath),
                    "the offline draft survived closing Project with the original MPP intact", proof);
                Call(service, "RestoreTransport");
            }
            if (stage == "CandidateSaved")
            {
                Reject("Назначение ждёт подтверждения", () => Call(service, "OpenOffline"));
                Check(Count() == 0, "the unconfirmed candidate did not change the MPP offline", proof);
            }
            var recoverOffline = stage == "ReceiptStored" || stage == "FileReplaced";
            if (recoverOffline)
                Check((string)Call(service, "OpenOffline") == "OfflineSnapshotUnavailable" && Count() == 1,
                    "Project installed the matching candidate using its stored receipt offline", proof);
            Check((string)Call(service, recoverOffline || offlineDraft ? "RefreshOnline" : "Open") == "Unchanged",
                "reopened the working MPP in a new Project process", proof);
            if (stage.StartsWith("OfflineConflict", StringComparison.Ordinal))
            {
                Check((string)Call(service, "PendingAssignmentConflict") == "stale_schedule_revision" && Count() == 0 &&
                    Shape() == File.ReadAllText(shapePath),
                    "Dinext rejected the stale draft and Project preserved the confirmed MPP", proof);
                Check((string)Call(service, "RefreshOnline") == "Unchanged" &&
                    (string)Call(service, "PendingAssignmentConflict") == "stale_schedule_revision",
                    "refresh kept the conflict pending for an explicit decision", proof);
                if (stage == "OfflineConflict")
                {
                    Call(service, "DiscardAssignmentConflict");
                    Check((string)Call(service, "PendingAssignmentState") == "" && Count() == 0 &&
                        Shape() == File.ReadAllText(shapePath) && (string)Call(service, "CheckRecoveredAssignmentCapacity") == "",
                        "explicit cancellation retired the draft without saving a duplicate assignment", proof);
                    return;
                }

                var preview = serializer.Deserialize<Dictionary<string, object>>((string)Call(service, "PreviewAssignmentConflict"));
                var current = (Dictionary<string, object>)preview["CurrentAssignment"];
                var serverMinutes = Convert.ToInt32(current["WorkMinutes"]);
                Check(preview["OriginalWorkMinutes"] == null && Convert.ToInt32(preview["LocalWorkMinutes"]) == minutes &&
                    serverMinutes == 180 && (bool)preview["CanUseCurrent"] && (bool)preview["CanUseLocal"],
                    "compared the original, offline and current assignment in Project", proof);
                var keepCurrent = stage == "OfflineConflictKeepCurrent";
                if (keepCurrent)
                    minutes = serverMinutes;
                var resolved = CheckCapacity((string)Call(service, "ResolveAssignmentConflict", keepCurrent));
                Check(Equals(resolved["AssignmentId"], current["AssignmentId"]) &&
                    Equals(resolved["Version"], current["Version"]) == keepCurrent,
                    "the decision used the existing assignment and applied the selected version", proof);
            }
            if (stage == "Prepared")
            {
                Check(Count() == 0, "the incomplete candidate was discarded", proof);
                Assign();
            }
            if (!File.Exists(proofPath))
                CheckCapacity((string)Call(service, "CheckRecoveredAssignmentCapacity"));
            Check((string)Call(service, "CheckRecoveredAssignmentCapacity") == "",
                "the completed capacity check does not repeat on reopening", proof);
            Check((string)Call(service, "PendingAssignmentState") == "",
                "the journal retired the assignment draft after receiving the confirmation", proof);
        }

        var native = Task().Assignments.Cast<MSP.Assignment>().Single();
        Check(native.Task.UniqueID == taskUid && native.Resource.UniqueID == resourceUid && native.UniqueID > 0 &&
            Convert.ToInt32(native.Work, CultureInfo.InvariantCulture) == minutes &&
            Convert.ToInt32(native.ActualWork, CultureInfo.InvariantCulture) == 0 &&
            Equals(native.Start, Task().Start) && Equals(native.Finish, Task().Finish) && Shape() == File.ReadAllText(shapePath),
            $"Project preserved task dates, actuals and links and saved exactly one {minutes}-minute assignment", proof);
        Check(!Directory.EnumerateFiles(directory, ".dinext-assign-*").Any(), "retired the temporary MPP backup", proof);
    }
}
