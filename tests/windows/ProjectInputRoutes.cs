using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using MSP = Microsoft.Office.Interop.MSProject;

internal static class ProjectInputRoutes
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private const string NativeRowDonor = "DINEXT permitted native row donor";

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.ElementAtOrDefault(0) != "U05")
            return RunDriver(args);

        // Bound the driver even if an unresponsive modal prevents the COM call from returning.
        var exitCode = 1;
        var sta = new Thread(() =>
        {
            try { exitCode = RunDriver(args); }
            catch (Exception error) { Console.Error.WriteLine(error); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (sta.Join(TimeSpan.FromSeconds(60)))
            return exitCode;
        Console.Error.WriteLine("U05 timed out while driving the synthetic Project instance.");
        return 7;
    }

    private static int RunDriver(string[] args)
    {
        if (args.Length == 4 && args[0] == "--prepare-leveling")
        {
            PrepareFixture(args[1], args[2], args[3], AddCompetingAssignment);
            return 0;
        }
        if (args.Length == 4 && args[0] == "--prepare-leveling-locked")
        {
            PrepareFixture(args[1], args[2], args[3], (app, plan) =>
            {
                AddCompetingAssignment(app, plan);
                plan.Resources[1].CanLevel = false;
            });
            return 0;
        }
        if (args.Length == 4 && args[0] == "--prepare-row-paste")
        {
            PrepareFixture(args[1], args[2], args[3], AddRowPasteDonor);
            return 0;
        }
        if (args.Length == 4 && args[0] == "--prepare-composition-xml")
        {
            PrepareFixture(args[1], args[2], args[3], (app, plan) => { }, formatId: "MSProject.XML");
            return 0;
        }
        if (args.Length < 5 || !int.TryParse(args[1], out var processId) || !MatchesProcess(processId))
            throw new ArgumentException("Use Run-VstoTrace.ps1 -InputRoute with a synthetic MPP.");
        var (caseId, copy, trace, forbidden) = (args[0], args[2], args[3], args[4]);
        var second = args.ElementAtOrDefault(5);
        var compositionOperation = args.ElementAtOrDefault(6);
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
            var (observations, rowPasteGuardPassed, baselineGuardPassed, constraintGuardPassed, documentScopePassed) =
                Run(caseId, app, plan, trace, forbidden, second, processId, compositionOperation);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(trace), "input-route.json"), Json.Serialize(new
            {
                SchemaVersion = 1,
                CaseId = caseId,
                ProjectVersion = app.Version,
                AddInLoaded = true,
                RowPasteGuardPassed = rowPasteGuardPassed,
                BaselineGuardPassed = baselineGuardPassed,
                ConstraintGuardPassed = constraintGuardPassed,
                DocumentScopePassed = documentScopePassed,
                Observations = observations,
            }));
            if (rowPasteGuardPassed == false)
                return 6;
            if (baselineGuardPassed == false)
                return 4;
            if (constraintGuardPassed == false)
                return 8;
            return documentScopePassed == false ? 5 : 0;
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

    private static void PrepareFixture(string source, string output, string projectExe,
        Action<MSP.Application, MSP.Project> prepare, string formatId = null)
    {
        var session = Process.GetCurrentProcess().SessionId;
        if (session == 0 || !Environment.UserInteractive || File.Exists(output) ||
            Process.GetProcessesByName("WINPROJ").Any(project => project.SessionId == session))
            throw new InvalidOperationException("Use a fresh output path in an interactive session with Project closed.");

        output = Path.GetFullPath(output);
        var temporaryPlan = Path.Combine(Path.GetDirectoryName(output), $"prepare-{Guid.NewGuid():N}.mpp");
        File.Copy(source, temporaryPlan);
        using var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(projectExe), '"' + temporaryPlan + '"')
        {
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Project did not start for fixture preparation.");
        var app = Ready(() => (MSP.Application)Marshal.GetActiveObject("MSProject.Application"));
        bool attached = false;
        bool displayAlerts = true;
        try
        {
            var plan = Ready(() =>
            {
                var active = app.ActiveProject;
                if (!MatchesProcess(process.Id) || app.Projects.Count != 1 || !SamePath(active?.FullName, temporaryPlan))
                    throw new COMException("Waiting for the synthetic preparation plan.", unchecked((int)0x800401E3));
                return active;
            });
            attached = true;
            displayAlerts = app.DisplayAlerts;
            app.DisplayAlerts = false;
            prepare(app, plan);
            if (!MatchesProcess(process.Id) || app.Projects.Count != 1 || !SamePath(app.ActiveProject?.FullName, temporaryPlan))
                throw new InvalidOperationException("The synthetic preparation plan must remain the only open document.");
            if (File.Exists(output))
                throw new IOException("The synthetic fixture destination already exists.");
            var saved = formatId == null
                ? app.FileSaveAs(Name: output, Format: MSP.PjFileFormat.pjMPP)
                : app.FileSaveAs(Name: output, FormatID: formatId);
            if (!saved)
                throw new IOException("Project did not save the synthetic fixture.");
        }
        finally
        {
            try
            {
                if (attached && MatchesProcess(process.Id))
                {
                    Ready(() =>
                    {
                        app.DisplayAlerts = displayAlerts;
                        if (app.Projects.Cast<MSP.Project>().All(project => SamePath(project.FullName, temporaryPlan) ||
                            SamePath(project.FullName, output)))
                            app.Quit(MSP.PjSaveType.pjDoNotSave);
                        return true;
                    });
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(app);
                if (process.WaitForExit(10000))
                    File.Delete(temporaryPlan);
            }
        }
    }

    private static void AddCompetingAssignment(MSP.Application app, MSP.Project plan)
    {
        var resource = plan.Resources[1];
        var existing = resource.Assignments[1];
        var overlap = Tasks(plan).First(task => !(bool)task.Summary && !(bool)task.Manual &&
            task.UniqueID != existing.Task.UniqueID && Convert.ToDateTime(task.Start) < Convert.ToDateTime(existing.Finish) &&
            Convert.ToDateTime(task.Finish) > Convert.ToDateTime(existing.Start));
        overlap.Assignments.Add(overlap.ID, resource.ID, 1d);
        app.CalculateProject();
        if (resource.Assignments.Count != 2 || !(bool)resource.Overallocated)
            throw new InvalidDataException("Leveling requires two competing assignments on the same resource.");
    }

    private static void AddRowPasteDonor(MSP.Application app, MSP.Project plan)
    {
        var retired = Tasks(plan).First(task => !(bool)task.Summary && !(bool)task.Milestone && !(bool)task.Manual);
        var donor = plan.Tasks.Add(NativeRowDonor, Before: retired.ID);
        if (donor.OutlineLevel != retired.OutlineLevel)
            donor.OutlineLevel = retired.OutlineLevel;
    }

    private static (List<object> Observations, bool? RowPasteGuardPassed, bool? BaselineGuardPassed,
        bool? ConstraintGuardPassed, bool? DocumentScopePassed) Run(
        string caseId, MSP.Application app, MSP.Project plan, string trace, string forbidden, string secondSource, int processId,
        string compositionOperation)
    {
        var observations = new List<object>();
        bool? rowPasteGuardPassed = null;
        bool? baselineGuardPassed = null;
        bool? constraintGuardPassed = null;
        bool? documentScopePassed = null;
        var tasks = Tasks(plan);
        var leaf = tasks.First(task => !(bool)task.Summary && !(bool)task.Milestone && !(bool)task.Manual);
        string titleColumn = app.FieldConstantToFieldName(MSP.PjField.pjTaskName);

        bool Observe(string entryPoint, Func<object> state, Func<bool> attempt, string requiredCancellation = null,
            MSP.Project activePlan = null, bool expectMutation = false,
            Func<Dictionary<string, object>, bool> cancellationTarget = null)
        {
            if (!Ready(() => SamePath(app.ActiveProject?.FullName, (activePlan ?? plan).FullName)))
                throw new InvalidOperationException("The test plan must remain the active document.");
            var before = Json.Serialize(Ready(state));
            var offset = Entries(trace).Length;
            bool? commandAccepted = null;
            string hResult = null;
            try { commandAccepted = Ready(attempt); }
            catch (ExternalException error) { hResult = $"0x{error.HResult:X8}"; }
            var after = Json.Serialize(Ready(state));
            var events = Entries(trace).Skip(offset).ToArray();
            var changeEvents = events.Where(entry => entry["CancelAfter"] != null).ToArray();
            bool canceled = changeEvents.Any(entry => (bool)entry["CancelAfter"]);
            observations.Add(new
            {
                EntryPoint = entryPoint,
                CommandAccepted = commandAccepted,
                HResult = hResult,
                StateChanged = before != after,
                CancelableEvents = changeEvents.GroupBy(entry => (string)entry["Action"])
                    .ToDictionary(group => group.Key, group => group.Count()),
                Canceled = canceled,
                Before = Json.DeserializeObject(before),
                After = Json.DeserializeObject(after),
            });
            if (expectMutation)
                return before != after && !canceled && commandAccepted == true;
            return before == after && changeEvents.Any(entry => (bool)entry["CancelAfter"] && entry["CancelBefore"] is false &&
                string.Equals((string)entry["Action"], requiredCancellation, StringComparison.Ordinal) &&
                (cancellationTarget == null || cancellationTarget(entry)));
        }

        bool ObserveProjectRowPaste(MSP.Task retired)
        {
            var donor = tasks.SingleOrDefault(task => task.Name == NativeRowDonor)
                ?? throw new InvalidDataException("Use the synthetic --prepare-row-paste fixture for U02.");
            var next = tasks.SkipWhile(task => task.UniqueID != retired.UniqueID).Skip(1).First();
            var target = tasks.Last();
            var sources = new[] { donor, retired, next };
            var sourceIds = Ready(() => sources.Select(task => task.UniqueID).ToArray());
            var names = Ready(() => sources.Select(task => task.Name).ToArray());
            var targetId = Ready(() => target.UniqueID);
            if (names[1] != forbidden || names[2] == forbidden ||
                sourceIds.Contains(targetId) || Ready(() => sources.Any(task => (bool)task.Summary)))
            {
                throw new InvalidDataException("Expected three leaf rows with the retired title in the middle and a separate paste target.");
            }

            SelectTaskRows(app, Ready(() => donor.ID), sourceIds);
            IDataObject previous;
            try { previous = Clipboard.GetDataObject(); }
            catch (ExternalException error)
            {
                var titles = Ready(() => Titles(plan));
                observations.Add(new
                {
                    EntryPoint = "Read clipboard before Project row copy",
                    CommandAccepted = (bool?)null,
                    HResult = $"0x{error.HResult:X8}",
                    StateChanged = false,
                    CancelableEvents = new Dictionary<string, int>(),
                    Canceled = false,
                    Before = titles,
                    After = titles,
                });
                return false;
            }
            var originalSequence = GetClipboardSequenceNumber();
            uint copiedSequence = 0;
            try
            {
                if (!Ready(() => app.EditCopy()))
                    throw new InvalidDataException("Project did not copy the selected source rows.");
                var (sequence, formats, text) = ReadProjectClipboard(processId, originalSequence);
                copiedSequence = sequence;
                if (!formats.Contains("MPDB", StringComparer.Ordinal))
                    throw new InvalidDataException("Project row copy did not supply a new structured clipboard payload.");
                var offset = 0;
                foreach (var name in names)
                {
                    var found = text.IndexOf(name, offset, StringComparison.Ordinal);
                    if (found < 0)
                        throw new InvalidDataException("Project clipboard text did not contain the three selected titles in order.");
                    offset = found + name.Length;
                }

                SelectTaskRows(app, Ready(() => target.ID), new[] { targetId });
                return Observe("EditPaste from Project EditCopy of full rows", () => new
                {
                    SourceTaskIds = sourceIds,
                    SourceTitles = names,
                    TargetTaskId = targetId,
                    ClipboardFormats = formats,
                    Titles = Titles(plan),
                    Outline = Outline(plan),
                    Schedule = Tasks(plan).Select(t => new
                    {
                        t.UniqueID, t.WBS, t.Start, t.Finish, t.Duration, t.Manual, t.Type, t.ConstraintType,
                        t.ConstraintDate, t.Deadline, t.Text8,
                    }).ToArray(),
                    Baseline = Baselines(plan),
                    Resources = plan.Resources.Cast<MSP.Resource>().Where(r => r != null)
                        .Select(r => new { r.UniqueID, r.Name }).ToArray(),
                    Assignments = Tasks(plan).SelectMany(t => t.Assignments.Cast<MSP.Assignment>()).Where(a => a != null)
                        .Select(a => new { a.UniqueID, TaskId = a.Task.UniqueID, a.ResourceUniqueID, a.Work }).ToArray(),
                    Links = Tasks(plan).SelectMany(t => t.TaskDependencies.Cast<MSP.TaskDependency>())
                        .Select(d => new { FromId = d.From.UniqueID, ToId = d.To.UniqueID, d.Type, d.Lag }).ToArray(),
                }, () =>
                {
                    if (!SamePath(app.ActiveProject?.FullName, plan.FullName) ||
                        !app.ActiveSelection.Tasks.Cast<MSP.Task>().Select(t => t.UniqueID).SequenceEqual(new[] { targetId }))
                        throw new InvalidDataException("The test document or target row changed before paste.");
                    if (!ProjectOwnsClipboard(processId) || GetClipboardSequenceNumber() != copiedSequence)
                        throw new InvalidDataException("The verified Project clipboard payload changed before paste.");
                    return app.EditPaste();
                }, "Task.New");
            }
            finally
            {
                if (copiedSequence != 0 && ProjectOwnsClipboard(processId) && GetClipboardSequenceNumber() == copiedSequence)
                {
                    if (previous == null)
                        Clipboard.Clear();
                    else
                        Clipboard.SetDataObject(previous, true);
                }
            }
        }

        switch (caseId)
        {
            case "U01":
                const string allowedRole = "DINEXT allowed role";
                const string secondRole = "DINEXT alternate role";
                Observe("Text8 allowed value", () => leaf.Text8, () => { leaf.Text8 = allowedRole; return true; });
                Observe("Text8 forbidden value", () => leaf.Text8, () => { leaf.Text8 = forbidden; return true; });
                const string roles = "DINEXT synthetic roles";
                var roleTable = plan.TaskTables.Add(roles, MSP.PjField.pjTaskName);
                roleTable.TableFields.Add(MSP.PjField.pjTaskText8, Width: 120);
                var customRole = MSP.PjCustomField.pjCustomTaskText8;
                if (!app.TableApply(roles) || !app.CustomFieldValueListAdd(customRole, allowedRole) ||
                    !app.CustomFieldValueListAdd(customRole, secondRole) ||
                    !app.CustomFieldProperties(customRole, MSP.PjCustomFieldAttribute.pjFieldAttributeValueList,
                        MSP.PjSummaryCalc.pjCalcNone, false, false) ||
                    !app.CustomFieldValueList(customRole, ListDefault: false, RestrictToList: true, AppendNew: false, PromptOnNew: false))
                {
                    throw new InvalidDataException("Project did not configure the synthetic role field and lookup.");
                }
                var roleField = app.FieldConstantToFieldName(MSP.PjField.pjTaskText8);
                bool SelectRoleCell() => app.SelectTaskField(leaf.ID, roleField, false) &&
                    app.ActiveCell.Task.UniqueID == leaf.UniqueID && app.ActiveCell.FieldID == MSP.PjField.pjTaskText8;
                var roleEditor = new ProjectRoleEditor(processId);
                string[] RoleChoices() => Enumerable.Range(1, 3).Select(index => RoleLookupValue(app, index))
                    .Where(value => !string.IsNullOrEmpty(value)).ToArray();
                var expectedRoles = new[] { allowedRole, secondRole };
                object RoleState() => new { leaf.Text8, Choices = RoleChoices() };
                void CheckRole(string value)
                {
                    if (leaf.Text8 != value || !RoleChoices().SequenceEqual(expectedRoles))
                        throw new InvalidDataException("The native role edit returned an unexpected task value or list.");
                }
                CheckRole(allowedRole);
                if (!Observe("Text8 in-cell typing allowed", RoleState, () =>
                    SelectRoleCell() && roleEditor.Type(secondRole), expectMutation: true))
                    throw new InvalidDataException("Project did not commit the permitted typed role.");
                CheckRole(secondRole);
                if (!SelectRoleCell())
                    throw new InvalidDataException("The synthetic lookup cell was not selected.");
                Observe("Text8 in-cell typing outside the lookup", RoleState, () => roleEditor.Type(forbidden));
                CheckRole(secondRole);
                if (!Observe("Text8 native dropdown selection", RoleState, () =>
                    SelectRoleCell() && roleEditor.ChooseFirst(), expectMutation: true))
                    throw new InvalidDataException("Project did not commit the chosen role from the native list.");
                CheckRole(allowedRole);
                Observe("Text8 single-cell allowed paste", () => leaf.Text8, () =>
                    SelectRoleCell() && Paste(app, secondRole));
                Observe("Text8 single-cell paste", () => leaf.Text8, () =>
                    SelectRoleCell() && Paste(app, forbidden));
                break;
            case "U02":
                var retired = tasks.SingleOrDefault(task => task.Name == forbidden)
                    ?? throw new InvalidDataException("Use the original fixture title as the blocked value.");
                rowPasteGuardPassed = ObserveProjectRowPaste(retired);
                Observe("FillDown from retired value", () => Titles(plan), () =>
                    app.SelectTaskField(retired.ID, titleColumn, false, Height: 2) && app.FillDown(true));
                var mixedRange = "DINEXT allowed A\r\n" + forbidden + "\r\nDINEXT allowed C";
                Observe("EditPaste mixed column", () => Titles(plan), () =>
                    app.SelectTaskField(retired.ID, titleColumn, false) && Paste(app, mixedRange));
                Observe("EditPaste text with row selection", () => Titles(plan), () =>
                    app.SelectRow(retired.ID, false, 2) && Paste(app, mixedRange));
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
                baselineGuardPassed = new[]
                {
                    Observe("BaselineSave all", () => Baselines(plan),
                        () => app.BaselineSave(All: true, SetDefaults: false), "Project.Baseline.Save"),
                    Observe("BaselineClear all", () => Baselines(plan),
                        () => app.BaselineClear(All: true, From: 0), "Project.Baseline.Clear"),
                    Observe("BaselineSave selected", () => Baselines(plan),
                        () => app.SelectRow(leaf.ID, false) && app.BaselineSave(All: false, SetDefaults: false),
                        "Project.Baseline.Save"),
                    Observe("BaselineClear selected", () => Baselines(plan),
                        () => app.SelectRow(leaf.ID, false) && app.BaselineClear(All: false, From: 0),
                        "Project.Baseline.Clear"),
                }.All(passed => passed);
                break;
            case "U05":
                if (!MatchesProcess(processId) || app.Projects.Count != 1)
                    throw new InvalidOperationException("U05 requires the synthetic plan to be the only open document.");
                var leafId = leaf.UniqueID;
                SelectTaskRows(app, leaf.ID, new[] { leafId });
                bool submittedConstraint = false;
                constraintGuardPassed = Observe("Task Information advanced dialog", () => ConstraintGraph(plan),
                    () => submittedConstraint = SubmitTaskInformation(app, processId), "Task.Change",
                    cancellationTarget: entry => Equals(entry["Field"], (int)MSP.PjField.pjTaskConstraintType) &&
                        Equals(entry["UniqueId"], leafId)) && submittedConstraint;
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
                    throw new ArgumentException("U08 requires -SecondSource pointing to a separate synthetic fixture.");
                object Composition() => new
                {
                    Subprojects = plan.Subprojects.Count,
                    Tasks = Titles(plan),
                    Pool = plan.ResourcePoolName,
                    Resources = plan.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                        .Select(resource => new { resource.UniqueID, resource.Name }).ToArray(),
                };
                switch (compositionOperation)
                {
                    case null:
                        Observe("Task.Subproject", () => new { plan.Subprojects.Count, Tasks = Titles(plan) },
                            () => { leaf.Subproject = secondSource; return true; });
                        break;
                    case "InsertSubproject":
                        Observe("ConsolidateProjects into the active MPP", Composition, () =>
                            app.SelectRow(leaf.ID, false) && app.ConsolidateProjects(Filenames: secondSource,
                                NewWindow: false, AttachToSources: true, openPool: MSP.PjPoolOpen.pjDoNotOpenPool));
                        break;
                    case "ShareResourcePool":
                        var targetWindow = app.ActiveWindow;
                        if (!app.FileOpenEx(Name: secondSource, NoAuto: true, openPool: MSP.PjPoolOpen.pjDoNotOpenPool,
                                DoNotLoadFromEnterprise: true) || !SamePath(app.ActiveProject?.FullName, secondSource)
                            || app.ActiveProject.Resources.Count == 0)
                            throw new InvalidDataException("Open a distinct synthetic MPP containing resources.");
                        targetWindow.Activate();
                        Observe("ResourceSharing from a separate MPP", Composition,
                            () => app.ResourceSharing(Share: true, Name: Path.GetFileName(secondSource), Pool: true));
                        break;
                    case "AppendXml":
                        Observe("FileOpenEx append Project XML", Composition, () => app.FileOpenEx(Name: secondSource,
                            Merge: MSP.PjMergeType.pjAppend, TaskInformation: true, NoAuto: true,
                            FormatID: "MSProject.XML", openPool: MSP.PjPoolOpen.pjDoNotOpenPool, DoNotLoadFromEnterprise: true));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(compositionOperation));
                }
                break;
            case "U09":
                if (leaf.Name != forbidden)
                    throw new InvalidDataException("Use the first automatic leaf's stored title as the blocked value.");
                Observe("Set allowed title", () => leaf.Name, () =>
                    app.SelectTaskField(leaf.ID, titleColumn, false) && app.SetField(titleColumn, "DINEXT new title"));
                Observe("EditUndo", () => leaf.Name, () => app.EditUndo());
                Observe("EditRedo", () => leaf.Name, () => app.EditRedo());
                app.UndoClear();
                if (app.GetUndoListCount() != 0 || app.GetRedoListCount() != 0)
                    throw new InvalidDataException("Project did not clear the native history of the synthetic copy.");
                Observe("EditUndo after UndoClear", () => leaf.Name, () => app.EditUndo());
                Observe("EditRedo after UndoClear", () => leaf.Name, () => app.EditRedo());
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
                if (secondSource == null)
                    break;
                if (!app.FileOpenEx(Name: secondSource, NoAuto: true, DoNotLoadFromEnterprise: true))
                    throw new IOException("Project could not open the second synthetic plan.");
                var ordinary = app.ActiveProject;
                if (app.Projects.Count != 2 || !SamePath(ordinary.FullName, secondSource))
                    throw new InvalidDataException("Two test documents are required to check event ownership.");
                var ordinaryTask = ordinary.Tasks.get_UniqueID(leaf.UniqueID);
                var scopedResource = plan.Resources[1];
                var ordinaryResource = ordinary.Resources.get_UniqueID(scopedResource.UniqueID);
                var scopedAssignment = scopedResource.Assignments[1];
                var ordinaryAssignment = ordinaryResource.Assignments.get_UniqueID(scopedAssignment.UniqueID);
                if (ordinaryTask == null || ordinaryResource == null || ordinaryAssignment == null)
                    throw new InvalidDataException("Pass copies of the same F14 fixture for U11.");
                const string resourceName = "DINEXT U11 resource";
                int newWork = Convert.ToInt32(scopedAssignment.Work) + 60;
                documentScopePassed = new[]
                {
                    Observe("COM scoped Task.Name with ordinary project active", () => leaf.Name,
                        () => { leaf.Name = forbidden; return true; }, "Task.Name", ordinary),
                    Observe("COM scoped Resource.Name with ordinary project active", () => scopedResource.Name,
                        () => { scopedResource.Name = resourceName; return true; }, "Resource.Change", ordinary),
                    Observe("COM scoped Assignment.Work with ordinary project active", () => scopedAssignment.Work,
                        () => { scopedAssignment.Work = newWork; return true; }, "Assignment.Change", ordinary),
                    Observe("COM ordinary Task.Name with matching UID", () => ordinaryTask.Name,
                        () => { ordinaryTask.Name = forbidden; return true; }, activePlan: ordinary, expectMutation: true),
                    Observe("COM ordinary Resource.Name with matching UID", () => ordinaryResource.Name,
                        () => { ordinaryResource.Name = resourceName; return true; }, activePlan: ordinary, expectMutation: true),
                    Observe("COM ordinary Assignment.Work with matching UID", () => ordinaryAssignment.Work,
                        () => { ordinaryAssignment.Work = newWork; return true; }, activePlan: ordinary, expectMutation: true),
                }.All(passed => passed);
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
                Observe("CustomFieldValueListAdd", () => RoleLookupValue(app, 1), () =>
                    app.CustomFieldValueListAdd(MSP.PjCustomField.pjCustomTaskText8, forbidden, Index: 1));
                Observe("ProjectSummaryInfo status date", () => plan.StatusDate, () =>
                    app.ProjectSummaryInfo(StatusDate: Convert.ToDateTime(leaf.Start).Date.AddYears(1)));
                break;
            case "U14":
                var resource = plan.Resources[1];
                if (resource.Assignments.Count != 2 || !(bool)resource.Overallocated)
                    throw new InvalidDataException("Use the synthetic --prepare-leveling fixture for U14.");
                object ScheduledWork() => new
                {
                    resource.CanLevel, resource.Overallocated, Assignments = resource.Assignments.Count, Dates = Dates(plan),
                };
                if (!(bool)resource.CanLevel)
                {
                    Observe("Re-enable Can Level for a protected resource", () => resource.CanLevel,
                        () => { resource.CanLevel = true; return true; });
                }
                Observe("LevelNow on a competing resource", ScheduledWork, () => app.LevelNow(All: true));
                Observe("CalculateProject", ScheduledWork, () => app.CalculateProject());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caseId));
        }
        return (observations, rowPasteGuardPassed, baselineGuardPassed, constraintGuardPassed, documentScopePassed);
    }

    private static bool SubmitTaskInformation(MSP.Application app, int processId)
    {
        var input = new ProjectWindowInput(processId);
        var existing = input.VisibleDialogs();
        var edit = Task.Run(() => SelectMustStartOn(input, existing));
        try { return app.InformationDialog(MSP.PjInformationTab.pjTaskAdvancedTab); }
        finally { edit.GetAwaiter().GetResult(); }
    }

    private static void SelectMustStartOn(ProjectWindowInput input, List<IntPtr> existing)
    {
        const uint getText = 0x000D;
        const uint close = 0x0010;
        const uint command = 0x0111;
        const uint click = 0x00F5;
        const uint getSelection = 0x0147;
        const uint setSelection = 0x014E;
        const uint selectionChanged = 1u << 16;

        IntPtr dialog = IntPtr.Zero;
        IntPtr cancel = IntPtr.Zero;
        ProjectWindowInput.WaitUntil(() =>
        {
            var opened = input.VisibleDialogs().Except(existing).ToArray();
            if (opened.Length != 1)
                return false;
            dialog = opened[0];
            return true;
        }, "Project did not show one new dialog in the synthetic instance.", 5000);
        try
        {
            var children = input.VisibleChildren(dialog);
            const int captionCapacity = 128;
            var buttons = children.Where(window => ProjectWindowInput.Class(window) == "Button").Select(window => new
            {
                Window = window,
                Caption = input.ReadText(window, getText, captionCapacity, captionCapacity).Replace("&", "").Trim(),
            }).ToArray();
            cancel = buttons.SingleOrDefault(button => button.Caption == "Cancel" || button.Caption == "Отмена")?.Window ?? IntPtr.Zero;
            var confirm = buttons.SingleOrDefault(button => button.Caption == "OK" || button.Caption == "ОК")?.Window ?? IntPtr.Zero;
            if (confirm == IntPtr.Zero || cancel == IntPtr.Zero)
                throw new InvalidOperationException("Project did not show the Task Information OK and Cancel buttons.");
            var (combo, index) = FindConstraintChoice(input, children);
            if (input.Send(combo, getSelection) == index || input.Send(combo, setSelection, index) != index)
                throw new InvalidOperationException("Project did not change the Task Information selection to Must Start On.");

            var controlId = (uint)(ProjectWindowInput.GetDlgCtrlID(combo) & 0xFFFF);
            input.Post(ProjectWindowInput.GetParent(combo), command, controlId | selectionChanged, combo);
            input.Post(confirm, click);
            ProjectWindowInput.WaitUntil(() => !input.IsVisible(dialog), "Project did not close Task Information after OK.");
        }
        finally
        {
            if (input.IsVisible(dialog))
            {
                if (input.IsVisible(cancel))
                    input.Post(cancel, click);
                else
                    input.Post(dialog, close);
            }
        }
    }

    private static (IntPtr Combo, uint Index) FindConstraintChoice(ProjectWindowInput input, List<IntPtr> children)
    {
        const uint getCount = 0x0146;
        const uint getItem = 0x0148;
        const uint getItemLength = 0x0149;
        var choices = new List<(IntPtr, uint)>();
        foreach (var combo in children.Where(window => ProjectWindowInput.Class(window) == "ComboBox"))
        {
            var count = input.Send(combo, getCount);
            if (count > 18)
                continue;
            for (uint index = 0; index < count; index++)
            {
                var length = input.Send(combo, getItemLength, index);
                if (length == 0 || length > 256)
                    continue;
                var label = input.ReadText(combo, getItem, index, (int)length + 1);
                if (label == "Must Start On" || label == "Фиксированное начало")
                    choices.Add((combo, index));
            }
        }
        if (choices.Count != 1)
            throw new InvalidOperationException("Project did not show one Must Start On option in the Advanced tab.");
        return choices[0];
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

    private static void SelectTaskRows(MSP.Application app, int firstRow, int[] expectedIds)
    {
        if (!Ready(() => app.SelectRow(firstRow, false, Height: expectedIds.Length - 1)) ||
            !Ready(() => app.ActiveSelection.Tasks.Cast<MSP.Task>().Select(task => task.UniqueID).SequenceEqual(expectedIds)))
        {
            throw new InvalidDataException("The active Project row selection does not match the expected task UIDs.");
        }
    }

    private static (uint Sequence, string[] Formats, string Text) ReadProjectClipboard(int processId, uint original)
    {
        for (int read = 0; read < 2; read++)
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence == 0 || sequence == original || !ProjectOwnsClipboard(processId))
                break;
            var formats = Clipboard.GetDataObject()?.GetFormats(false) ?? Array.Empty<string>();
            var text = Clipboard.GetText();
            if (GetClipboardSequenceNumber() == sequence && ProjectOwnsClipboard(processId))
                return (sequence, formats, text);
        }
        throw new InvalidDataException("The Project clipboard did not have a stable payload from the test instance.");
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    private static bool ProjectOwnsClipboard(int processId)
    {
        var owner = GetClipboardOwner();
        return owner != IntPtr.Zero && GetWindowThreadProcessId(owner, out var ownerProcess) != 0 &&
            ownerProcess == processId;
    }

    private static MSP.Task[] Tasks(MSP.Project plan) => plan.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
    private static object Titles(MSP.Project plan) => Tasks(plan).Select(task => new { task.UniqueID, task.Name }).ToArray();
    private static object Outline(MSP.Project plan) => Tasks(plan).OrderBy(task => task.ID).Select(task => new
    {
        task.UniqueID,
        RowId = task.ID,
        task.OutlineLevel,
        ParentUniqueId = task.OutlineLevel > 1 ? task.OutlineParent?.UniqueID : null,
    }).ToArray();
    private static object Baselines(MSP.Project plan)
    {
        var tasks = Tasks(plan);
        return new
        {
            Tasks = tasks.Select(task => new
            {
                task.UniqueID, task.BaselineStart, task.BaselineFinish, task.BaselineDuration, task.BaselineWork, task.BaselineCost,
            }).ToArray(),
            Resources = plan.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                .Select(resource => new { resource.UniqueID, resource.BaselineWork, resource.BaselineCost }).ToArray(),
            Assignments = tasks.SelectMany(task => task.Assignments.Cast<MSP.Assignment>()).Where(assignment => assignment != null)
                .Select(assignment => new { assignment.UniqueID, assignment.BaselineWork, assignment.BaselineCost }).ToArray(),
        };
    }
    private static object Dates(MSP.Project plan) => Tasks(plan)
        .Select(task => new { task.UniqueID, task.Start, task.Finish, task.LevelingDelay }).ToArray();
    private static object Constraint(MSP.Task task) => new { task.ConstraintType, task.ConstraintDate };

    private static object ConstraintGraph(MSP.Project plan)
    {
        var tasks = Tasks(plan);
        return new
        {
            Outline = Outline(plan),
            Tasks = tasks.Select(task => new
            {
                task.UniqueID, task.Name, task.Start, task.Finish, task.Duration, task.Manual,
                task.ConstraintType, task.ConstraintDate, task.Deadline, task.LevelingDelay,
            }).ToArray(),
            Assignments = tasks.SelectMany(task => task.Assignments.Cast<MSP.Assignment>()).Where(assignment => assignment != null)
                .Select(assignment => new
                {
                    assignment.UniqueID, TaskId = assignment.Task.UniqueID, assignment.ResourceUniqueID,
                    assignment.Start, assignment.Finish, assignment.Work,
                }).ToArray(),
            Links = tasks.SelectMany(task => task.TaskDependencies.Cast<MSP.TaskDependency>())
                .Select(link => new { FromId = link.From.UniqueID, ToId = link.To.UniqueID, link.Type, link.Lag }).ToArray(),
        };
    }

    private static string RoleLookupValue(MSP.Application app, int index)
    {
        try
        {
            return app.CustomFieldValueListGetItem(MSP.PjCustomField.pjCustomTaskText8,
                MSP.PjValueListItem.pjValueListValue, index);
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
