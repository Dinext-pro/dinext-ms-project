using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using Dinext.Project.AddIn;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class InteropTraceSmoke
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        if (arguments.Length >= 3 && arguments[0] == "--vsto")
            return TestLoadedAddIn(Path.GetFullPath(arguments[1]), Path.GetFullPath(arguments[2]),
                arguments.Contains("--without-resources"), arguments.Contains("--verify-resource-name"));
        if (arguments.Length != 2)
        {
            Console.Error.WriteLine("Usage: InteropTraceSmoke <synthetic-source.mpp> <new-output-folder>");
            return 2;
        }

        var session = Process.GetCurrentProcess().SessionId;
        if (session == 0 || !Environment.UserInteractive || Process.GetProcessesByName("WINPROJ")
            .Any(project => project.SessionId == session))
        {
            Console.Error.WriteLine("Use an interactive Windows session with Microsoft Project closed.");
            return 2;
        }
        var output = Path.GetFullPath(arguments[1]);
        if (Directory.Exists(output))
            throw new IOException("Use a new output folder.");
        Directory.CreateDirectory(output);

        var copy = Path.Combine(output, "trace-fixture.mpp");
        File.Copy(arguments[0], copy);
        var trace = Path.Combine(output, "trace.jsonl");
        var app = new MSP.Application();
        try
        {
            app.Visible = true;
            Test(app, copy, trace);
            Console.WriteLine("The blocked name was rejected and the allowed name was applied.");
            return 0;
        }
        finally
        {
            try
            {
                WhenProjectReady(() =>
                {
                    app.Quit(MSP.PjSaveType.pjDoNotSave);
                    return true;
                });
            }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static int TestLoadedAddIn(string copy, string trace, bool withoutResources, bool verifyResourceName)
    {
        const string forbidden = "DINEXT E0 blocked title";
        const string allowed = "DINEXT E0 allowed title";
        var app = WhenProjectReady(() => (MSP.Application)Marshal.GetActiveObject("MSProject.Application"));
        MSP.Project plan = null;
        try
        {
            plan = WhenProjectReady(() =>
            {
                var active = app.ActiveProject;
                if (active == null || !string.Equals(active.FullName, copy, StringComparison.OrdinalIgnoreCase))
                    throw new COMException("Waiting for the synthetic plan.", unchecked((int)0x800401E3));
                return active;
            });
            if (!TraceEntries(trace).Any(entry => entry.Contains("\"Action\":\"AddIn.Startup\"")))
                throw new InvalidOperationException("The managed add-in did not emit its startup trace.");

            AssertTitleCancellation(plan.Tasks[1], trace, forbidden, allowed);

            plan.Tasks.Add("DINEXT E0 synthetic parent");
            var child = plan.Tasks.Add("DINEXT E0 synthetic child");
            int before = child.OutlineLevel;
            if (!app.SelectRow(child.ID, false))
                throw new InvalidOperationException("Unable to select the synthetic child task.");
            var entriesBefore = TraceEntries(trace).Length;
            if (!app.OutlineIndent(1))
                throw new InvalidOperationException("Project rejected the outline command.");
            int after = WhenProjectReady(() => (int)child.OutlineLevel);
            var outlineEvents = TraceEntries(trace).Skip(entriesBefore).ToArray();
            if (withoutResources)
            {
                foreach (var resource in plan.Resources.Cast<MSP.Resource>().Where(row => row != null).ToArray())
                    resource.Delete();
            }
            var resourceCount = plan.Resources.Cast<MSP.Resource>().Count(row => row != null);
            if (withoutResources && resourceCount != 0)
                throw new InvalidOperationException("The test plan still has project resources.");
            if (verifyResourceName)
            {
                const string allowedResource = "DINEXT E0 allowed resource name";
                var resource = plan.Resources[1];
                resource.Name = allowedResource;
                if (resource.Name != allowedResource)
                    throw new InvalidOperationException("The allowed resource name did not reach the plan.");
            }
            var previousBaseline = WhenProjectReady(() => BaselineValues(plan));
            var beforeBaseline = TraceEntries(trace).Length;
            bool baselineReturnedSuccess;
            string baselineError = null;
            try { baselineReturnedSuccess = WhenProjectReady(() => app.BaselineSave(All: true, SetDefaults: false)); }
            catch (COMException error)
            {
                baselineReturnedSuccess = false;
                baselineError = $"0x{error.HResult:X8}";
            }
            var baselineChanged = previousBaseline != WhenProjectReady(() => BaselineValues(plan));
            var baselineEvents = TraceEntries(trace).Skip(beforeBaseline).ToArray();
            var baselineCanceled = baselineEvents.Any(entry => entry.Contains("\"CancelAfter\":true"));
            var report = new
            {
                AddInStartup = true,
                BlockedTitleCanceled = true,
                AllowedTitleApplied = true,
                OutlineUniqueId = child.UniqueID,
                OutlineLevelBefore = before,
                OutlineLevelAfter = after,
                OutlineEvents = outlineEvents.Length,
                OutlineEventCanceled = outlineEvents.Any(entry => entry.Contains("\"CancelAfter\":true")),
                ResourceCount = resourceCount,
                AllowedResourceNameApplied = verifyResourceName ? true : (bool?)null,
                BaselineReturnedSuccess = baselineReturnedSuccess,
                BaselineError = baselineError,
                BaselineChanged = baselineChanged,
                BaselineEvents = baselineEvents.Length,
                BaselineEventCanceled = baselineCanceled,
                BaselineTaskEvents = baselineEvents.Count(entry => entry.Contains("\"Action\":\"Task.")),
                StrictInputPassed = baselineChanged ? false : (bool?)null,
            };
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(trace), "result.json"),
                new JavaScriptSerializer().Serialize(report));
            Console.WriteLine("Outline level {0} -> {1}; baseline changed: {2}; baseline canceled: {3}.",
                before, after, baselineChanged, baselineCanceled);
            return 0;
        }
        finally
        {
            try
            {
                if (plan != null && app.Projects.Count == 1)
                    WhenProjectReady(() => { app.Quit(MSP.PjSaveType.pjDoNotSave); return true; });
            }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static string[] TraceEntries(string trace) => File.Exists(trace) ? File.ReadAllLines(trace) : Array.Empty<string>();

    private static string BaselineValues(MSP.Project plan) =>
        new JavaScriptSerializer().Serialize(plan.Tasks.Cast<MSP.Task>().Where(task => task != null).Select(task => new
        {
            task.UniqueID,
            task.BaselineStart,
            task.BaselineFinish,
            task.BaselineDuration,
            task.BaselineWork,
            task.BaselineCost,
        }));

    private static void Test(MSP.Application app, string copy, string trace)
    {
        const string forbidden = "DINEXT-E0 blocked title";
        const string allowed = "DINEXT-E0 allowed title";
        var scenario = new TraceScenario(copy, trace, "E0-Interop", forbidden, new[] { "Task.Name" });
        if (!app.FileOpenEx(Name: copy, NoAuto: true, DoNotLoadFromEnterprise: true))
            throw new IOException("The source fixture could not be opened.");
        var task = WhenProjectReady(() => app.ActiveProject.Tasks[1]);
        using (new ProjectEventTrace(app, scenario))
        {
            AssertTitleCancellation(task, trace, forbidden, allowed);
            app.CalculateProject();
            if (!WhenProjectReady(() => app.FileCloseEx(Save: MSP.PjSaveType.pjDoNotSave)))
                throw new IOException("The test plan could not be closed.");
        }
    }

    private static void AssertTitleCancellation(MSP.Task task, string trace, string forbidden, string allowed)
    {
        var previous = task.Name;
        try { task.Name = forbidden; }
        catch (COMException error) { Console.WriteLine("Native response to blocked title 0x{0:X8}.", error.HResult); }
        if (task.Name != previous)
            throw new InvalidOperationException("The blocked title reached the plan.");
        task.Name = allowed;
        if (task.Name != allowed)
            throw new InvalidOperationException("The allowed title did not reach the plan.");
        if (!TraceEntries(trace).Any(line => line.Contains("\"Action\":\"Task.Name\"") &&
                line.Contains("\"CancelBefore\":false") && line.Contains("\"CancelAfter\":true")))
            throw new InvalidOperationException("The cancellation event was absent from the trace.");
    }

    private static T WhenProjectReady<T>(Func<T> command)
    {
        const int callRejected = unchecked((int)0x80010001);
        const int pending = unchecked((int)0x800401E3);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return command(); }
            catch (COMException error) when ((error.HResult == callRejected || error.HResult == pending) &&
                elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                Thread.Sleep(100);
            }
        }
    }
}
