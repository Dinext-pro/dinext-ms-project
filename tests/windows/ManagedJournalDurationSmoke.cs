using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunDurationChange(MSP.Application app, string path, object service, string mode,
        Dictionary<string, object> config, List<string> proof)
    {
        var title = (string)config["FixtureTaskTitle"];
        MSP.Task Find(string name) => app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == name);
        int Minutes(MSP.Task task) => Convert.ToInt32(task.Duration, CultureInfo.InvariantCulture);
        DateTime LocalTime(string date) => DateTime.ParseExact(date, "s", CultureInfo.InvariantCulture);
        Call(service, "ShowGantt");
        if (mode == "working-duration-seed")
        {
            Check((string)Call(service, "Open") == "Unchanged" && Minutes(Find(title)) == 480,
                "the issued MPP bound using the personal OAuth identity and saved its checkpoint", proof);
            var bytes = ReadSavedBytes(path);
            try { Find(title).Duration = 540; }
            catch (COMException) { }
            try { app.FileSave(); }
            catch (COMException) { }
            Check(bytes.SequenceEqual(ReadSavedBytes(path)),
                "a native duration write outside the journal did not change the saved MPP", proof);
            return;
        }

        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
            (string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" && Minutes(Find(title)) == 480,
            "the Project process opened the original checkpoint with HTTP transport blocked", proof);
        if (mode == "working-duration-stage")
        {
            Check(app.EditGoTo(ID: Find(title).ID) && app.SelectRow(),
                "selected the scheduled predecessor in the Project task table", proof);
            Check((string)Call(service, "ChangeSelectedDuration", 960) == "" &&
                (string)Call(service, "PendingDurationState") == "CandidateSaved" && Minutes(Find(title)) == 480,
                "Project recalculated, saved and reopened an offline candidate and kept the confirmed checkpoint", proof);
            return;
        }

        Check(mode == "working-duration-deliver" && (string)Call(service, "PendingDurationState") == "CandidateSaved",
            "a fresh Project process read the saved candidate from the local journal", proof);
        Call(service, "RestoreTransport");
        Check((string)Call(service, "RefreshOnline") == "Unchanged" && (string)Call(service, "PendingDurationState") == "",
            "a personal OAuth receipt authorized installation of the saved candidate", proof);
        var target = Find(title);
        var following = Find("\u041f\u0440\u043e\u0432\u0435\u0440\u043a\u0430");
        var milestone = Find("\u041f\u0440\u0438\u0451\u043c\u043a\u0430");
        var lag = following.TaskDependencies.Cast<MSP.TaskDependency>()
            .Single(link => link.From.UniqueID == target.UniqueID && link.To.UniqueID == following.UniqueID);
        Check(Minutes(target) == 960 && Equals(following.Start, LocalTime("2027-03-10T11:00:00")) &&
            Equals(milestone.Finish, LocalTime("2027-03-11T11:00:00")) &&
            Convert.ToDecimal(lag.Lag, CultureInfo.InvariantCulture) == 120 && Convert.ToInt32(lag.LagType) == 3,
            "the installed MPP kept the exact native duration, downstream dates and working-minute lag", proof);
    }
}
