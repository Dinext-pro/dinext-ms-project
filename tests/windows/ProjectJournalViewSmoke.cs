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

internal static class ProjectJournalViewSmoke
{
    private const MSP.PjSaveType Discard = MSP.PjSaveType.pjDoNotSave;
    private const int ProjectCommandCanceled = 1004;
    private const string AdmissionReason = "Для работы с журналом оставьте во всех окнах MPP одну панель";
    private static readonly (MSP.PjViewType View, MSP.PjViewScreen Screen)[] RestrictedViews =
    {
        (MSP.PjViewType.pjViewTaskUsage, MSP.PjViewScreen.pjTaskUsage),
        (MSP.PjViewType.pjViewResourceUsage, MSP.PjViewScreen.pjResourceUsage),
        (MSP.PjViewType.pjViewTaskDetailsForm, MSP.PjViewScreen.pjTaskDetailsForm),
    };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "working-views" || !int.TryParse(args[1], out var pid) || !OwnsProject(pid))
            return 2;

        var linked = Path.GetFullPath(args[2]);
        var unbound = Path.Combine(Path.GetDirectoryName(linked), "standalone-probe.mpp");
        if (Path.GetFileName(linked) != "journal-probe.mpp" || !File.Exists(unbound) || File.Exists(args[3]))
            return 2;

        MSP.Application app = null;
        var proof = new List<string>();
        var passed = false;
        try
        {
            app = GetProject(pid, linked);
            app.DisplayAlerts = false;
            Run(app, linked, unbound, proof);
            passed = true;
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            try
            {
                if (app != null && OwnsProject(pid) && app.Projects.Cast<MSP.Project>()
                        .All(project => IsPath(project, linked) || IsPath(project, unbound)))
                    app.Quit(Discard);
            }
            finally
            {
                if (app != null)
                    Marshal.FinalReleaseComObject(app);
                File.WriteAllText(args[3], new JavaScriptSerializer().Serialize(new { Passed = passed, Proof = proof }));
            }
        }
    }

    private static void Run(MSP.Application app, string linked, string unbound, List<string> proof)
    {
        var addIn = app.COMAddIns.Item("Dinext.Project.AddIn");
        var service = addIn.Object;
        Check(addIn.Connect && service != null, "Working VSTO automation loaded.", proof);

        ApplySinglePane(app, MSP.PjViewType.pjViewGantt, MSP.PjViewScreen.pjGantt);
        Check(app.ViewApplyEx(Toggle: true, BuiltInView: MSP.PjViewType.pjViewTaskForm) &&
            Screen(app.ActiveWindow.BottomPane) == MSP.PjViewScreen.pjTaskForm,
            "An unbound MPP can open Task Form in a lower pane.", proof);
        if (!app.ActiveProject.Saved)
            Check(app.FileSave(), "The unbound MPP was saved with the split before initial journal admission.", proof);
        try
        {
            Call(service, "Open");
            throw new InvalidOperationException("The journal admitted an MPP with a pre-existing lower pane.");
        }
        catch (Exception error) when (error.GetBaseException().Message.Contains(AdmissionReason))
        {
            Check(Screen(app.ActiveWindow.BottomPane) == MSP.PjViewScreen.pjTaskForm &&
                !File.Exists(linked + ".dinext.lock"),
                "Journal admission rejected the existing split before locking the MPP and preserved the layout.", proof);
        }

        ApplySinglePane(app, MSP.PjViewType.pjViewGantt, MSP.PjViewScreen.pjGantt);
        if (!app.ActiveProject.Saved)
            Check(app.FileSave(), "The unbound MPP was saved with one pane before linking.", proof);
        Check((string)Call(service, "Open") == "Unchanged", "The working journal opened in a single Gantt pane.", proof);

        var commandBars = (Office.CommandBars)app.CommandBars;
        app.StatusBar = false;
        commandBars.ExecuteMso("LevelNow");
        Check(Ready(() => app.StatusBar) is string status && status.Contains("Dinext"),
            "The LevelNow Ribbon control displayed the Dinext restriction.", proof);
        foreach (var (view, _) in RestrictedViews)
            CheckDirectViewDenied(app, view, MSP.PjViewScreen.pjGantt, proof);

        AttemptView(() => app.ViewApplyEx(Toggle: true, BuiltInView: MSP.PjViewType.pjViewTaskForm));
        Check(IsSinglePane(app, MSP.PjViewScreen.pjGantt), "The linked MPP did not create a Task Form lower pane.", proof);
        CheckDirectViewDenied(app, MSP.PjViewType.pjViewTaskSheet, MSP.PjViewScreen.pjGantt, proof);
        Call(service, "ShowTaskSheet");
        Check(IsSinglePane(app, MSP.PjViewScreen.pjTaskSheet), "Dinext opened Task Sheet as a single pane.", proof);
        CheckDirectViewDenied(app, MSP.PjViewType.pjViewGantt, MSP.PjViewScreen.pjTaskSheet, proof);
        Call(service, "ShowGantt");
        Check(IsSinglePane(app, MSP.PjViewScreen.pjGantt), "Dinext opened Gantt as a single pane.", proof);
        CheckDirectViewDenied(app, MSP.PjViewType.pjViewTaskSheet, MSP.PjViewScreen.pjGantt, proof);

        var linkedWindow = app.ActiveWindow;
        var uid = app.ActiveProject.Tasks[1].UniqueID;
        Check(app.FileOpenEx(Name: unbound, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            IsPath(app.ActiveProject, unbound) && app.ActiveProject.Tasks[1].UniqueID == uid,
            "The unbound control with the same task UID opened beside the linked MPP.", proof);
        foreach (var (view, screen) in RestrictedViews)
        {
            ApplySinglePane(app, view, screen);
            proof.Add($"{view} opened as the unbound control's primary view.");
            ApplySinglePane(app, MSP.PjViewType.pjViewGantt, MSP.PjViewScreen.pjGantt);
            Check(app.ViewApplyEx(Toggle: true, BuiltInView: view) &&
                Screen(app.ActiveWindow.BottomPane) == screen,
                $"{view} opened as the unbound control's lower pane.", proof);
        }
        ApplySinglePane(app, MSP.PjViewType.pjViewGantt, MSP.PjViewScreen.pjGantt);
        Check(app.ViewApplyEx(Toggle: true, BuiltInView: MSP.PjViewType.pjViewTaskSheet) &&
            Ready(() => Screen(app.ActiveWindow.BottomPane)) == MSP.PjViewScreen.pjTaskSheet,
            "Task Sheet opened as the unbound control's lower pane.", proof);
        linkedWindow.Activate();
        Check(IsPath(app.ActiveProject, linked) && IsSinglePane(app, MSP.PjViewScreen.pjGantt),
            "Switching back activated the linked file with its own view.", proof);
        Check(app.FileCloseEx(Save: Discard) && IsPath(app.ActiveProject, unbound),
            "The linked file closed and returned to the unbound control.", proof);
        Check(app.FileCloseEx(Save: Discard), "The unbound control closed.", proof);
    }

    private static void CheckDirectViewDenied(MSP.Application app, MSP.PjViewType view,
        MSP.PjViewScreen retained, List<string> proof)
    {
        AttemptView(() => app.ViewApplyEx(Toggle: true, BuiltInView: view));
        Check(IsSinglePane(app, retained), $"Direct request for a {view} lower pane preserved the single {retained} pane.", proof);
        AttemptView(() => app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: view));
        Check(IsSinglePane(app, retained), $"Direct request for {view} as the primary view preserved the single {retained} pane.", proof);
    }

    private static void ApplySinglePane(MSP.Application app, MSP.PjViewType view, MSP.PjViewScreen screen)
    {
        app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: view);
        if (!IsSinglePane(app, screen))
            throw new InvalidOperationException($"The expected single pane {view} did not open.");
    }

    private static void AttemptView(Func<bool> command)
    {
        try { command(); }
        catch (COMException error) when (error.HResult == ProjectCommandCanceled ||
            error.HResult == unchecked((int)0x800A03EC)) { }
    }

    private static bool IsSinglePane(MSP.Application app, MSP.PjViewScreen screen) => Ready(() =>
        app.ActiveWindow.BottomPane == null && Screen(app.ActiveWindow.TopPane) == screen);

    private static MSP.PjViewScreen? Screen(MSP.Pane pane) => pane?.View()?.Screen;

    private static T Ready<T>(Func<T> command)
    {
        var timeout = Stopwatch.StartNew();
        for (;;)
        {
            try { return command(); }
            catch (COMException error) when (timeout.Elapsed < TimeSpan.FromSeconds(3) &&
                (error.HResult == unchecked((int)0x80010001) || error.HResult == unchecked((int)0x8001010A)))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static bool IsPath(MSP.Project project, string path) =>
        string.Equals(project?.FullName, path, StringComparison.OrdinalIgnoreCase);

    private static object Call(object service, string method) =>
        service.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, service, new object[0]);

    private static void Check(bool condition, string description, List<string> proof)
    {
        if (!condition)
            throw new InvalidOperationException(description);
        proof.Add(description);
    }

    private static bool OwnsProject(int pid)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var ids = Process.GetProcessesByName("WINPROJ").Where(p => p.SessionId == session).Select(p => p.Id).ToArray();
        return session != 0 && Environment.UserInteractive && ids.Length == 1 && ids[0] == pid;
    }

    private static MSP.Application GetProject(int pid, string linked)
    {
        var timeout = Stopwatch.StartNew();
        while (OwnsProject(pid) && timeout.Elapsed < TimeSpan.FromSeconds(20))
        {
            MSP.Application app = null;
            var ready = false;
            try
            {
                app = (MSP.Application)Marshal.GetActiveObject("MSProject.Application");
                ready = app.Projects.Count == 1 && IsPath(app.ActiveProject, linked);
                if (ready)
                    return app;
            }
            catch (COMException error) when (error.HResult == unchecked((int)0x800401E3) ||
                error.HResult == unchecked((int)0x80010001) || error.HResult == unchecked((int)0x8001010A)) { }
            finally
            {
                if (!ready && app != null)
                    Marshal.FinalReleaseComObject(app);
            }
            Thread.Sleep(200);
        }
        throw new InvalidOperationException("The isolated Project instance did not open the synthetic MPP.");
    }
}
