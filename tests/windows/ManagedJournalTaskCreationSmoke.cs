using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunTaskCreation(MSP.Application app, string path, object service, string mode,
        Dictionary<string, object> config, List<string> proof)
    {
        const string title = "Synthetic U12 created leaf";
        var phases = mode.Split('-');
        var restarting = phases[2] == "resume";
        var stage = phases[3];
        var directory = Path.GetDirectoryName(path);
        var expectedPath = Path.Combine(directory, "u12-original-graph.json");
        var originalPath = Path.Combine(directory, "u12-original.mpp");
        var proofPath = Path.Combine(directory, "u12-create-receipt.json");
        var existing = ((Dictionary<string, object>)config["TaskIds"]).Keys.Select(int.Parse).OrderBy(uid => uid).ToArray();
        var newUid = config.TryGetValue("CreatedTaskUid", out var configuredUid) ? (int)configuredUid : 4;
        var expectedUids = existing.Concat(new[] { newUid }).OrderBy(uid => uid);
        int[] Uids() => Ready(() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
            .Select(task => task.UniqueID).OrderBy(uid => uid).ToArray());
        bool SameGraph(int except) => TaskDeletionSurvivors(app, except) == File.ReadAllText(expectedPath);

        void Create()
        {
            var result = (string)Call(service, "CreateTask", title, "");
            var receipt = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(result);
            Check(Guid.TryParse((string)receipt["BatchId"], out _) && Convert.ToInt32(receipt["TaskUid"]) == newUid &&
                !string.IsNullOrWhiteSpace((string)receipt["TaskId"]) && !string.IsNullOrWhiteSpace((string)receipt["Creation"]),
                "localhost returned the new native UID, Dinext Task ID, and Task generation", proof);
            File.WriteAllText(proofPath, result);
        }

        if (!restarting)
        {
            Check(app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt),
                "selected the built-in single-pane Gantt", proof);
            var fixture = app.ActiveProject;
            fixture.GetType().InvokeMember("RemoveFileProperties", BindingFlags.SetProperty, null, fixture,
                new object[] { false });
            if (stage == "Nested")
                Check(fixture.Tasks.Cast<MSP.Task>().Last(task => task != null).OutlineLevel > 1,
                    "the fixture ends with a nested task", proof);
            Check(app.FileSave(), "saved the test copy with checkpoint properties enabled", proof);
            Check((string)Call(service, "Open") == "Unchanged" && Uids().SequenceEqual(existing),
                "bound the original tasks to localhost", proof);
            Check(app.FileCloseEx(Save: Discard), "closed the bound MPP to record the original bytes", proof);
            Call(service, "DetachClosedDocument");
            File.WriteAllBytes(originalPath, ReadSavedBytes(path));
            Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                (string)Call(service, "Open") == "Unchanged", "reopened the original checkpoint", proof);
            File.WriteAllText(expectedPath, TaskDeletionSurvivors(app, 0));
            if (stage != "Nested")
            {
                Check(app.SelectRow(4, false), "selected the next visible task row", proof);
                TryNative(() => app.InsertManualTask());
                Check(Uids().SequenceEqual(existing), "ordinary Project insertion was canceled", proof);
                TryNative(() => app.ActiveProject.Tasks.Add("Unjournaled U12 task"));
                Check(Uids().SequenceEqual(existing), "direct native Tasks.Add was canceled", proof);
            }
            if (stage != "Normal" && stage != "Nested")
            {
                var interruption = stage == "ServerRejected" ? "CandidateSaved" : stage;
                Reject("Simulated interruption after task creation stage " + interruption,
                    () => Call(service, "CreateTask", title, interruption));
                if (stage == "FileReplaced")
                    Check(Uids().SequenceEqual(expectedUids) &&
                        Directory.EnumerateFiles(directory, ".dinext-create-*.bak").Count() == 1,
                        "the installed MPP and the original backup both survived the interruption", proof);
                else
                    Check(Uids().SequenceEqual(existing) && SameGraph(0),
                        "the interruption preserved the original open MPP", proof);
                return;
            }
            Create();
        }
        else
        {
            if (stage == "ServerRejected")
            {
                Reject("stale_revision", () => Call(service, "Open"));
                Check((string)Call(service, "Open") == "Unchanged" && Uids().SequenceEqual(existing) && SameGraph(0),
                    "the rejected online creation kept the original checkpoint after restart", proof);
                return;
            }
            if (stage == "CandidateSaved")
            {
                Reject("Создание ждёт подтверждения", () => Call(service, "OpenOffline"));
                Check(Uids().SequenceEqual(existing) && SameGraph(0),
                    "the unsubmitted candidate did not replace the original offline", proof);
            }
            var useSavedReceipt = stage == "ReceiptStored" || stage == "MappedCandidateSaved" || stage == "FileReplaced";
            if (useSavedReceipt)
                Check((string)Call(service, "OpenOffline") == "OfflineSnapshotUnavailable" &&
                    Uids().SequenceEqual(expectedUids),
                    "the stored receipt recovered the MPP and invalidated the old offline snapshot", proof);
            Check((string)Call(service, useSavedReceipt ? "RefreshOnline" : "Open") == "Unchanged",
                "the working MPP reopened against the authorized snapshot in a new process", proof);
            if (stage == "Prepared")
            {
                Check(Uids().SequenceEqual(existing) && SameGraph(0), "an incomplete candidate left the original unchanged", proof);
                Create();
            }
        }

        Check(Ready(() => IsActive(app, path)) && Uids().SequenceEqual(expectedUids) && SameGraph(newUid),
            "the same working MPP retained all existing UIDs, dates and dependency, and appended one task", proof);
        var created = app.ActiveProject.Tasks.get_UniqueID(newUid);
        Check(created.Name == title && Convert.ToBoolean(created.Manual) && Convert.ToBoolean(created.Placeholder) &&
            !Convert.ToBoolean(created.IsStartValid) && !Convert.ToBoolean(created.IsFinishValid) &&
            !Convert.ToBoolean(created.IsDurationValid) && created.OutlineLevel == 1 &&
            !Convert.ToBoolean(created.Summary) && !Convert.ToBoolean(created.Milestone) &&
            created.Assignments.Count == 0 && created.TaskDependencies.Count == 0,
            "the saved row is a standalone manual placeholder with no Project planning values", proof);
        Check(!ReadSavedBytes(path).SequenceEqual(ReadSavedBytes(originalPath)) &&
            !Directory.EnumerateFiles(directory, ".dinext-create-*").Any(),
            "the updated graph was saved and the operation's temporary backup was retired", proof);
    }
}
