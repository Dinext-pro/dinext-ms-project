using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;
using Office = Microsoft.Office.Core;

internal static partial class ManagedJournalSmoke
{
    private const string ProgId = "Dinext.Project.AddIn";
    private const int Uid = 1;
    private const MSP.PjSaveType Discard = MSP.PjSaveType.pjDoNotSave;
    private const MSP.PjCustomField LookupField = MSP.PjCustomField.pjCustomTaskText8;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && (args[0] == "prepare" || args[0] == "prepare-range"))
            return Prepare(Path.GetFullPath(args[1]), range: args[0] == "prepare-range");
        if (args.Length == 3 && (args[0] == "prepare-type" || args[0] == "prepare-type-range"))
            return Prepare(Path.GetFullPath(args[1]), range: args[0] == "prepare-type-range", taskTypeCode: args[2]);
        if (args.Length != 4 || !int.TryParse(args[1], out var pid) || !OwnsProject(pid))
            return 2;
        var planPath = Path.GetFullPath(args[2]);
        var proof = new List<string>();
        MSP.Application app = null;
        var attached = false;
        try
        {
            app = Ready(() => (MSP.Application)Marshal.GetActiveObject("MSProject.Application"));
            Ready(() =>
            {
                if (!OwnsProject(pid) || app.Projects.Count != 1 || !IsActive(app, planPath))
                    throw new COMException("Waiting for the synthetic copy.", unchecked((int)0x800401E3));
                return true;
            });
            attached = true;
            app.DisplayAlerts = false;
            if ((args[0] == "managed" || args[0] == "calendar") && !app.ActiveProject.Saved)
                Check(app.FileSave(), "unbound synthetic MPP saved before opening its diagnostic journal", proof);
            if (args[0] == "managed")
                RunManaged(app, planPath, proof);
            else if (args[0] == "calendar")
            {
                var addIn = Ready(() => FindAddIn(app));
                Check(addIn?.Connect == true, "VSTO loaded for calendar protection", proof);
                var service = Ready(() => addIn.Object) ?? throw new InvalidOperationException("VSTO automation service is absent.");
                Check((string)Call(service, "Open") == "Unchanged", "calendar fixture authenticated on localhost", proof);
                RunCalendarProtection(app, planPath, service, proof);
            }
            else if (args[0] == "standalone")
                RunStandalone(app, planPath, proof);
            else if (args[0] == "external-verified-export" || args[0] == "external-verified-checkpoint")
                ChangeExternalVerifiedFile(app, planPath, ReadProbeConfiguration(), proof,
                    afterCheckpoint: args[0] == "external-verified-checkpoint");
            else if (args[0] == "external-text" || args[0] == "external-scope" || args[0] == "external-lookup")
                ChangeExternalFile(app, args[0], proof);
            else if (args[0].StartsWith("working-", StringComparison.Ordinal))
                RunWorking(app, planPath, args[0], proof, pid);
            else
                throw new ArgumentException("Use managed or standalone.");

            WriteReport(args[3], proof, true);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            WriteReport(args[3], proof, false);
            return 1;
        }
        finally
        {
            try
            {
                if (attached && OwnsProject(pid))
                    Ready(() =>
                    {
                        if (app.Projects.Count == 0 || app.Projects.Count == 1 && IsActive(app, planPath))
                            app.Quit(Discard);
                        return true;
                    });
            }
            finally
            {
                if (app != null)
                    Marshal.FinalReleaseComObject(app);
            }
        }
    }

    private static int Prepare(string path, bool range, string taskTypeCode = null)
    {
        var session = Process.GetCurrentProcess().SessionId;
        if (File.Exists(path) || Process.GetProcessesByName("WINPROJ").Any(project => project.SessionId == session))
            throw new InvalidOperationException("Prepare a new synthetic MPP in a separate Project instance.");
        var app = new MSP.Application();
        try
        {
            if (!Ready(() => app.FileNew()))
                throw new InvalidOperationException("Project did not create the synthetic plan.");
            var plan = app.ActiveProject;
            if (plan.Tasks.Cast<MSP.Task>().Any(row => row != null) || plan.Resources.Count != 0)
                throw new InvalidOperationException("Project did not create a blank synthetic plan.");
            if (!Ready(() => app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt)))
                throw new InvalidOperationException("Project did not create the synthetic plan in a single Gantt pane.");
            var task = plan.Tasks.Add("Initial");
            task.Manual = true;
            if (taskTypeCode != null)
                task.Text12 = taskTypeCode;
            if (range)
            {
                foreach (var name in new[] { "Second", "Third" })
                {
                    var another = plan.Tasks.Add(name);
                    another.Manual = true;
                    if (taskTypeCode != null)
                        another.Text12 = taskTypeCode;
                }
            }
            if (task.UniqueID != Uid || !app.FileSaveAs(Name: path, FormatID: "MSProject.mpp"))
                throw new InvalidOperationException("Project did not save the planned synthetic MPP.");
            return 0;
        }
        finally
        {
            try { app.Quit(Discard); }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static void RunManaged(MSP.Application app, string path, List<string> proof)
    {
        var addIn = Ready(() => FindAddIn(app)) ?? throw new InvalidOperationException("Dinext VSTO is not registered.");
        Check(addIn.Connect, "VSTO loaded", proof);
        var service = Ready(() => addIn.Object) ?? throw new InvalidOperationException("VSTO automation service is absent.");
        Check((string)Call(service, "Open") == "Unchanged" && Task(app).Name == "Initial", "initialized from authenticated snapshot", proof);
        var before = ReadSavedBytes(path);
        Reject("value_not_allowed", () => Call(service, "Rename", Uid, "Forbidden"));
        Check(Task(app).Name == "Initial" && (string)Call(service, "States") == "", "profile rejected before writing", proof);

        var trace = Path.Combine(Path.GetDirectoryName(path), "journal-vsto.jsonl");
        var traceOffset = File.ReadLines(trace).Count();
        TryNative(() => { Task(app).Name = "Accepted"; });
        Check(Task(app).Name == "Initial" && Canceled(trace, traceOffset, "Task.Name"), "untracked native rename canceled", proof);
        Call(service, "Rename", Uid, "Accepted");
        Check(Task(app).Name == "Accepted" && (string)Call(service, "States") == "Applied", "native rename journaled", proof);
        Reject("Reopen or save the journaled edit before sending.", () => Call(service, "Freeze"));
        traceOffset = File.ReadLines(trace).Count();
        TryNative(() => { app.FileSave(); });
        Check(ReadSavedBytes(path).SequenceEqual(before) && Canceled(trace, traceOffset, "Project.Save"),
            "ordinary save could not persist pending edit", proof);

        var checkpoint = (string)Call(service, "Save");
        Check(Guid.TryParse(checkpoint, out _) && (string)Call(service, "States") == "Saved", "disk checkpoint confirmed before marking Saved", proof);
        Check(!ReadSavedBytes(path).SequenceEqual(before), "native MPP changed after journal save", proof);
        var frozen = (string)Call(service, "Freeze");
        Check(Guid.TryParse(frozen, out _) && (string)Call(service, "States") == "Queued", "saved edit queued", proof);

        Check(app.FileCloseEx(Save: Discard), "native MPP closed", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true), "reopened native MPP", proof);
        Check((string)Call(service, "Open") == "Unchanged" && Task(app).Name == "Accepted" &&
            (string)Call(service, "States") == "Queued", "checkpoint and outbox survived reopening", proof);
        Check((string)Call(service, "Deliver") == "ReceiptStored", "authenticated localhost stored a receipt", proof);
        Check((string)Call(service, "Deliver") == "ReceiptStored", "repeated delivery kept the same receipt", proof);
        Call(service, "Confirm");
        Check((string)Call(service, "States") == "Acknowledged", "server title and native MPP matched receipt", proof);

        Check(app.FileCloseEx(Save: Discard), "native close before refreshing policy", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "Open") == "Unchanged", "authenticated policy refreshed at reopen", proof);
        Call(service, "Rename", Uid, "Discarded");
        Check(Task(app).Name == "Discarded", "another in-memory rename journaled", proof);
        Check(app.FileCloseEx(Save: Discard), "native close without saving", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true), "reopened after discarding", proof);
        Check((string)Call(service, "Open") == "UnsavedDiscarded" && Task(app).Name == "Accepted" &&
            (string)Call(service, "States") == "Acknowledged,Discarded", "unsaved journal entry discarded from on-disk checkpoint", proof);

        Call(service, "Rename", Uid, "Offline");
        Reject("Simulated interruption after writing the MPP checkpoint.", () => Call(service, "SimulateInterruptedSave"));
        Check(Task(app).Name == "Offline" && (string)Call(service, "States") == "Acknowledged,Discarded,Applied",
            "native save interrupted before updating SQLite", proof);
        Check(app.FileCloseEx(Save: Discard), "closed after simulated interruption", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "Open") == "SaveCompleted" && Task(app).Name == "Offline" &&
            (string)Call(service, "States") == "Acknowledged,Discarded,Saved",
            "journal completed interrupted save from actual MPP on reopening", proof);
    }

    private static void RunCalendarProtection(MSP.Application app, string path, object service, List<string> proof)
    {
        var calendar = app.ActiveProject.Calendar;
        var date = new DateTime(2034, 6, 14);
        var exceptionCount = calendar.Exceptions.Count;
        var saved = ReadSavedBytes(path);
        Call(service, "Rename", Uid, "Accepted");
        var applied = (string)Call(service, "States");
        Check(Task(app).Name == "Accepted" && applied == "Applied",
            "valid title is pending before the native calendar change", proof);

        var holiday = calendar.Exceptions.Add(MSP.PjExceptionType.pjDaily, Start: date, Finish: date,
            Occurrences: 1, Name: "Calendar guard probe");
        Check(calendar.Exceptions.Count == exceptionCount + 1, "Project accepted an exception in memory", proof);
        Reject("project_calendar_changed", () => Call(service, "Save"));
        Reject("project_calendar_changed", () => Call(service, "Freeze"));
        Check(ReadSavedBytes(path).SequenceEqual(saved) && (string)Call(service, "States") == applied,
            "an exception could not be persisted or queued with a valid title", proof);
        holiday.Delete();

        var friday = calendar.WeekDays[MSP.PjWeekday.pjFriday];
        var firstShift = friday.Shift1;
        var finish = firstShift.Finish;
        firstShift.Finish = new DateTime(1899, 12, 30, 11, 30, 0);
        Check(!Equals(firstShift.Finish, finish), "Project changed the working shift in memory", proof);
        Reject("project_calendar_changed", () => Call(service, "Save"));
        Check(ReadSavedBytes(path).SequenceEqual(saved) && (string)Call(service, "States") == applied,
            "a changed work shift could not be persisted with a valid title", proof);
        firstShift.Finish = finish;

        var hoursPerDay = app.ActiveProject.HoursPerDay;
        app.ActiveProject.HoursPerDay = hoursPerDay + 1;
        Reject("project_calendar_changed", () => Call(service, "Save"));
        Check(ReadSavedBytes(path).SequenceEqual(saved) && (string)Call(service, "States") == applied,
            "a changed duration conversion could not be persisted with a valid title", proof);
        app.ActiveProject.HoursPerDay = hoursPerDay;

        Call(service, "Save");
        Check(!ReadSavedBytes(path).SequenceEqual(saved), "valid title saved once the calendar matched", proof);
        Check(app.FileCloseEx(Save: Discard), "closed the calendar fixture", proof);
        Call(service, "DetachClosedDocument");

        // The diagnostic host is detached while simulating edits outside the managed journal.
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true), "opened the fixture outside its journal", proof);
        app.ActiveProject.Calendar.Exceptions.Add(MSP.PjExceptionType.pjDaily, Start: date, Finish: date,
            Occurrences: 1, Name: "Outside calendar change");
        Check(app.FileSave() && app.FileCloseEx(Save: Discard) &&
            app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            app.ActiveProject.Calendar.Exceptions.Count == exceptionCount + 1,
            "external calendar change survived reopening on the same MPP path", proof);
        saved = ReadSavedBytes(path);
        Reject("project_calendar_changed", () => Call(service, "Open"));
        Check(ReadSavedBytes(path).SequenceEqual(saved), "journal rejected the changed calendar without rewriting the MPP", proof);
    }

    private static void RunWorking(MSP.Application app, string path, string mode, List<string> proof, int processId)
    {
        var service = Ready(() =>
        {
            var addIn = FindAddIn(app);
            var loaded = addIn?.Connect == true ? addIn.Object : null;
            return loaded ?? throw new COMException("Waiting for the working VSTO service.", unchecked((int)0x800401E3));
        });
        Check(service != null, "working VSTO loaded", proof);
        if (mode.StartsWith("working-deletion-", StringComparison.Ordinal))
        {
            RunTaskDeletion(app, path, service, mode, proof);
            return;
        }
        if (mode == "working-legacy-text")
        {
            CheckLegacyText(app, path, service, proof);
            return;
        }
        if (mode == "working-split-ribbon")
        {
            CheckSplitRibbon(app, service, proof);
            return;
        }
        if (mode == "working-project-ribbon")
        {
            CheckProjectRibbon(app, service, proof, processId, path);
            return;
        }
        if (mode == "working-composition-boundary")
        {
            CheckCompositionBoundary(app, path, service, proof);
            return;
        }
        if (mode == "working-composition-offline")
        {
            CheckCompositionOffline(app, path, service, proof);
            return;
        }
        if (mode == "working-baseline-ribbon")
        {
            CheckBaselineRibbon(app, path, service, proof, processId);
            return;
        }
        if (mode == "working-lookup-boundary")
        {
            CheckLookupBoundary(app, path, service, proof);
            return;
        }
        if (mode == "working-lookup-offline")
        {
            Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
                (string)Call(service, "OpenOffline") == "Unchanged" && Task(app).Name == "Accepted",
                "the original lookup and saved title reopened using the offline snapshot", proof);
            return;
        }
        if (mode == "working-title-range" || mode == "working-title-range-resume")
        {
            RunTitleRange(app, path, service, proof, resume: mode == "working-title-range-resume");
            return;
        }
        if (mode == "working-title-history" || mode == "working-title-history-revoked")
        {
            RunTitleHistory(app, path, service, proof, revoked: mode == "working-title-history-revoked");
            return;
        }
        if (mode == "working-external-text" || mode == "working-external-scope" || mode == "working-external-lookup")
        {
            CheckExternalFileRejection(path, service, mode, proof);
            return;
        }
        var config = ReadProbeConfiguration();
        if (mode == "working-external-verified-export" || mode == "working-external-verified-checkpoint")
        {
            CheckExternalVerifiedFile(app, path, service, config, proof,
                afterCheckpoint: mode == "working-external-verified-checkpoint");
            return;
        }
        if (mode == "working-protected-inputs")
        {
            CheckProtectedInputs(app, path, service, config, proof, processId);
            return;
        }
        if (mode.StartsWith("working-duration-", StringComparison.Ordinal))
        {
            RunDurationChange(app, path, service, mode, config, proof);
            return;
        }
        if (mode.StartsWith("working-move-", StringComparison.Ordinal))
        {
            RunTaskMove(app, path, service, mode, proof);
            return;
        }
        if (mode == "working-verified-export" || mode == "working-verified-export-offline")
        {
            CheckVerifiedExport(app, path, service, config, proof, offline: mode == "working-verified-export-offline");
            return;
        }
        if (mode.StartsWith("working-creation-", StringComparison.Ordinal))
        {
            RunTaskCreation(app, path, service, mode, config, proof);
            return;
        }
        if (mode.StartsWith("working-assignment-", StringComparison.Ordinal))
        {
            RunTaskAssignment(app, path, service, mode, config, proof);
            return;
        }
        if (mode == "working-owned-schedule-online" || mode == "working-owned-schedule-offline")
        {
            CheckOwnedSchedule(app, path, service, config, proof, offline: mode == "working-owned-schedule-offline");
            return;
        }
        if (mode == "working-type-context" || mode == "working-type-context-offline")
        {
            CheckTaskTypeContext(app, path, service, (string)config["TaskTypeCode"], proof,
                offline: mode == "working-type-context-offline");
            return;
        }
        if (mode == "working-type-edit-offline" || mode == "working-type-edit-conflict")
        {
            CheckTaskTypeEdit(app, path, service, config, proof, offline: mode == "working-type-edit-offline");
            return;
        }
        if (mode == "working-type-range")
        {
            CheckTaskTypeRange(app, path, service, config, proof);
            return;
        }
        if (mode == "working-type-receipt" || mode == "working-type-receipt-mismatch")
        {
            Check((string)Call(service, "OpenOffline") == "Unchanged", "the journal initially used its saved snapshot", proof);
            if (mode == "working-type-receipt")
            {
                Check(DeliverWithRetry(service) == "ReceiptStored", "localhost issued a receipt for the saved type", proof);
                return;
            }
            var before = ReadSavedBytes(path);
            Reject("расходится с MPP", () => Call(service, "Confirm"));
            Reject("действующим снимком", () => Call(service, "SetTaskType", Uid, (string)config["TaskTypeCode"], null));
            Check((Task(app).Text12 ?? "") == (string)config["OtherTaskTypeCode"] &&
                (string)Call(service, "States") == "Retired,Queued", "receipt mismatch preserved the MPP value and queued edit", proof);
            Check(ReadSavedBytes(path).SequenceEqual(before), "the rejected receipt confirmation left MPP bytes intact", proof);
            Check(app.FileCloseEx(Save: Discard), "closed the MPP with an invalidated snapshot", proof);
            Call(service, "DetachClosedDocument");
            Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                (string)Call(service, "OpenOffline") == "OfflineSnapshotUnavailable" &&
                (Task(app).Text12 ?? "") == (string)config["OtherTaskTypeCode"],
                "the invalidated authority was rejected at offline reopen", proof);
            return;
        }
        if (mode == "working-type-activate")
        {
            var before = ReadSavedBytes(path);
            Check((string)Call(service, "Open") == "Unchanged" && Task(app).Name == "Initial" &&
                Task(app).Text12 == (string)config["TaskTypeCode"], "the legacy MPP reopened without changing task values", proof);
            if (ReadSavedBytes(path).SequenceEqual(before))
            {
                Call(service, "Save");
                before = ReadSavedBytes(path);
                Check((string)Call(service, "RefreshOnline") == "Unchanged", "the saved legacy MPP refreshed its authorization", proof);
            }
            Check(!ReadSavedBytes(path).SequenceEqual(before), "the legacy MPP persisted a typed checkpoint", proof);
            return;
        }
        if (mode == "working-online")
        {
            if (!app.ActiveProject.Saved)
                Check(app.FileSave(), "synthetic plan saved before binding", proof);
            Check((string)Call(service, "Open") == "Unchanged" && Task(app).Name == "Initial",
                "authenticated snapshot stored for the working MPP", proof);
            return;
        }
        if (mode == "working-copy")
        {
            Task(app).Name = "Standalone";
            Check(app.FileSave(), "separate copy remained editable in Project", proof);
            Reject("контрольная точка", () => Call(service, "Open"));
            Check(Task(app).Name == "Standalone", "working journal refused the changed copy", proof);
            return;
        }

        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")),
            "no process token supplied at cold start", proof);
        if (mode == "working-offline" && config.TryGetValue("LegacyBoundary", out var legacy) && legacy is true)
        {
            Call(service, "ShowGantt");
            var date = new DateTime(2034, 6, 14);
            app.ActiveProject.Calendar.Exceptions.Add(MSP.PjExceptionType.pjDaily, Start: date, Finish: date,
                Occurrences: 1, Name: "Unsaved legacy calendar probe");
            Reject("project_calendar_changed", () => Call(service, "OpenOffline"));
            Check(app.FileCloseEx(Save: Discard) &&
                app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true),
                "legacy journal rejected the dirty MPP before pinning, then reopened the saved edition", proof);
            Call(service, "ShowGantt");
        }
        var laterEdit = config.TryGetValue("LaterEdit", out var later) && later is true;
        var latestTitle = laterEdit ? "Latest" : "Offline";
        var expected = mode == "working-offline" ? "Initial" : latestTitle;
        TryNative(() => { Task(app).Name = "Forbidden"; });
        Check(Task(app).Name == expected, "working gate protected linked MPP before journal opened", proof);
        if (mode == "working-offline" && (string)config["Choice"] == "UseServer")
        {
            var linked = Task(app);
            var ordinary = Path.Combine(Path.GetDirectoryName(path), "standalone-probe.mpp");
            Check(app.FileOpenEx(Name: ordinary, NoAuto: true, DoNotLoadFromEnterprise: true),
                "ordinary MPP with the same task UID opened beside the linked MPP", proof);
            Task(app).Name = "Ordinary";
            TryNative(() => { linked.Name = "Forbidden"; });
            Check(Task(app).Name == "Ordinary" && linked.Name == expected,
                "working gate followed the COM owner while another MPP was active", proof);
            Check(app.FileCloseEx(Save: Discard) && IsActive(app, path), "ordinary MPP closed independently", proof);
        }
        var offlineDraft = mode == "working-offline";
        Check((string)Call(service, offlineDraft ? "OpenOfflineWithoutTransport" : "OpenOffline") == "Unchanged",
            offlineDraft ? "cold Project restored the trusted snapshot with HTTP transport blocked"
                : "cold Project restored the trusted offline snapshot", proof);
        if (offlineDraft)
        {
            Reject("value_not_allowed", () => Call(service, "Rename", Uid, "Forbidden"));
            Check(Task(app).Name == "Initial", "cached rule rejected before changing Project", proof);
            Call(service, "Rename", Uid, "Offline");
            Call(service, "Save");
            Check(Task(app).Name == "Offline" && (string)Call(service, "States") == "Saved",
                "accepted offline edit saved in native MPP", proof);
            Check(Guid.TryParse((string)Call(service, "Freeze"), out _) && (string)Call(service, "States") == "Queued",
                "offline edit queued in SQLite", proof);
            Reject("The acceptance probe has no network access.", () => Call(service, "Deliver"));
            Check((string)Call(service, "States") == "Queued",
                "a send with HTTP transport blocked preserved the queued edit", proof);
            if (laterEdit)
            {
                Call(service, "Rename", Uid, latestTitle);
                Call(service, "Save");
                Check(Task(app).Name == latestTitle && (string)Call(service, "States") == "Queued,Saved",
                    "the same task was edited and saved after the first package was queued", proof);
            }
            return;
        }
        if (mode != "working-conflict")
            throw new ArgumentException("Use one of the working journal phases.");

        var rejected = DeliverWithRetry(service);
        Check(rejected == "Conflict/stale_revision" || rejected == "Conflict/stale_task",
            "localhost rejected a stale package", proof);
        var entries = new JavaScriptSerializer().Deserialize<Dictionary<string, string>[]>((string)Call(service, "PreviewConflict"));
        var entry = entries.Single();
        Check(entry["BaseTitle"] == "Initial" && entry["LocalTitle"] == latestTitle && entry["ServerTitle"] == "Server",
            "conflict showed base, Project and Dinext titles", proof);
        var choice = (string)config["Choice"];
        var title = choice == "UseServer" ? "Server" : choice == "UseCorrected" ? "Merged" : latestTitle;
        var retired = laterEdit ? "Retired,Retired" : "Retired";
        var replacement = (string)Call(service, "ResolveConflict", entry["TaskId"], choice,
            choice == "UseCorrected" ? "Merged" : "");
        if (choice == "UseServer")
        {
            Check(replacement == "" && Task(app).Name == title && (string)Call(service, "States") == retired,
                "Dinext title saved to MPP and old operation retired", proof);
        }
        else
        {
            Check(Guid.TryParse(replacement, out _) && Task(app).Name == title &&
                (string)Call(service, "States") == retired + ",Queued", "decision saved and a replacement queued", proof);
            Check(DeliverWithRetry(service) == "ReceiptStored", "localhost accepted the replacement", proof);
            Call(service, "Confirm");
            Check((string)Call(service, "States") == retired + ",Acknowledged",
                "replacement receipt confirmed against native title", proof);
        }
        Check(app.FileCloseEx(Save: Discard) && app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            Task(app).Name == title,
            "resolved title reopened from the saved MPP", proof);
    }

    private static void RunTitleRange(MSP.Application app, string path, object service, List<string> proof, bool resume)
    {
        var initial = new[] { "Initial", "Second", "Third" };
        var revised = new[] { "Accepted", "Second revised", "Third revised" };
        string[] Titles() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
            .OrderBy(task => task.UniqueID).Select(task => task.Name).ToArray();
        if (resume)
        {
            Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")),
                "no process token was supplied on restart", proof);
            Check((string)Call(service, "OpenOffline") == "Unchanged" && Titles().SequenceEqual(revised)
                && (string)Call(service, "States") == "Queued,Queued,Queued",
                "the pending range and all three checkpointed titles survived restarting Project", proof);
            DeliverTitleRange(service, proof);
            return;
        }
        if (!app.ActiveProject.Saved)
            Check(app.FileSave(), "saved the synthetic range fixture before binding", proof);
        Check((string)Call(service, "Open") == "Unchanged" && Titles().SequenceEqual(initial),
            "working journal bound all three native tasks on localhost", proof);
        var saved = ReadSavedBytes(path);

        Reject("UID 999 отсутствует", () => Call(service, "RenameMany",
            "1\tAccepted\r\n999\tSecond revised\r\n3\tThird revised"));
        Check(Titles().SequenceEqual(initial) && (string)Call(service, "States") == "",
            "an unbound UID was rejected before any row reached Project", proof);
        Reject("value_not_allowed (row 2)", () => Call(service, "RenameMany",
            "1\tAccepted\r\n2\tForbidden\r\n3\tThird revised\r\n"));
        Check(Titles().SequenceEqual(initial) && (string)Call(service, "States") == "" &&
            ReadSavedBytes(path).SequenceEqual(saved),
            "the forbidden middle row rejected the entire range before changing any native title or SQLite record", proof);
        Check((int)Call(service, "RenameMany", "1\tAccepted\r\n2\tSecond revised\r\n3\tThird revised\r\n") == 3 &&
            Titles().SequenceEqual(revised) && (string)Call(service, "States") == "Applied,Applied,Applied",
            "the working journal applied the three valid names in Project", proof);
        Check(ReadSavedBytes(path).SequenceEqual(saved), "valid range remained unsaved until the journal checkpoint", proof);

        Call(service, "Save");
        Check((string)Call(service, "States") == "Saved,Saved,Saved", "all three edits saved to one checkpoint", proof);
        Check(app.FileCloseEx(Save: Discard), "closed the range fixture", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "OpenOffline") == "Unchanged" && Titles().SequenceEqual(revised),
            "all three new names reopened from the saved MPP without a network refresh", proof);
        Check(Guid.TryParse((string)Call(service, "Freeze"), out _) && (string)Call(service, "States") == "Queued,Queued,Queued",
            "one outgoing package contains all three saved names", proof);
        DeliverTitleRange(service, proof);
    }

    private static void DeliverTitleRange(object service, List<string> proof)
    {
        var delivery = DeliverWithRetry(service, proof);
        Check(delivery == "ReceiptStored", $"localhost acknowledged the range ({delivery})", proof);
        Call(service, "Confirm");
        Check((string)Call(service, "States") == "Acknowledged,Acknowledged,Acknowledged",
            "the journal verified all three names against the Dinext receipt", proof);
    }

    private static string DeliverWithRetry(object service, List<string> proof = null)
    {
        var delivery = (string)Call(service, "Deliver");
        if (delivery != "Deferred/transport_failed" && delivery != "Deferred/transport_timeout")
            return delivery;
        proof?.Add("first delivery deferred and the same saved package was retried");
        return (string)Call(service, "Deliver");
    }

    private static void RunTitleHistory(MSP.Application app, string path, object service, List<string> proof, bool revoked)
    {
        var original = new[] { "Initial", "Second", "Third" };
        var revised = new[] { "Accepted", "Second revised", "Third revised" };
        string[] Titles() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
            .OrderBy(task => task.UniqueID).Select(task => task.Name).ToArray();

        if (!revoked && !app.ActiveProject.Saved)
            Check(app.FileSave(), "saved the synthetic history fixture before binding", proof);
        Check((string)Call(service, "Open") == "Unchanged" && Titles().SequenceEqual(original),
            "authenticated snapshot loaded for all three titles", proof);
        if (revoked)
        {
            var before = ReadSavedBytes(path);
            var states = (string)Call(service, "States");
            Check((string)Call(service, "SavedHistory") == "Redo", "redo candidate survived cold restart", proof);
            Reject("value_not_allowed", () => Call(service, "RedoSavedTitles"));
            Check(Titles().SequenceEqual(original) && ReadSavedBytes(path).SequenceEqual(before) &&
                (string)Call(service, "States") == states,
                "the withdrawn middle title rejected the complete redo with no document or queue changes", proof);
            Reject("В журнале нет сохранённых правок", () => Call(service, "Freeze"));
            proof.Add("the undone command remained outside the outbox after the profile changed");
            return;
        }

        Check((int)Call(service, "RenameMany", "1\tAccepted\r\n2\tSecond revised\r\n3\tThird revised") == 3 &&
            Titles().SequenceEqual(revised), "the journal applied one permitted three-title command", proof);
        Call(service, "Save");
        Check((string)Call(service, "SavedHistory") == "Undo" && (int)Call(service, "UndoSavedTitles") == 3 &&
            Titles().SequenceEqual(original) && (string)Call(service, "States") == "Undone,Undone,Undone",
            "undo restored all three native values and removed the complete command from publication", proof);
        Reject("В журнале нет сохранённых правок", () => Call(service, "Freeze"));
        Check(app.FileCloseEx(Save: Discard), "closed the saved undone MPP", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "OpenOffline") == "Unchanged" && Titles().SequenceEqual(original),
            "undo reopened from the saved MPP using the offline snapshot", proof);
        Check((string)Call(service, "SavedHistory") == "Redo" && (int)Call(service, "RedoSavedTitles") == 3 &&
            Titles().SequenceEqual(revised) && (string)Call(service, "SavedHistory") == "Undo",
            "redo reapplied the whole allowed range in Project", proof);
        Check((int)Call(service, "UndoSavedTitles") == 3 && Titles().SequenceEqual(original),
            "the repeated range was saved back to the original titles for the next Windows process", proof);
    }

    private static void RunStandalone(MSP.Application app, string path, List<string> proof)
    {
        Check(!app.ActiveProject.ReadOnly && Task(app).Name == "Initial", "standalone copy opened writable", proof);
        Task(app).Name = "Standalone";
        Check(Task(app).Name == "Standalone" && app.FileSave(), "standalone edit saved normally", proof);
        Check(app.FileCloseEx(Save: Discard), "standalone copy closed", proof);
        Check(app.FileOpenEx(Name: path, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            app.ActiveProject.ReadOnly && Task(app).Name == "Standalone", "standalone edit verified from disk", proof);
    }

    private static void ChangeExternalFile(MSP.Application app, string mode, List<string> proof)
    {
        var project = app.ActiveProject;
        if (mode == "external-text")
        {
            var changed = project.Tasks.get_UniqueID(2);
            Check(changed != null && string.IsNullOrEmpty(changed.Text12), "the protected field started empty", proof);
            changed.Text12 = "X05 external code";
            Check(changed.Text12 == "X05 external code", "changed Text12 only on native UID 2", proof);
        }
        else if (mode == "external-lookup")
        {
            AppendProbeRole(app, proof);
        }
        else
        {
            var properties = ReadProperty(project, "CustomDocumentProperties");
            var count = (int)ReadProperty(properties, "Count");
            var scope = Enumerable.Range(1, count).Select(index => ReadProperty(properties, "Item", index))
                .Single(property => (string)ReadProperty(property, "Name") == "DinextCheckpointScope");
            scope.GetType().InvokeMember("Value", BindingFlags.SetProperty, null, scope, new object[] { "X05 external scope" });
            Check((string)ReadProperty(scope, "Value") == "X05 external scope", "changed the saved binding identifier", proof);
        }
        Check(app.FileSave(), "saved the changed synthetic MPP outside the add-in", proof);
    }

    private static void CheckSplitRibbon(MSP.Application app, object service, List<string> proof)
    {
        Call(service, "ShowGantt");
        Check(app.SelectRow(1, false), "a task in the linked Gantt was selected", proof);
        app.StatusBar = false;
        var commands = (Office.CommandBars)app.CommandBars;
        commands.ExecuteMso("TaskSplit");
        Check((app.StatusBar as string) == "Разделение задачи в связанном с Dinext MPP недоступно.",
            "the TaskSplit ribbon command was canceled for the linked MPP", proof);
    }

    private static void CheckLegacyText(MSP.Application app, string path, object service, List<string> proof)
    {
        var saved = ReadSavedBytes(path);
        Call(service, "ShowTaskSheet");
        Check(!app.ActiveProject.Saved && ReadSavedBytes(path).SequenceEqual(saved),
            "Project marked the view dirty without changing the saved MPP", proof);
        var recovery = (string)Call(service, "Open");
        Check(recovery == "Unchanged", $"an older binding reopened from a saved text baseline ({recovery})", proof);
        Check(ReadSavedBytes(path).SequenceEqual(saved) && Task(app).Name == "Initial",
            "upgrading the earlier binding preserved the MPP bytes and task name", proof);
    }

    private static void CheckProjectRibbon(MSP.Application app, object service, List<string> proof, int processId, string path)
    {
        CheckSplitRibbon(app, service, proof);
        var commands = (Office.CommandBars)app.CommandBars;
        foreach (var id in new[] { "ChangeWorkingTime", "CustomFieldDialog" })
        {
            app.StatusBar = false;
            commands.ExecuteMso(id);
            Check((app.StatusBar as string) == "Изменение календарей и настраиваемых полей в связанном с Dinext MPP недоступно.",
                $"the {id} ribbon command was canceled before opening its editor", proof);
        }
        var plan = app.ActiveProject;
        const string projectInformation = "ProjectInformationDialog";
        var scheduleSettings = new { Calendar = plan.Calendar.Name, plan.ProjectStart, plan.ProjectFinish, plan.StatusDate };
        app.StatusBar = false;
        var linkedInformation = ExecuteMsoAndCloseDialog(commands, projectInformation, processId);
        Check(linkedInformation == null &&
            (app.StatusBar as string) == "Изменение параметров расписания в связанном с Dinext MPP недоступно." &&
            scheduleSettings.Equals(new { Calendar = plan.Calendar.Name, plan.ProjectStart, plan.ProjectFinish, plan.StatusDate }),
            "Project Information was canceled before opening its editor and the linked settings stayed the same", proof);
        var taskCount = plan.Tasks.Count;
        var subprojectCount = plan.Subprojects.Count;
        var resourceCount = plan.Resources.Count;
        var poolName = plan.ResourcePoolName;
        const string poolCommand = "ResourcesShare";
        const string poolBlocked = "Чтобы изменить общий пул ресурсов, закройте связанные с Dinext планы.";
        var compositionCommands = new[]
        {
            (Id: "SubprojectInsert", Message: "Вставка подпроекта в связанном с Dinext MPP недоступна."),
            (Id: poolCommand, Message: poolBlocked),
        };
        var linkedWindow = app.ActiveWindow;
        var standalone = Path.Combine(Path.GetDirectoryName(path), "standalone-probe.mpp");
        Check(app.FileOpenEx(Name: standalone, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            IsActive(app, standalone), "opened a separate synthetic MPP alongside the linked one", proof);
        var standaloneWindow = app.ActiveWindow;
        try
        {
            linkedWindow.Activate();
            Check(IsActive(app, path), "the linked MPP was active for the restricted commands", proof);
            var unprotected = new List<string>();
            foreach (var command in compositionCommands)
            {
                app.StatusBar = false;
                var dialog = ExecuteMsoAndCloseDialog(commands, command.Id, processId);
                if (dialog != null || (app.StatusBar as string) != command.Message)
                    unprotected.Add($"{command.Id} ({dialog ?? "no dialog"})");
                else
                    proof.Add($"the {command.Id} ribbon command was canceled before opening its dialog");
                Check(plan.Tasks.Count == taskCount && plan.Subprojects.Count == subprojectCount &&
                    plan.Resources.Count == resourceCount && plan.ResourcePoolName == poolName,
                    $"the {command.Id} ribbon command did not change the linked plan", proof);
            }
            if (unprotected.Count != 0)
                throw new InvalidOperationException($"Linked composition commands opened or bypassed the guard. {string.Join(", ", unprotected)}");

            standaloneWindow.Activate();
            Check(IsActive(app, standalone), "the ordinary MPP was active for the control commands", proof);
            Check(app.SelectRow(1, false), "a task in the ordinary MPP was selected", proof);
            var standaloneCommands = (Office.CommandBars)app.CommandBars;
            var ordinaryInformation = ExecuteMsoAndCloseDialog(standaloneCommands, projectInformation, processId);
            Check(ordinaryInformation != null &&
                (ordinaryInformation.StartsWith("Сведения о проекте", StringComparison.OrdinalIgnoreCase) ||
                 ordinaryInformation.StartsWith("Project Information", StringComparison.OrdinalIgnoreCase)),
                "the Project Information editor remained available for the ordinary MPP", proof);
            var ordinarySubproject = ExecuteMsoAndCloseDialog(standaloneCommands, "SubprojectInsert", processId);
            Check(ordinarySubproject == "Вставка проекта" || ordinarySubproject == "Insert Project",
                "the subproject dialog remained available for an ordinary MPP", proof);
            app.StatusBar = false;
            var dialogWhileLinked = ExecuteMsoAndCloseDialog(standaloneCommands, poolCommand, processId);
            Check(dialogWhileLinked == null && (app.StatusBar as string) == poolBlocked
                && plan.Resources.Count == resourceCount && plan.ResourcePoolName == poolName,
                "the ordinary MPP could not select the still-open linked plan as a resource pool", proof);

            linkedWindow.Activate();
            Check(IsActive(app, path) && app.FileCloseEx(Save: Discard),
                "closed only the linked synthetic MPP", proof);
            standaloneWindow.Activate();
            Check(IsActive(app, standalone), "the ordinary MPP remained open", proof);
            var dialogAfterClose = ExecuteMsoAndCloseDialog((Office.CommandBars)app.CommandBars, poolCommand, processId);
            Check(dialogAfterClose == "Общий доступ к ресурсам" || dialogAfterClose == "Share Resources",
                "the resource sharing dialog returned after the linked MPP closed", proof);
        }
        finally
        {
            standaloneWindow.Activate();
            if (IsActive(app, standalone))
                app.FileCloseEx(Save: Discard);
        }
    }

    private static void CheckVerifiedExport(MSP.Application app, string path, object service, Dictionary<string, object> config,
        List<string> proof, bool offline)
    {
        var originalTitle = (string)config["FixtureTaskTitle"];
        var editedTitle = (string)config["EditedTaskTitle"];
        var expectedType = config.TryGetValue("ExpectedTypeCode", out var type) ? type as string : null;
        if (offline)
        {
            Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
                (string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" &&
                Ready(() => app.ActiveProject.Tasks.Cast<MSP.Task>().Any(task => task?.Name == editedTitle &&
                    (expectedType == null || task.Text12 == expectedType))),
                "the cold Project process reopened the saved file and its journal with HTTP transport disabled", proof);
            return;
        }
        var original = ReadSavedBytes(path);
        using (var digest = SHA256.Create())
            proof.Add("Project rewrote raw metadata on open: " + !string.Equals(BitConverter.ToString(digest.ComputeHash(original)).Replace("-", ""),
                (string)config["ArtifactSha256"], StringComparison.OrdinalIgnoreCase));
        Check(!File.Exists(JournalConnectionPath(path)) && app.ActiveProject.RemoveFileProperties,
            "the downloaded file had no local mapping and was configured to remove saved properties", proof);
        Call(service, "ShowGantt");
        var target = app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == originalTitle);
        if (expectedType != null)
            Check(string.IsNullOrEmpty(target.Text12), "the verified download began without a task type in Text12", proof);
        var uid = target.UniqueID;
        var duration = target.Duration;
        var links = target.TaskDependencies.Count;
        target.Duration = Convert.ToInt32(duration) + 60;
        Check(!Equals(target.Duration, duration), "changed the working schedule in memory before binding", proof);
        Reject("Открытый график отличается", () => Call(service, "Open"));
        Check(!File.Exists(JournalConnectionPath(path)) && ReadSavedBytes(path).SequenceEqual(original),
            "the rejected unsaved schedule did not change the downloaded file or attach a journal", proof);
        Check(app.FileCloseEx(Save: Discard) && app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true),
            "reopened the verified download after discarding the unsaved edit", proof);
        Call(service, "ShowGantt");
        target = Ready(() => app.ActiveProject.Tasks.get_UniqueID(uid));
        Check((string)Call(service, "Open") == "Unchanged" && Ready(() => !app.ActiveProject.RemoveFileProperties) &&
            File.Exists(JournalConnectionPath(path)) && !ReadSavedBytes(path).SequenceEqual(original),
            "personal OAuth resolved the project and tasks and wrote the first native checkpoint", proof);
        if (expectedType != null)
            Check(target.Text12 == expectedType, "the first checkpoint included the task type authorized by Dinext", proof);
        Call(service, "Rename", uid, editedTitle);
        Call(service, "Save");
        Check(target.Name == editedTitle && Equals(target.Duration, duration) && target.TaskDependencies.Count == links,
            "the title edit saved in Project and kept the task duration and links", proof);
        var batch = (string)Call(service, "Freeze");
        Check((string)Call(service, "Deliver") == "ReceiptStored", "Dinext accepted the edit from the bound download", proof);
        Call(service, "Confirm");
        proof.Add($"Verified receipt batch {batch}");
    }

    private static void CheckOwnedSchedule(MSP.Application app, string path, object service, Dictionary<string, object> config,
        List<string> proof, bool offline)
    {
        MSP.Task[] Tasks() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
        MSP.Task UpdatedTask() => app.ActiveProject.Tasks.get_UniqueID((int)config["FixtureTaskUid"]);
        MSP.Assignment Assignment() => Tasks().SelectMany(task => task.Assignments.Cast<MSP.Assignment>()).Single();
        MSP.TimeScaleValue WorkDay(MSP.Assignment item, MSP.PjAssignmentTimescaledData field)
        {
            var day = Convert.ToDateTime(item.Start, CultureInfo.InvariantCulture).Date;
            return item.TimeScaleData(day, day.AddDays(1), field, MSP.PjTimescaleUnit.pjTimescaleDays)[1];
        }
        int SplitTask()
        {
            var task = UpdatedTask();
            var originalCount = task.SplitParts.Count;
            var splitStart = Convert.ToDateTime(task.Start, CultureInfo.InvariantCulture);
            task.Split(splitStart.AddHours(1), splitStart.AddHours(2));
            Check(task.SplitParts.Count != originalCount, "the direct split changed the open native task", proof);
            return originalCount;
        }
        string Schedule() => new JavaScriptSerializer().Serialize(new
        {
            Tasks = Tasks().Select(task => new { task.UniqueID, task.OutlineLevel, task.Manual, task.Start, task.Finish }).ToArray(),
            Dependencies = Tasks().SelectMany(task => task.TaskDependencies.Cast<MSP.TaskDependency>()
                .Where(link => link.From.UniqueID == task.UniqueID)).Select(link =>
                new { From = link.From.UniqueID, To = link.To.UniqueID, link.Lag, link.LagType, link.Type }).ToArray(),
            Resource = app.ActiveProject.Resources[1].UniqueID,
            Assignment = new { Assignment().Start, Assignment().Finish, Assignment().Work, Assignment().ActualWork },
        });
        void Reopen()
        {
            Check(app.FileCloseEx(Save: Discard), "closed F14 without saving the unrelated mutation", proof);
            Call(service, "DetachClosedDocument");
            Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                (string)Call(service, "OpenOffline") == "Unchanged", "reopened F14 from its saved checkpoint", proof);
        }
        void RejectUntracked(byte[] before, string operation)
        {
            Reject("checkpoint_mismatch", () => Call(service, "Save"));
            Reject("Reopen or save the journaled edit", () => Call(service, "Freeze"));
            Check(ReadSavedBytes(path).SequenceEqual(before), $"{operation} left the saved MPP bytes unchanged", proof);
            Check((string)Call(service, "States") == "Saved", $"{operation} did not enter the queue", proof);
        }

        Check(Tasks().Length == 11 && Tasks().Any(task => task.OutlineLevel == 3) &&
            Tasks().Any(task => (bool)task.Manual) && !(bool)UpdatedTask().Manual &&
            UpdatedTask().TaskDependencies.Count > 0 && app.ActiveProject.Resources.Count == 1 &&
            Convert.ToInt32(Assignment().ActualWork, CultureInfo.InvariantCulture) == 120,
            "the native F14 contained its hierarchy, links, resource, assignment and actual work", proof);
        if (!offline)
        {
            Call(service, "ShowGantt");
            if (!app.ActiveProject.Saved)
                Check(app.FileSave(), "saved the synthetic working copy before binding", proof);
            var boundBytes = ReadSavedBytes(path);
            Call(service, "PinBeforeCheckpoint");
            var originalParts = SplitTask();
            Reject("Расписание MPP изменилось после привязки", () => Call(service, "Open"));
            Check(File.Exists(JournalConnectionPath(path)) && ReadSavedBytes(path).SequenceEqual(boundBytes),
                "a split between binding and the first checkpoint was rejected", proof);
            Check(app.FileCloseEx(Save: Discard), "discarded the change before the first checkpoint", proof);
            Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true), "reopened the original F14 copy", proof);
            Call(service, "ShowGantt");
            Check((string)Call(service, "Open") == "Unchanged" && UpdatedTask().SplitParts.Count == originalParts,
                "the authorized F14 schedule was sealed from the saved copy", proof);
            return;
        }

        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
            (string)Call(service, "OpenOffline") == "Unchanged", "the cold Project process opened F14 offline", proof);
        var original = Schedule();
        const string title = "F14 from Project";
        Call(service, "SetTaskType", UpdatedTask().UniqueID, (string)config["TaskTypeId"], title);
        Call(service, "Save");
        Check(UpdatedTask().Name == title && UpdatedTask().Text12 == (string)config["TaskTypeCode"] &&
            Schedule() == original && (string)Call(service, "States") == "Saved",
            "saved the validated title and type while preserving schedule values", proof);

        var saved = ReadSavedBytes(path);
        var assignment = Assignment();
        WorkDay(assignment, MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledActualWork).Value = 90;
        Check(Schedule() != original, "the direct timescaled edit changed the open native schedule", proof);
        RejectUntracked(saved, "the direct timescaled edit");
        Reopen();
        Check(Schedule() == original && UpdatedTask().Name == title, "reopening restored the protected schedule", proof);

        saved = ReadSavedBytes(path);
        var count = SplitTask();
        RejectUntracked(saved, "the direct split");
        Reopen();
        Check(Schedule() == original && UpdatedTask().SplitParts.Count == count,
            "the direct split was kept out of the saved MPP and the queue", proof);

        saved = ReadSavedBytes(path);
        assignment = Assignment();
        const MSP.PjAssignmentTimescaledData baselineWork = MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledBaselineWork;
        var baselineTotal = assignment.BaselineWork;
        var baselineDay = WorkDay(assignment, baselineWork).Value;
        WorkDay(assignment, baselineWork).Value = Equals(baselineDay, "90") ? 60 : 90;
        Check(!Equals(WorkDay(assignment, baselineWork).Value, baselineDay) && Equals(assignment.BaselineWork, baselineTotal) &&
            Schedule() == original, "the native baseline cell changed independently of the assignment total", proof);
        RejectUntracked(saved, "the independent baseline edit");
        Reopen();
        Check(Equals(WorkDay(Assignment(), baselineWork).Value, baselineDay), "reopening restored the baseline cell", proof);

        Call(service, "Freeze");
        Check(DeliverWithRetry(service) == "ReceiptStored", "localhost accepted the saved edit of the F14 task", proof);
        Call(service, "Confirm");
        Check((string)Call(service, "States") == "Acknowledged" && Schedule() == original,
            "the F14 receipt confirmed only the authorized task changes", proof);
    }

    private static void CheckTaskTypeContext(MSP.Application app, string path, object service, string code,
        List<string> proof, bool offline)
    {
        Check(Task(app).Text12 == code, "native Text12 contained the synthetic fixture code", proof);
        if (offline)
        {
            Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
                (string)Call(service, "OpenOffline") == "Unchanged" && Task(app).Name == "Accepted",
                "a cold Project process restored the typed rule context from the local snapshot", proof);
        }
        else
        {
            if (!app.ActiveProject.Saved)
                Check(app.FileSave(), "saved the native code before binding the MPP", proof);
            Check((string)Call(service, "Open") == "Unchanged" && File.Exists(JournalConnectionPath(path)),
                "the MPP used the protected working connection on localhost", proof);
        }

        var title = offline ? "Offline" : "Accepted";
        var before = ReadSavedBytes(path);
        Call(service, "Rename", Uid, title);
        Check(Task(app).Name == title && Task(app).Text12 == code, "the title passed the task type rule in Project", proof);
        Call(service, "Save");
        Check(!ReadSavedBytes(path).SequenceEqual(before), "the validated title was saved in the linked MPP", proof);
        if (offline)
            Check(Guid.TryParse((string)Call(service, "Freeze"), out _), "the titles were queued from the local snapshot", proof);
    }

    private static void CheckTaskTypeEdit(MSP.Application app, string path, object service, Dictionary<string, object> config,
        List<string> proof, bool offline)
    {
        var original = (string)config["TaskTypeCode"];
        var changed = (string)config["OtherTaskTypeCode"];
        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
            (string)Call(service, "OpenOffline") == "Unchanged", "the typed journal reopened from the local snapshot", proof);
        if (offline)
        {
            Check(Task(app).Text12 == original, "the persisted MPP contained the original code", proof);
            TryNative(() => { Task(app).Text12 = "Outside the journal"; });
            Check(Task(app).Text12 == original, "a native untracked type write was canceled", proof);
            Reject("type_id_invalid", () => Call(service, "SetTaskType", Uid, "not-a-visible-task-type", null));
            Reject("required", () => Call(service, "SetTaskType", Uid, "", "Requires type"));
            Check(Task(app).Text12 == original && Task(app).Name == "Initial" &&
                (string)Call(service, "States") == "", "invalid and incomplete changes were rejected before mutation", proof);
            Call(service, "SetTaskType", Uid, changed, null);
            Check(Task(app).Text12 == changed && (string)Call(service, "States") == "Applied",
                "the journal changed the mapped native Text12 value", proof);
            Call(service, "Save");
            Check((int)Call(service, "UndoSavedTitles") == 1 && Task(app).Text12 == original,
                "journal undo restored the persisted type", proof);
            Check((int)Call(service, "RedoSavedTitles") == 1 && Task(app).Text12 == changed,
                "journal redo reapplied the persisted type", proof);
            Check(Guid.TryParse((string)Call(service, "Freeze"), out _), "the saved type was queued from the local snapshot", proof);
            return;
        }

        Check(Task(app).Text12 == changed, "a new Project process read the changed type from the MPP", proof);
        var rejected = DeliverWithRetry(service);
        Check(rejected == "Conflict/stale_revision" || rejected == "Conflict/stale_task",
            "localhost rejected the stale type update", proof);
        var entries = new JavaScriptSerializer().Deserialize<Dictionary<string, object>[]>((string)Call(service, "PreviewConflict"));
        var task = entries.Single();
        var types = (Dictionary<string, object>)task["TaskType"];
        Check(!(bool)task["HasTitle"] && (string)types["BaseTypeId"] == original &&
            (string)types["LocalTypeId"] == changed && types["ServerTypeId"] == null,
            "the type conflict showed the base, local and server values", proof);

        var choice = (string)config["Choice"];
        var expected = choice == "KeepLocal" ? changed : choice == "UseCorrected" ? original : "";
        var replacement = (string)Call(service, "ResolveTaskTypeConflict", (string)task["TaskId"], choice,
            choice == "UseCorrected" ? original : "");
        Check((Task(app).Text12 ?? "") == expected, "the chosen code was written to the native MPP", proof);
        if (choice == "UseServer")
        {
            Check(replacement == "", "adopting the server type did not queue another write", proof);
        }
        else
        {
            if (choice == "UseCorrected")
            {
                Call(service, "SetTaskType", Uid, changed, null);
                Call(service, "Save");
                Check(Task(app).Text12 == changed, "a later type edit was saved while the corrected batch was queued", proof);
            }
            Check(Guid.TryParse(replacement, out _) && DeliverWithRetry(service) == "ReceiptStored",
                "the new type update received a localhost receipt", proof);
            Call(service, "Confirm");
            var states = (string)Call(service, "States");
            if (choice == "UseCorrected")
            {
                Check(states.EndsWith("Acknowledged,Saved", StringComparison.Ordinal),
                    "the corrected receipt was confirmed and the later saved type stayed pending", proof);
                Check(Guid.TryParse((string)Call(service, "Freeze"), out _) && DeliverWithRetry(service) == "ReceiptStored",
                    "the later type edit used the acknowledged version and received its own receipt", proof);
                Call(service, "Confirm");
                expected = changed;
            }
            Check(((string)Call(service, "States")).EndsWith("Acknowledged", StringComparison.Ordinal),
                "the receipts matched the persisted MPP and the authenticated server snapshot", proof);
        }
        Check(app.FileCloseEx(Save: Discard), "closed the resolved MPP", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (Task(app).Text12 ?? "") == expected, "reopened the resolved type from the native MPP", proof);
    }

    private static void CheckTaskTypeRange(MSP.Application app, string path, object service, Dictionary<string, object> config,
        List<string> proof)
    {
        var original = (string)config["TaskTypeCode"];
        var changed = (string)config["OtherTaskTypeCode"];
        MSP.Task Row(int uid) => app.ActiveProject.Tasks.get_UniqueID(uid);
        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")) &&
            (string)Call(service, "OpenOffline") == "Unchanged" &&
            Enumerable.Range(1, 3).All(uid => Row(uid).Text12 == original),
            "a cold Project process opened the three related tasks from the local snapshot", proof);
        var before = ReadSavedBytes(path);
        var originalTitles = Enumerable.Range(1, 3).Select(uid => Row(uid).Name).ToArray();
        var bad = "1\tFirst amendment\t" + changed + "\r\n2\tRequires type\t\r\n3\tRequires type";
        Reject("required (row 2)", () => Call(service, "RenameMany", bad));
        Check((string)Call(service, "States") == "" && ReadSavedBytes(path).SequenceEqual(before) &&
            Enumerable.Range(1, 3).All(uid => Row(uid).Name == originalTitles[uid - 1] && Row(uid).Text12 == original),
            "the rule on the middle row rejected the whole range before the first native or journal write", proof);

        var valid = "1\tFirst amendment\t" + changed + "\r\n2\t\t\r\n3\tRequires type";
        Check((int)Call(service, "RenameMany", valid) == 3 && (string)Call(service, "States") == "Applied,Applied,Applied",
            "the journal applied three validated rows", proof);
        Check(Row(1).Name == "First amendment" && Row(1).Text12 == changed &&
            Row(2).Name == "Second" && string.IsNullOrEmpty(Row(2).Text12) &&
            Row(3).Name == "Requires type" && Row(3).Text12 == original,
            "Project kept omitted fields and cleared the explicitly empty type", proof);
        Call(service, "Save");
        Check(!ReadSavedBytes(path).SequenceEqual(before) && (string)Call(service, "States") == "Saved,Saved,Saved",
            "one verified native checkpoint saved the three rows together", proof);

        Check(app.FileCloseEx(Save: Discard), "closed the MPP after the range save", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "OpenOffline") == "Unchanged" &&
            Row(1).Name == "First amendment" && Row(1).Text12 == changed &&
            Row(2).Name == "Second" && string.IsNullOrEmpty(Row(2).Text12) &&
            Row(3).Name == "Requires type" && Row(3).Text12 == original,
            "all title and type values survived reopening the original MPP", proof);
        Check(Guid.TryParse((string)Call(service, "Freeze"), out _) && DeliverWithRetry(service) == "ReceiptStored",
            "localhost accepted the mixed three-task batch", proof);
        Call(service, "Confirm");
        Check((string)Call(service, "States") == "Acknowledged,Acknowledged,Acknowledged",
            "the receipt confirmed all three task updates", proof);
    }

    private static void CheckLookupBoundary(MSP.Application app, string path, object service, List<string> proof)
    {
        Check(app.CustomFieldValueListAdd(LookupField, "First approved role") &&
            app.CustomFieldValueListAdd(LookupField, "Second approved role") &&
            app.CustomFieldProperties(LookupField, MSP.PjCustomFieldAttribute.pjFieldAttributeValueList,
                MSP.PjSummaryCalc.pjCalcNone, false, false) &&
            app.CustomFieldValueList(LookupField, ListDefault: false, RestrictToList: true, AppendNew: false,
                PromptOnNew: false) && app.FileSave(), "saved two roles in the synthetic lookup before linking", proof);
        Check((string)Call(service, "Open") == "Unchanged", "linked the MPP with the current localhost snapshot", proof);
        Check(File.Exists(JournalConnectionPath(path)), "the synthetic MPP used the protected working connection", proof);
        var original = ReadSavedBytes(path);
        Call(service, "Rename", Uid, "Accepted");
        Check(Task(app).Name == "Accepted" && (string)Call(service, "States") == "Applied",
            "a valid title was pending before the native lookup edit", proof);

        AppendProbeRole(app, proof);
        Reject("project_task_lookup_changed", () => Call(service, "Save"));
        Check(ReadSavedBytes(path).SequenceEqual(original) && (string)Call(service, "States") == "Applied",
            "the changed lookup did not persist or advance the journal state", proof);
        Check(app.CustomFieldValueListDelete(LookupField, 3), "removed the third role from the synthetic lookup", proof);
        Call(service, "Save");
        var saved = ReadSavedBytes(path);
        Check((string)Call(service, "States") == "Saved" && !saved.SequenceEqual(original),
            "the validated title saved with the original two roles", proof);

        AppendProbeRole(app, proof);
        Reject("project_task_lookup_changed", () => Call(service, "Freeze"));
        Check(ReadSavedBytes(path).SequenceEqual(saved) && (string)Call(service, "States") == "Saved",
            "the changed lookup did not queue the saved title", proof);
        Check(app.CustomFieldValueListDelete(LookupField, 3), "restored the original lookup before queueing", proof);
        Check(Guid.TryParse((string)Call(service, "Freeze"), out _), "the saved title could be queued after restoring the lookup", proof);
    }

    private static void AppendProbeRole(MSP.Application app, List<string> proof)
    {
        const string extra = "Unapproved third role";
        Check(app.CustomFieldValueListAdd(LookupField, extra, Index: 3) &&
            app.CustomFieldValueListGetItem(LookupField, MSP.PjValueListItem.pjValueListValue, 3) == extra,
            "Project added a third role in memory through its object model", proof);
    }

    private static void CheckCompositionBoundary(MSP.Application app, string path, object service, List<string> proof)
    {
        var linkedWindow = app.ActiveWindow;
        var poolPath = Path.Combine(Path.GetDirectoryName(path), "standalone-probe.mpp");
        Check(app.FileOpenEx(Name: poolPath, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            IsActive(app, poolPath) && app.ActiveProject.Resources.Count == 0,
            "an empty resource pool was opened from a separate test file", proof);
        var poolWindow = app.ActiveWindow;

        void AttachEmptyPool() =>
            Check(app.ResourceSharing(Share: true, Name: Path.GetFileName(poolPath), Pool: true) &&
                app.ActiveProject.Resources.Count == 0 &&
                string.Equals(app.ActiveProject.ResourcePoolName, poolPath, StringComparison.OrdinalIgnoreCase),
                "Project linked an empty pool through its object model", proof);

        void DetachEmptyPool() =>
            Check(app.ResourceSharing(Share: false) &&
                string.Equals(app.ActiveProject.ResourcePoolName, path, StringComparison.OrdinalIgnoreCase),
                "the synthetic MPP returned to its own resources", proof);

        try
        {
            linkedWindow.Activate();
            Check(IsActive(app, path), "the synthetic MPP was active before binding", proof);
            AttachEmptyPool();
            Check(app.FileSave(), "the unbound MPP with the empty pool saved normally", proof);
            Reject("общий пул ресурсов", () => Call(service, "Open"));
            Check(!File.Exists(JournalConnectionPath(path)), "binding with an empty pool did not create a connection", proof);
            DetachEmptyPool();
            Check(app.FileSave(), "the unbound MPP saved after detaching the pool", proof);

            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: true, proof);
            Check(app.FileSave(), "the ordinary resource pool saved before attempting the binding", proof);
            var unbound = ReadSavedBytes(path);
            Reject("общий пул ресурсов", () => Call(service, "Open"));
            Check(!File.Exists(JournalConnectionPath(path)) && ReadSavedBytes(path).SequenceEqual(unbound),
                "binding the shared pool did not create a connection or rewrite the MPP", proof);
            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: false, proof);
            Check(app.FileSave(), "the unbound MPP saved after the ordinary plan detached", proof);

            Check((string)Call(service, "Open") == "Unchanged", "the linked MPP opened with the current localhost snapshot", proof);
            var original = ReadSavedBytes(path);
            Call(service, "Rename", Uid, "Accepted");
            Check(Task(app).Name == "Accepted" && (string)Call(service, "States") == "Applied",
                "the validated title was pending save in Project", proof);

            AttachEmptyPool();
            Reject("общий пул ресурсов", () => Call(service, "Save"));
            Check(ReadSavedBytes(path).SequenceEqual(original) && (string)Call(service, "States") == "Applied",
                "the rejected pool link did not change the MPP bytes or journal state", proof);

            DetachEmptyPool();
            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: true, proof);
            Reject("общий пул ресурсов", () => Call(service, "Save"));
            Check(ReadSavedBytes(path).SequenceEqual(original) && (string)Call(service, "States") == "Applied",
                "the empty sharer did not advance the journal or rewrite the pool MPP", proof);
            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: false, proof);
            Call(service, "Save");
            var saved = ReadSavedBytes(path);
            Check((string)Call(service, "States") == "Saved" && !saved.SequenceEqual(original),
                "the authorized title was saved after detaching the empty pool", proof);

            AttachEmptyPool();
            Reject("общий пул ресурсов", () => Call(service, "Freeze"));
            Check((string)Call(service, "States") == "Saved" && ReadSavedBytes(path).SequenceEqual(saved),
                "the saved title remained unqueued and the MPP unchanged while the pool was attached", proof);
            DetachEmptyPool();

            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: true, proof);
            Reject("общий пул ресурсов", () => Call(service, "Freeze"));
            Check((string)Call(service, "States") == "Saved" && ReadSavedBytes(path).SequenceEqual(saved),
                "the saved title remained unqueued and the MPP unchanged while the ordinary plan shared it", proof);
            SetEmptySharer(app, poolWindow, linkedWindow, poolPath, path, share: false, proof);
            Check(Guid.TryParse((string)Call(service, "Freeze"), out _), "only the saved title was queued", proof);
        }
        finally
        {
            poolWindow.Activate();
            if (IsActive(app, poolPath))
                app.FileCloseEx(Save: Discard);
        }
    }

    private static void CheckCompositionOffline(MSP.Application app, string path, object service, List<string> proof)
    {
        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")),
            "the cold Project process received no probe token", proof);
        var linkedWindow = app.ActiveWindow;
        var sharerPath = Path.Combine(Path.GetDirectoryName(path), "standalone-probe.mpp");
        var saved = ReadSavedBytes(path);
        Check(app.FileOpenEx(Name: sharerPath, NoAuto: true, DoNotLoadFromEnterprise: true) && IsActive(app, sharerPath),
            "the ordinary MPP opened in the cold Project process", proof);
        var sharerWindow = app.ActiveWindow;
        try
        {
            SetEmptySharer(app, sharerWindow, linkedWindow, sharerPath, path, share: true, proof);
            Reject("общий пул ресурсов", () => Call(service, "OpenOffline"));
            Check(ReadSavedBytes(path).SequenceEqual(saved), "the rejected offline open preserved the saved MPP", proof);
            SetEmptySharer(app, sharerWindow, linkedWindow, sharerPath, path, share: false, proof);
            Check((string)Call(service, "OpenOffline") == "Unchanged" && Task(app).Name == "Accepted" &&
                (string)Call(service, "States") == "Queued", "the saved title and queue reopened offline after detaching the sharer", proof);
        }
        finally
        {
            sharerWindow.Activate();
            if (IsActive(app, sharerPath))
                app.FileCloseEx(Save: Discard);
        }
    }

    private static void SetEmptySharer(MSP.Application app, MSP.Window sharerWindow, MSP.Window linkedWindow,
        string sharerPath, string linkedPath, bool share, List<string> proof)
    {
        sharerWindow.Activate();
        Check(IsActive(app, sharerPath) && app.ActiveProject.Resources.Count == 0,
            "the ordinary synthetic sharer had no resources", proof);
        var sharingChanged = share
            ? app.ResourceSharing(Share: true, Name: Path.GetFileName(linkedPath), Pool: true)
            : app.ResourceSharing(Share: false);
        Check(sharingChanged && string.Equals(app.ActiveProject.ResourcePoolName, share ? linkedPath : sharerPath,
                StringComparison.OrdinalIgnoreCase),
            share ? "the empty ordinary MPP used the linked plan as its pool" : "the ordinary MPP detached the linked pool",
            proof);
        linkedWindow.Activate();
        Check(IsActive(app, linkedPath) && app.ActiveProject.Resources.Count == 0 &&
            string.Equals(app.ActiveProject.ResourcePoolName, linkedPath, StringComparison.OrdinalIgnoreCase),
            "the linked MPP still reported its own path and zero resources", proof);
    }

    private static void CheckBaselineRibbon(MSP.Application app, string path, object service, List<string> proof, int processId)
    {
        var task = Task(app);
        var start = new DateTime(2030, 6, 10, 9, 0, 0);
        task.Start = start;
        task.Finish = start.AddHours(8);
        Check(app.BaselineSave(All: true, SetDefaults: false) && Convert.ToDateTime(task.BaselineStart) == start,
            "the synthetic MPP had a saved baseline before linking", proof);

        task.Start = start.AddDays(1);
        task.Finish = start.AddDays(1).AddHours(8);
        Check(Convert.ToDateTime(task.Start) != Convert.ToDateTime(task.BaselineStart) && app.FileSave(),
            "the current dates differed from the baseline in the saved MPP", proof);
        Check((string)Call(service, "Open") == "Unchanged", "the scheduled synthetic MPP was linked on localhost", proof);

        var baseline = new { task.BaselineStart, task.BaselineFinish, task.BaselineWork };
        var saved = ReadSavedBytes(path);
        var linkedWindow = app.ActiveWindow;
        var blockedReason = "Установка и очистка базового плана недоступны в связанном с Dinext MPP.";
        var ids = new[] { "BaselineSave", "BaselineClear" };
        var missed = new List<string>();
        var commands = (Office.CommandBars)app.CommandBars;
        foreach (var id in ids)
        {
            app.StatusBar = false;
            var dialog = ExecuteMsoAndCloseDialog(commands, id, processId);
            if (dialog != null || (app.StatusBar as string) != blockedReason)
                missed.Add($"{id} ({dialog ?? "no dialog"})");
            else
                proof.Add($"{id} canceled before its dialog and reported the reason");
        }
#if BASELINE_COMMAND_SEARCH
        CheckBaselineSearch(app, path, proof, processId, blockedReason);
#endif

        Check(Ready(() => app.SelectRow(1, false)), "the existing synthetic task was selected", proof);
        foreach (var all in new[] { true, false })
        {
            Check(!app.BaselineSave(All: all, SetDefaults: false) &&
                Ready(() => baseline.Equals(new { task.BaselineStart, task.BaselineFinish, task.BaselineWork })),
                $"native BaselineSave preserved the initial baseline (all tasks: {all})", proof);
            Check(!app.BaselineClear(All: all, From: 0) &&
                Ready(() => baseline.Equals(new { task.BaselineStart, task.BaselineFinish, task.BaselineWork })),
                $"native BaselineClear preserved the initial baseline (all tasks: {all})", proof);
        }
        Check(ReadSavedBytes(path).SequenceEqual(saved) && (string)Call(service, "States") == "",
            "neither the saved MPP nor the empty queue changed during baseline commands", proof);

        var ordinary = Path.Combine(Path.GetDirectoryName(path), "standalone-probe.mpp");
        Check(app.FileOpenEx(Name: ordinary, NoAuto: true, DoNotLoadFromEnterprise: true) && IsActive(app, ordinary),
            "an ordinary synthetic MPP was active for the baseline control", proof);
        try
        {
            var ordinaryTask = Task(app);
            ordinaryTask.Start = start;
            ordinaryTask.Finish = start.AddHours(8);
            Check(app.BaselineSave(All: true, SetDefaults: false) && Convert.ToDateTime(ordinaryTask.BaselineStart) == start,
                "a native baseline remained writable for the ordinary MPP", proof);
            var ordinaryCommands = (Office.CommandBars)app.CommandBars;
            foreach (var id in ids)
            {
                var dialog = ExecuteMsoAndCloseDialog(ordinaryCommands, id, processId);
                Check(dialog != null && (dialog.IndexOf("базов", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dialog.IndexOf("baseline", StringComparison.OrdinalIgnoreCase) >= 0),
                    $"the ordinary MPP still opened its {id} dialog ({dialog})", proof);
            }
#if BASELINE_COMMAND_SEARCH
            CheckBaselineSearch(app, ordinary, proof, processId);
#endif
        }
        finally
        {
            if (IsActive(app, ordinary))
                app.FileCloseEx(Save: Discard);
            linkedWindow.Activate();
        }

        if (missed.Count != 0)
            throw new InvalidOperationException($"Linked baseline commands opened or bypassed the guard. {string.Join(", ", missed)}");
    }

    private static string JournalConnectionPath(string path)
    {
        using (var hash = SHA256.Create())
        {
            var key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Dinext", "Project", "Journal", key + ".connection");
        }
    }

    private static string ExecuteMsoAndCloseDialog(Office.CommandBars commands, string command, int processId) =>
        ExecuteAndCloseDialog(() => commands.ExecuteMso(command), command, processId);

    private static string ExecuteAndCloseDialog(Action execute, string command, int processId)
    {
        var existing = VisibleDialogs(processId).ToArray();
        string title = null;
        using (var finished = new ManualResetEvent(false))
        using (var opened = new ManualResetEvent(false))
        {
            var observer = new Thread(() =>
            {
                while (!finished.WaitOne(30))
                {
                    foreach (var dialog in VisibleDialogs(processId).Except(existing))
                    {
                        if (title == null)
                        {
                            var caption = new StringBuilder(256);
                            GetWindowText(dialog, caption, caption.Capacity);
                            title = caption.ToString();
                        }
                        opened.Set();
                        PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    }
                }
            }) { IsBackground = true };
            observer.Start();
            COMException error = null;
            try { execute(); }
            catch (COMException failure) { error = failure; }
            finally
            {
                opened.WaitOne(900);
                finished.Set();
                observer.Join();
            }
            if (error != null && !opened.WaitOne(0))
                throw new InvalidOperationException($"Project did not open the {command} dialog (0x{error.HResult:X8}).", error);
            return title;
        }
    }

    private static IEnumerable<IntPtr> VisibleDialogs(int processId)
    {
        var matches = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var ownerProcess);
            if (ownerProcess == processId && IsWindowVisible(window) && GetWindow(window, 4) != IntPtr.Zero)
            {
                var name = new StringBuilder(64);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() == "#32770" || name.ToString() == "JWinproj-MLSDialog")
                    matches.Add(window);
            }
            return true;
        }, IntPtr.Zero);
        return matches;
    }

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static object ReadProperty(object instance, string field, params object[] arguments) =>
        instance.GetType().InvokeMember(field, BindingFlags.GetProperty, null, instance, arguments);

    private static void CheckExternalFileRejection(string path, object service, string mode, List<string> proof)
    {
        Check(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")),
            "no process token supplied at cold start", proof);
        var saved = ReadSavedBytes(path);
        var (reason, rejected) = mode == "working-external-text"
            ? ("UID 2", "identified native UID 2 and refused admission")
            : mode == "working-external-lookup"
                ? ("project_task_lookup_changed", "refused to open a file with a changed lookup")
                : ("saved MPP checkpoint does not belong", "refused to open a different checkpoint scope");
        Reject(reason, () => Call(service, "OpenOffline"));
        proof.Add(rejected);
        Reject("Open the synthetic MPP journal first.", () => Call(service, "Freeze"));
        Check(ReadSavedBytes(path).SequenceEqual(saved), "refused to queue the modified plan without rewriting the MPP", proof);
    }

    private static Office.COMAddIn FindAddIn(MSP.Application app)
    {
        var addIns = (Office.COMAddIns)app.COMAddIns;
        for (var index = 1; index <= addIns.Count; index++)
        {
            object key = index;
            var entry = addIns.Item(ref key);
            if (entry.ProgId == ProgId)
                return entry;
        }
        return null;
    }

    private static object Call(object instance, string name, params object[] args) =>
        Ready(() => instance.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, instance, args));

    private static Dictionary<string, object> ReadProbeConfiguration() =>
        new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
            File.ReadAllText(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_CONFIG")));

    private static MSP.Task Task(MSP.Application app) => app.ActiveProject.Tasks.get_UniqueID(Uid);

    private static byte[] ReadSavedBytes(string path)
    {
        using (var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var bytes = new MemoryStream())
        {
            source.CopyTo(bytes);
            return bytes.ToArray();
        }
    }

    private static bool IsActive(MSP.Application app, string path) =>
        string.Equals(app.ActiveProject?.FullName, path, StringComparison.OrdinalIgnoreCase);

    private static bool OwnsProject(int pid)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var projects = Process.GetProcessesByName("WINPROJ").Where(project => project.SessionId == session).ToArray();
        return projects.Length == 1 && projects[0].Id == pid;
    }

    private static void Check(bool condition, string assertion, List<string> proof)
    {
        if (!condition)
            throw new InvalidOperationException("Unconfirmed: " + assertion);
        proof.Add(assertion);
    }

    private static void Reject(string reason, Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            if (error.GetBaseException().Message.IndexOf(reason, StringComparison.Ordinal) >= 0)
                return;
            throw new InvalidOperationException("The operation failed for an unexpected reason.", error);
        }
        throw new InvalidOperationException("The prohibited operation returned successfully.");
    }

    private static void TryNative(Action action)
    {
        try { action(); }
        catch (COMException error) when (error.HResult == 1004 || error.HResult == unchecked((int)0x800A03EC) ||
            error.HResult == unchecked((int)0x800A044D)) { }
    }

    private static bool Canceled(string trace, int offset, string command) =>
        File.ReadLines(trace).Skip(offset).Any(line => line.Contains("\"Action\":\"" + command + "\"") &&
            line.Contains("\"CancelBefore\":false") && line.Contains("\"CancelAfter\":true"));

    private static void WriteReport(string path, List<string> proof, bool passed) =>
        File.WriteAllText(path, new JavaScriptSerializer().Serialize(new { Passed = passed, Verified = proof }));

    private static T Ready<T>(Func<T> command)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return command(); }
            catch (COMException error) when (elapsed.Elapsed < TimeSpan.FromSeconds(20) &&
                (error.HResult == unchecked((int)0x80010001) || error.HResult == unchecked((int)0x800401E3)))
            {
                Thread.Sleep(100);
            }
        }
    }
}
