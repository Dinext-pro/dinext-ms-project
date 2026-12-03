using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class ProjectInputRoutes
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--prepare-leveling")
        {
            PrepareLevelingFixture(args[1], args[2]);
            return 0;
        }
        if (args.Length < 5 || !int.TryParse(args[1], out var processId) || !MatchesProcess(processId))
            throw new ArgumentException("Use Run-VstoTrace.ps1 -InputRoute with a synthetic MPP.");
        var (caseId, copy, trace, forbidden) = (args[0], args[2], args[3], args[4]);
        var second = args.ElementAtOrDefault(5);
        var app = Ready(() => (MSP.Application)Marshal.GetActiveObject("MSProject.Application"));
        bool attached = false;
        bool displayAlerts = true;
        try
        {
            var plan = Ready(() =>
            {
                var active = app.ActiveProject;
                if (!MatchesProcess(processId) || active == null || !SamePath(active.FullName, copy) ||
                    !Entries(trace).Any(entry => (string)entry["Action"] == "AddIn.Startup"))
                {
                    throw new COMException("Waiting for the isolated plan and VSTO trace.", unchecked((int)0x800401E3));
                }
                return active;
            });
            attached = true;
            displayAlerts = app.DisplayAlerts;
            app.DisplayAlerts = false;
            var observations = Run(caseId, app, plan, trace, forbidden, second);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(trace), "input-route.json"), Json.Serialize(new
            {
                SchemaVersion = 1,
                CaseId = caseId,
                ProjectVersion = app.Version,
                AddInLoaded = true,
                Observations = observations,
            }));
            return 0;
        }
        finally
        {
            try
            {
                if (attached && MatchesProcess(processId))
                {
                    Ready(() =>
                    {
                        app.DisplayAlerts = displayAlerts;
                        if (app.Projects.Cast<MSP.Project>().All(project => SamePath(project.FullName, copy) ||
                            SamePath(project.FullName, second)))
                            app.Quit(MSP.PjSaveType.pjDoNotSave);
                        return true;
                    });
                }
            }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static bool MatchesProcess(int expectedId)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var ids = Process.GetProcessesByName("WINPROJ")
            .Where(project => project.SessionId == session).Select(project => project.Id).ToArray();
        return ids.Length == 1 && ids[0] == expectedId;
    }

    private static bool SamePath(string left, string right) =>
        !string.IsNullOrWhiteSpace(right) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static void PrepareLevelingFixture(string source, string output)
    {
        var session = Process.GetCurrentProcess().SessionId;
        if (session == 0 || !Environment.UserInteractive || File.Exists(output) ||
            Process.GetProcessesByName("WINPROJ").Any(project => project.SessionId == session))
            throw new InvalidOperationException("Use a fresh output path in an interactive session with Project closed.");
        var app = new MSP.Application();
        try
        {
            app.DisplayAlerts = false;
            if (!app.FileOpenEx(Name: source, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true))
                throw new IOException("The synthetic F14 source could not be opened.");
            var plan = app.ActiveProject;
            var resource = plan.Resources[1];
            var existing = resource.Assignments[1];
            var overlap = Tasks(plan).First(task => !(bool)task.Summary && !(bool)task.Manual &&
                task.UniqueID != existing.Task.UniqueID && Convert.ToDateTime(task.Start) < Convert.ToDateTime(existing.Finish) &&
                Convert.ToDateTime(task.Finish) > Convert.ToDateTime(existing.Start));
            overlap.Assignments.Add(overlap.ID, resource.ID, 1d);
            app.CalculateProject();
            if (resource.Assignments.Count != 2 || !(bool)resource.Overallocated)
                throw new InvalidDataException("Leveling requires two competing assignments on the same resource.");
            if (!app.FileSaveAs(Name: output, Format: MSP.PjFileFormat.pjMPP))
                throw new IOException("Project did not save the leveling fixture.");
        }
        finally
        {
            try { Ready(() => { app.Quit(MSP.PjSaveType.pjDoNotSave); return true; }); }
            finally { Marshal.FinalReleaseComObject(app); }
        }
    }

    private static List<object> Run(string caseId, MSP.Application app, MSP.Project plan, string trace,
        string forbidden, string secondSource)
    {
        var observations = new List<object>();
        var tasks = Tasks(plan);
        var leaf = tasks.First(task => !(bool)task.Summary && !(bool)task.Milestone && !(bool)task.Manual);
        string titleColumn = app.FieldConstantToFieldName(MSP.PjField.pjTaskName);

        void Observe(string entryPoint, Func<object> state, Func<bool> attempt)
        {
            if (!Ready(() => SamePath(app.ActiveProject?.FullName, plan.FullName)))
                throw new InvalidOperationException("The test plan must remain the active document.");
            var before = Json.Serialize(Ready(state));
            var offset = Entries(trace).Length;
            bool? commandAccepted = null;
            string hResult = null;
            try { commandAccepted = Ready(attempt); }
            catch (COMException error) { hResult = $"0x{error.HResult:X8}"; }
            var after = Json.Serialize(Ready(state));
            var events = Entries(trace).Skip(offset).ToArray();
            var changeEvents = events.Where(entry => entry["CancelAfter"] != null).ToArray();
            observations.Add(new
            {
                EntryPoint = entryPoint,
                CommandAccepted = commandAccepted,
                HResult = hResult,
                StateChanged = before != after,
                CancelableEvents = changeEvents.GroupBy(entry => (string)entry["Action"])
                    .ToDictionary(group => group.Key, group => group.Count()),
                Canceled = changeEvents.Any(entry => (bool)entry["CancelAfter"]),
                Before = Json.DeserializeObject(before),
                After = Json.DeserializeObject(after),
            });
        }

        switch (caseId)
        {
            case "U01":
                Observe("Text8 allowed value", () => leaf.Text8, () => { leaf.Text8 = "DINEXT allowed role"; return true; });
                Observe("Text8 forbidden value", () => leaf.Text8, () => { leaf.Text8 = forbidden; return true; });
                const string roles = "DINEXT synthetic roles";
                var roleField = app.FieldConstantToFieldName(MSP.PjField.pjTaskText8);
                Observe("Text8 single-cell paste", () => leaf.Text8, () =>
                    app.TableEditEx(roles, true, Create: true, FieldName: roleField, ColumnPosition: 0) &&
                    app.TableApply(roles) && app.SelectTaskField(leaf.ID, roleField, false) && Paste(app, forbidden));
                break;
            case "U02":
                if (leaf.Name != forbidden)
                    throw new InvalidDataException("Use the first automatic leaf's stored title as the blocked value.");
                Observe("FillDown from retired value", () => Titles(plan), () =>
                    app.SelectTaskField(leaf.ID, titleColumn, false, Height: 2) && app.FillDown(true));
                var mixedRange = "DINEXT allowed A\r\n" + forbidden + "\r\nDINEXT allowed C";
                Observe("EditPaste mixed column", () => Titles(plan), () =>
                    app.SelectTaskField(leaf.ID, titleColumn, false) && Paste(app, mixedRange));
                Observe("EditPaste mixed rows with row selection", () => Titles(plan), () =>
                    app.SelectRow(leaf.ID, false, 2) && Paste(app, mixedRange));
                break;
            case "U03":
                var last = tasks.Last();
                Observe("OutlineIndent", () => Outline(plan), () =>
                    app.SelectRow(last.ID, false) && app.OutlineIndent(1));
                Observe("OutlineOutdent", () => Outline(plan), () =>
                    app.SelectRow(leaf.ID, false) && app.OutlineOutdent(1));
                break;
            case "U04":
                leaf.Duration = Convert.ToInt32(leaf.Duration) + 60;
                Observe("BaselineSave all", () => Baselines(plan), () => app.BaselineSave(All: true, SetDefaults: false));
                Observe("BaselineClear all", () => Baselines(plan), () => app.BaselineClear(All: true, From: 0));
                Observe("BaselineSave selected", () => Baselines(plan), () =>
                    app.SelectRow(leaf.ID, false) && app.BaselineSave(All: false, SetDefaults: false));
                Observe("BaselineClear selected", () => Baselines(plan), () =>
                    app.SelectRow(leaf.ID, false) && app.BaselineClear(All: false, From: 0));
                break;
            case "U05":
                Observe("Task ConstraintType property", () => Constraint(leaf), () =>
                {
                    leaf.ConstraintType = MSP.PjConstraint.pjMSO;
                    return true;
                });
                Observe("Task ConstraintDate property", () => Constraint(leaf), () =>
                {
                    leaf.ConstraintDate = Convert.ToDateTime(leaf.Start).AddDays(4);
                    return true;
                });
                break;
            case "U06":
                var assignment = tasks.SelectMany(task => task.Assignments.Cast<MSP.Assignment>())
                    .First(value => value != null);
                var firstDay = Convert.ToDateTime(assignment.Start).Date;
                MSP.TimeScaleValue Cell(MSP.PjAssignmentTimescaledData type) =>
                    assignment.TimeScaleData(firstDay, firstDay.AddDays(1), type, MSP.PjTimescaleUnit.pjTimescaleDays)[1];
                foreach (var (type, minutes) in new[] { (MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledActualWork, 90),
                    (MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledWork, 60) })
                {
                    Observe(type.ToString(), () => new { assignment.Work, assignment.ActualWork, Cell = Cell(type).Value },
                        () => { Cell(type).Value = minutes; return true; });
                }
                break;
            case "U07":
                var start = Convert.ToDateTime(leaf.Start);
                Observe("Task.Split", () => new { leaf.SplitParts.Count, leaf.Start, leaf.Finish },
                    () => { leaf.Split(start.AddHours(1), start.AddHours(2)); return true; });
                break;
            case "U08":
                if (secondSource == null)
                    throw new ArgumentException("U08 requires -SecondSource pointing to another synthetic MPP.");
                Observe("Task.Subproject", () => new { plan.Subprojects.Count, Tasks = Titles(plan) },
                    () => { leaf.Subproject = secondSource; return true; });
                break;
            case "U09":
                if (leaf.Name != forbidden)
                    throw new InvalidDataException("Use the first automatic leaf's stored title as the blocked value.");
                Observe("Set allowed title", () => leaf.Name, () =>
                    app.SelectTaskField(leaf.ID, titleColumn, false) && app.SetField(titleColumn, "DINEXT new title"));
                Observe("EditUndo", () => leaf.Name, () => app.EditUndo());
                Observe("EditRedo", () => leaf.Name, () => app.EditRedo());
                break;
            case "U10":
                var destination = Path.Combine(Path.GetDirectoryName(trace), "external-copy.mpp");
                leaf.Name = forbidden;
                Observe("FileSave", () => new { plan.Saved, LastWrite = File.GetLastWriteTimeUtc(plan.FullName) },
                    () => app.FileSave());
                Observe("FileSaveAs", () => new { plan.FullName, Exists = File.Exists(destination) },
                    () => app.FileSaveAs(Name: destination, Format: MSP.PjFileFormat.pjMPP));
                Observe("FileCloseEx", () => app.Projects.Count,
                    () => app.FileCloseEx(Save: MSP.PjSaveType.pjDoNotSave));
                break;
            case "U11":
                Observe("COM Task.Name", () => leaf.Name, () => { leaf.Name = forbidden; return true; });
                Observe("COM Task.Type", () => leaf.Type, () => { leaf.Type = MSP.PjTaskFixedType.pjFixedDuration; return true; });
                break;
            case "U12":
                Observe("EditDelete selected rows", () => Titles(plan), () =>
                    app.SelectRow(leaf.ID, false, 1) && app.EditDelete());
                Observe("Tasks.Add", () => Titles(plan), () => { plan.Tasks.Add("DINEXT synthetic test task"); return true; });
                break;
            case "U13":
                Observe("Calendar.Exceptions.Add", () => plan.Calendar.Exceptions.Count, () =>
                {
                    var date = Convert.ToDateTime(leaf.Start).Date;
                    plan.Calendar.Exceptions.Add(MSP.PjExceptionType.pjDaily, Start: date, Finish: date,
                        Name: "DINEXT unauthorized calendar exception");
                    return true;
                });
                Observe("Resource.Name", () => plan.Resources[1].Name, () =>
                {
                    plan.Resources[1].Name = "DINEXT unauthorized resource";
                    return true;
                });
                Observe("CustomFieldValueListAdd", () => FirstLookupValue(app), () =>
                    app.CustomFieldValueListAdd(MSP.PjCustomField.pjCustomTaskText8, forbidden, Index: 1));
                break;
            case "U14":
                var resource = plan.Resources[1];
                if (resource.Assignments.Count != 2 || !(bool)resource.Overallocated)
                    throw new InvalidDataException("Use the synthetic --prepare-leveling fixture for U14.");
                object ScheduledWork() => new { resource.Overallocated, Assignments = resource.Assignments.Count, Dates = Dates(plan) };
                Observe("LevelNow on a competing resource", ScheduledWork, () => app.LevelNow(All: true));
                Observe("CalculateProject", ScheduledWork, () => app.CalculateProject());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caseId));
        }
        return observations;
    }

    private static T Ready<T>(Func<T> action)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return action(); }
            catch (COMException error) when ((error.HResult == unchecked((int)0x80010001) ||
                error.HResult == unchecked((int)0x800401E3)) && elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static bool Paste(MSP.Application app, string text)
    {
        var previous = Clipboard.GetDataObject();
        Clipboard.SetText(text);
        try { return app.EditPaste(); }
        finally
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() == text)
            {
                if (previous == null)
                    Clipboard.Clear();
                else
                    Clipboard.SetDataObject(previous, true);
            }
        }
    }

    private static MSP.Task[] Tasks(MSP.Project plan) => plan.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
    private static object Titles(MSP.Project plan) => Tasks(plan).Select(task => new { task.UniqueID, task.Name }).ToArray();
    private static object Outline(MSP.Project plan) => Tasks(plan).Select(task => new { task.UniqueID, task.OutlineLevel }).ToArray();
    private static object Baselines(MSP.Project plan)
    {
        var tasks = Tasks(plan);
        return new
        {
            Tasks = tasks.Select(task => new { task.UniqueID, task.BaselineStart, task.BaselineFinish, task.BaselineWork }).ToArray(),
            Resources = plan.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                .Select(resource => new { resource.UniqueID, resource.BaselineWork, resource.BaselineCost }).ToArray(),
            Assignments = tasks.SelectMany(task => task.Assignments.Cast<MSP.Assignment>()).Where(assignment => assignment != null)
                .Select(assignment => new { assignment.UniqueID, assignment.BaselineWork, assignment.BaselineCost }).ToArray(),
        };
    }
    private static object Dates(MSP.Project plan) => Tasks(plan)
        .Select(task => new { task.UniqueID, task.Start, task.Finish, task.LevelingDelay }).ToArray();
    private static object Constraint(MSP.Task task) => new { task.ConstraintType, task.ConstraintDate };

    private static object FirstLookupValue(MSP.Application app)
    {
        try
        {
            return app.CustomFieldValueListGetItem(MSP.PjCustomField.pjCustomTaskText8,
                MSP.PjValueListItem.pjValueListValue, 1);
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static Dictionary<string, object>[] Entries(string trace) => File.Exists(trace)
        ? File.ReadAllLines(trace).Select(Json.Deserialize<Dictionary<string, object>>).ToArray()
        : Array.Empty<Dictionary<string, object>>();
}
