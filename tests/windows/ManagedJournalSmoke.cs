using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;
using Office = Microsoft.Office.Core;

internal static class ManagedJournalSmoke
{
    private const string ProgId = "Dinext.Project.AddIn";
    private const int Uid = 1;
    private const MSP.PjSaveType Discard = MSP.PjSaveType.pjDoNotSave;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "prepare")
            return Prepare(Path.GetFullPath(args[1]));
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
            if (args[0] == "managed")
                RunManaged(app, planPath, proof);
            else if (args[0] == "standalone")
                RunStandalone(app, planPath, proof);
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

    private static int Prepare(string path)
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
            var task = plan.Tasks.Add("Initial");
            task.Manual = true;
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

    private static void RunStandalone(MSP.Application app, string path, List<string> proof)
    {
        Check(!app.ActiveProject.ReadOnly && Task(app).Name == "Initial", "standalone copy opened writable", proof);
        Task(app).Name = "Standalone";
        Check(Task(app).Name == "Standalone" && app.FileSave(), "standalone edit saved normally", proof);
        Check(app.FileCloseEx(Save: Discard), "standalone copy closed", proof);
        Check(app.FileOpenEx(Name: path, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            app.ActiveProject.ReadOnly && Task(app).Name == "Standalone", "standalone edit verified from disk", proof);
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
        catch (Exception error) when (error.GetBaseException().Message.IndexOf(reason, StringComparison.Ordinal) >= 0)
        {
            return;
        }
        throw new InvalidOperationException("The prohibited operation returned successfully.");
    }

    private static void TryNative(Action action)
    {
        try { action(); }
        catch (COMException error) when (error.HResult == unchecked((int)0x800A03EC) ||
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
