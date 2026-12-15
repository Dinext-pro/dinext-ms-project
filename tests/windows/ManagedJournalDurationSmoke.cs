using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunDurationChange(MSP.Application app, string path, object service, string mode,
        Dictionary<string, object> config, List<string> proof)
    {
        var title = (string)config["FixtureTaskTitle"];
        MSP.Task Find(string name) => app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == name);
        int Minutes(MSP.Task task) => Convert.ToInt32(task.Duration, CultureInfo.InvariantCulture);
        string SavedContent() => (string)Call(service, "SavedDurationContentDigest");
        DateTime LocalTime(string date) => DateTime.ParseExact(date, "s", CultureInfo.InvariantCulture);
        void NativeSave()
        {
            app.StatusBar = false;
            try { app.FileSave(); }
            catch (COMException) { }
        }
        bool WaitForSave(Func<bool> completed)
        {
            var timeout = Stopwatch.StartNew();
            do
            {
                if (Ready(completed))
                    return true;
                Thread.Sleep(100);
            } while (timeout.Elapsed < TimeSpan.FromSeconds(45));
            return false;
        }
        Call(service, "ShowGantt");
        if (mode == "working-duration-seed")
        {
            Check((string)Call(service, "Open") == "Unchanged" && Minutes(Find(title)) == 480,
                "the issued MPP bound using the personal OAuth identity and saved its checkpoint", proof);
            var bytes = ReadSavedBytes(path);
            var task = Find(title);
            var number = task.Number1;
            task.Number1 = number + 1.2345f;
            task.Name = title + " (native edit)";
            Check(task.Number1 != number, "Project changed the protected custom number in the open plan", proof);
            NativeSave();
            Check(WaitForSave(() => app.StatusBar is string status && !string.IsNullOrWhiteSpace(status)) &&
                (string)Call(service, "States") == "" && bytes.SequenceEqual(ReadSavedBytes(path)),
                "the protected custom number and accompanying title edit did not change the saved MPP or journal", proof);
            return;
        }

        if (mode == "working-duration-conflict-restart")
        {
            Check((string)Call(service, "OpenOfflineWithoutTransport") == "OfflineSnapshotUnavailable" &&
                (string)Call(service, "PendingDurationState") == "CandidateSaved" && Minutes(Find(title)) == 960,
                "after interruption, recovered the current MPP offline with the recalculated command still queued", proof);
            Call(service, "RestoreTransport");
            Check((string)Call(service, "RefreshOnline") == "Unchanged" && (string)Call(service, "PendingDurationState") == "",
                "reconnected and received a receipt for the rebased local duration", proof);
            CheckResult(720);
            return;
        }

        if (mode == "working-duration-conflict-current-restart")
        {
            var saved = SavedContent();
            Check((string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" &&
                (string)Call(service, "PendingDurationConflict") == "stale_revision" &&
                Minutes(Find(title)) == 480 && SavedContent() == saved,
                "offline restart after staging kept the original MPP until the current source could be rechecked", proof);
            Call(service, "RestoreTransport");
            Check((string)Call(service, "RefreshOnline") == "Unchanged" && (string)Call(service, "PendingDurationState") == "",
                "rechecked source authorization, installed the current schedule and retired the rejected draft", proof);
            CheckResult(960);
            return;
        }

        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
            (string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" && Minutes(Find(title)) == 480,
            "the Project process opened the original checkpoint with HTTP transport blocked", proof);
        if (mode == "working-duration-stage" || mode == "working-duration-stage-720")
        {
            Check(app.EditGoTo(ID: Find(title).ID) && app.SelectRow(),
                "selected the scheduled predecessor in the Project task table", proof);
            var minutes = mode == "working-duration-stage-720" ? 720 : 960;
            Find(title).Duration = minutes;
            Check(Minutes(Find(title)) == minutes, "the native Project duration edit changed the open schedule", proof);
            NativeSave();
            Check(WaitForSave(() => (string)Call(service, "PendingDurationState") == "CandidateSaved") &&
                Minutes(Find(title)) == 480,
                "native Save queued the checked offline schedule and kept the confirmed checkpoint (" + app.StatusBar + ")", proof);
            return;
        }

        if (mode == "working-duration-conflict-current" || mode == "working-duration-conflict-recalculate")
        {
            var original = SavedContent();
            Call(service, "RestoreTransport");
            var recovered = (string)Call(service, "RefreshOnline");
            Check(recovered == "Unchanged", "the original MPP checkpoint recovered after reconnection (" + recovered + ")", proof);
            Check((string)Call(service, "PendingDurationConflict") == "stale_revision", "Dinext rejected the stale offline duration", proof);
            Check(SavedContent() == original && Minutes(Find(title)) == 480, "Project preserved the original MPP content", proof);
            var preview = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>((string)Call(service, "PreviewDurationConflict"));
            Check(Convert.ToInt32(preview["LocalMinutes"]) == 720 && Convert.ToInt32(preview["CurrentMinutes"]) == 960 &&
                Equals(preview["CanUseLocal"], true), "Project showed the 720-minute draft and the 960-minute current schedule", proof);
            if (mode == "working-duration-conflict-current")
            {
                Reject("Simulated interruption after duration resolution stage ResolutionStored",
                    () => Call(service, "ResolveDurationConflict", false, "ResolutionStored"));
                Check((string)Call(service, "PendingDurationConflict") == "stale_revision" &&
                    SavedContent() == original, "staging the current verified schedule preserved the original MPP", proof);
            }
            else
            {
                Reject("Simulated interruption after duration resolution stage ResolutionFileReplaced",
                    () => Call(service, "ResolveDurationConflict", true, "ResolutionFileReplaced"));
                Check(Minutes(Find(title)) == 960 && (string)Call(service, "PendingDurationConflict") == "stale_revision" &&
                    Directory.EnumerateFiles(Path.GetDirectoryName(path), ".dinext-duration-resolution-*.bak").Count() == 1,
                    "interruption kept the authoritative file, rejected draft and source backup", proof);
            }
            return;
        }

        Check(mode == "working-duration-deliver" && (string)Call(service, "PendingDurationState") == "CandidateSaved",
            "a fresh Project process read the saved candidate from the local journal", proof);
        Call(service, "RestoreTransport");
        Check((string)Call(service, "RefreshOnline") == "Unchanged" && (string)Call(service, "PendingDurationState") == "",
            "a personal OAuth receipt authorized installation of the saved candidate", proof);
        CheckResult(960);
        if (config.TryGetValue("CheckNativeTaskLifecycle", out var verifyTaskLifecycle) && Equals(verifyTaskLifecycle, true))
        {
            const string newTaskTitle = "Native Project task for acceptance";
            var task = app.ActiveProject.Tasks.Add(newTaskTitle);
            task.Manual = true;
            var uid = task.UniqueID;
            NativeSave();
            Check(WaitForSave(() => (string)Call(service, "PendingTaskCreationState") == "CandidateSaved"),
                "saving the task created in Project queued a checked candidate (" + app.StatusBar + ")", proof);
            Check((string)Call(service, "RefreshOnline") == "Unchanged" && Find(newTaskTitle).UniqueID == uid,
                "a personal receipt installed the task created in Project", proof);

            Find(newTaskTitle).Delete();
            NativeSave();
            Check(WaitForSave(() => (string)Call(service, "PendingTaskDeletionState") == "CandidateSaved"),
                "saving the task deleted in Project queued a checked candidate (" + app.StatusBar + ")", proof);
            Check((string)Call(service, "RefreshOnline") == "Unchanged" &&
                app.ActiveProject.Tasks.Cast<MSP.Task>().All(row => row?.UniqueID != uid),
                "a personal receipt installed the schedule after the native task deletion", proof);
        }

        void CheckResult(int minutes)
        {
            var target = Find(title);
            var following = Find("\u041f\u0440\u043e\u0432\u0435\u0440\u043a\u0430");
            var milestone = Find("\u041f\u0440\u0438\u0451\u043c\u043a\u0430");
            var lag = following.TaskDependencies.Cast<MSP.TaskDependency>()
                .Single(link => link.From.UniqueID == target.UniqueID && link.To.UniqueID == following.UniqueID);
            var start = minutes == 960 ? "2027-03-10T11:00:00" : "2027-03-09T16:00:00";
            var finish = minutes == 960 ? "2027-03-11T11:00:00" : "2027-03-10T16:00:00";
            Check(Minutes(target) == minutes && Equals(following.Start, LocalTime(start)) &&
                Equals(milestone.Finish, LocalTime(finish)) &&
                Convert.ToDecimal(lag.Lag, CultureInfo.InvariantCulture) == 120 && Convert.ToInt32(lag.LagType) == 3,
                "the installed MPP kept the exact native duration, downstream dates and working-minute lag", proof);
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(path), ".dinext-duration-resolution-*.bak").Any(),
                "the journal retired the temporary resolution backup", proof);
        }
    }
}
