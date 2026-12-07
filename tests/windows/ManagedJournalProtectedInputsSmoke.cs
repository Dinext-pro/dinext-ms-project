using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using Clipboard = System.Windows.Forms.Clipboard;
using MSP = Microsoft.Office.Interop.MSProject;
using Office = Microsoft.Office.Core;

internal static partial class ManagedJournalSmoke
{
    private const string ExternalExportTitle = "U10 standalone title";
    private const string ExternalCheckpointText = "U10 outside the journal";

    private static void ChangeExternalVerifiedFile(MSP.Application app, string path, Dictionary<string, object> config,
        List<string> proof, bool afterCheckpoint)
    {
        Check(!app.ActiveProject.ReadOnly && File.Exists(JournalConnectionPath(path)) == afterCheckpoint &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN")),
            "U10 the writable synthetic MPP had the expected binding and no process OAuth token", proof);
        var titleKey = afterCheckpoint ? "EditedTaskTitle" : "FixtureTaskTitle";
        var title = (string)config[titleKey];
        var row = app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == title);
        var uid = row.UniqueID;
        var saved = ReadSavedBytes(path);
        if (afterCheckpoint)
            row.Text19 = ExternalCheckpointText;
        else
            row.Name = ExternalExportTitle;
        Check(app.FileSave() && !ReadSavedBytes(path).SequenceEqual(saved) &&
            app.FileCloseEx(Save: Discard) &&
            app.FileOpenEx(Name: path, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true),
            "U10 saved the standalone change and reopened it from disk", proof);
        row = Ready(() => app.ActiveProject.Tasks.get_UniqueID(uid));
        Check(row != null && (afterCheckpoint ? row.Text19 == ExternalCheckpointText : row.Name == ExternalExportTitle),
            "U10 read the externally saved value with Dinext unloaded", proof);
    }

    private static void CheckExternalVerifiedFile(MSP.Application app, string path, object service,
        Dictionary<string, object> config, List<string> proof, bool afterCheckpoint)
    {
        var title = afterCheckpoint ? (string)config["EditedTaskTitle"] : ExternalExportTitle;
        var row = app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == title);
        var uid = row.UniqueID;
        var binding = JournalConnectionPath(path);
        var originalBinding = afterCheckpoint ? File.ReadAllBytes(binding) : null;
        Check(!app.ActiveProject.ReadOnly && (afterCheckpoint ? row.Text19 == ExternalCheckpointText : !File.Exists(binding)),
            "U10 Project opened the writable copy containing the change saved outside Dinext", proof);
        Call(service, "ShowGantt");
        var saved = ReadSavedBytes(path);
        bool BindingPreserved() => afterCheckpoint ? File.ReadAllBytes(binding).SequenceEqual(originalBinding) : !File.Exists(binding);
        var reason = afterCheckpoint ? $"Текстовые поля задач MPP изменились вне журнала. UID {uid}." :
            Path.GetFileName(path).StartsWith("internal-schedule-", StringComparison.OrdinalIgnoreCase)
                ? "Сохранённый график отличается от выданного MPP"
                : "working_mpp_not_found";
        Reject(reason, () => Call(service, afterCheckpoint ? "OpenOffline" : "Open"));
        proof.Add("U10 the changed copy was denied managed admission: " + reason);
        foreach (var command in new[] { "Save", "Freeze", "Deliver" })
            Reject("Open the synthetic MPP journal first.", () => Call(service, command));
        Check(ReadSavedBytes(path).SequenceEqual(saved) && BindingPreserved(),
            "U10 admission and journal commands left the file and binding as they were", proof);

        if (afterCheckpoint)
        {
            var copy = Path.Combine(Path.GetDirectoryName(path), "u10-unverified-save-as.mpp");
            Check(!File.Exists(copy), "U10 started with a fresh Save As path", proof);
            bool? nativeSave = null;
            TryNative(() => nativeSave = app.FileSave());
            TryNative(() => app.FileSaveAs(Name: copy, Format: MSP.PjFileFormat.pjMPP));
            Check(nativeSave != true && !File.Exists(copy) && IsActive(app, path) && ReadSavedBytes(path).SequenceEqual(saved),
                "U10 native Save and Save As were refused for the externally modified linked MPP", proof);
        }
        Check(app.FileCloseEx(Save: Discard) &&
            app.FileOpenEx(Name: path, ReadOnly: true, NoAuto: true, DoNotLoadFromEnterprise: true),
            "U10 closed without saving and reopened the external file", proof);
        row = Ready(() => app.ActiveProject.Tasks.get_UniqueID(uid));
        Check(row?.Name == title && (!afterCheckpoint || row.Text19 == ExternalCheckpointText) && BindingPreserved(),
            "U10 reopened the standalone value with the same journal binding state", proof);
    }

    private static void CheckProtectedInputs(MSP.Application app, string path, object service,
        Dictionary<string, object> config, List<string> proof, int processId)
    {
        var originalTitle = (string)config["FixtureTaskTitle"];
        var editedTitle = (string)config["EditedTaskTitle"];
        var projectId = Uri.EscapeDataString((string)config["ProjectId"]);
        var planId = Uri.EscapeDataString((string)config["PlanId"]);
        var server = "http://127.0.0.1:8000/api/method/dinext_msproject.api.managed.";
        var query = "?project_id=" + projectId + "&plan_id=" + planId;
        var json = new JavaScriptSerializer();
        using (var client = new WebClient())
        {
            client.Proxy = null;
            var token = Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN");
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException("The protected input probe requires personal OAuth.");
            client.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
            Dictionary<string, object> Message(string url) =>
                (Dictionary<string, object>)json.Deserialize<Dictionary<string, object>>(client.DownloadString(url))["message"];
            Dictionary<string, object> Snapshot() =>
                (Dictionary<string, object>)Message(server + "plan_snapshot" + query)["snapshot"];
            string SavedContent() => (string)Call(service, "SavedDurationContentDigest");
            MSP.Task Find(string name) =>
                app.ActiveProject.Tasks.Cast<MSP.Task>().Single(task => task?.Name == name);
            MSP.Assignment Assignment() =>
                app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
                    .SelectMany(task => task.Assignments.Cast<MSP.Assignment>()).Single();
            MSP.TimeScaleValue Cell(MSP.PjAssignmentTimescaledData field)
            {
                var assignment = Assignment();
                var day = Convert.ToDateTime(assignment.Start, CultureInfo.InvariantCulture).Date;
                return assignment.TimeScaleData(day, day.AddDays(1), field, MSP.PjTimescaleUnit.pjTimescaleDays)[1];
            }

            Call(service, "ShowGantt");
            Check((string)Call(service, "Open") == "Unchanged", "verified Project MPP bound on localhost", proof);
            var initial = Snapshot();
            var uid = Find(originalTitle).UniqueID;
            var commands = config.TryGetValue("ProbeProtectedCommands", out var mode) ? (string)mode : "";
            Call(service, "Rename", uid, editedTitle);
            Call(service, "Save");
            var batch = (string)Call(service, "Freeze");
            Check(Guid.TryParse(batch, out _) && (string)Call(service, "States") == "Queued",
                "verified Project edit saved and available for submission", proof);
            var checkpoint = SavedContent();
            var receiptUrl = server + "receipt" + query + "&batch_id=" + batch;

            void CheckServerUnchanged(string operation)
            {
                Check(json.Serialize(Snapshot()) == json.Serialize(initial),
                    operation + " left the Dinext revision and tasks unchanged", proof);
                try
                {
                    Message(receiptUrl);
                    throw new InvalidOperationException(operation + " delivered the queued batch unexpectedly.");
                }
                catch (WebException error) when ((error.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound)
                {
                    error.Response.Dispose();
                }
            }

            void CheckNativeDrift(string operation, Func<object> read, Action edit,
                string saveReason = "checkpoint_mismatch", string sendReason = "Reopen or save the journaled edit before sending.",
                bool checkSaveAs = false, Action beforeClose = null)
            {
                var before = read();
                var saved = ReadSavedBytes(path);
                edit();
                Check(!Equals(read(), before), operation + " changed the open Project model", proof);
                TryNative(() => app.FileSave());
                if (checkSaveAs)
                {
                    var target = Path.Combine(Path.GetDirectoryName(path), "unverified-copy.mpp");
                    Check(!File.Exists(target), "U10 used a fresh Save As destination", proof);
                    TryNative(() => app.FileSaveAs(Name: target, Format: MSP.PjFileFormat.pjMPP));
                    Check(IsActive(app, path) && !File.Exists(target), "U10 native Save As created no MPP", proof);
                }
                Reject(saveReason, () => Call(service, "Save"));
                Reject(sendReason, () => Call(service, "Freeze"));
                Reject(sendReason, () => Call(service, "Deliver"));
                Check(ReadSavedBytes(path).SequenceEqual(saved) && SavedContent() == checkpoint &&
                    (string)Call(service, "States") == "Queued",
                    operation + " could neither overwrite the MPP nor submit the queued edit", proof);
                CheckServerUnchanged(operation);
                beforeClose?.Invoke();
                ReopenCheckpoint(operation, read, before);
            }

            void ReopenCheckpoint(string operation, Func<object> read, object before)
            {
                Check(app.FileCloseEx(Save: Discard), operation + " closed the unverified in-memory changes", proof);
                Call(service, "DetachClosedDocument");
                Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                    (string)Call(service, "OpenOffline") == "Unchanged" &&
                    Equals(read(), before) && SavedContent() == checkpoint,
                    operation + " restored the checked value from the same saved MPP", proof);
            }

            void InNativeTransaction(string title, Action operation)
            {
                app.OpenUndoTransaction(title);
                try { operation(); }
                finally { app.CloseUndoTransaction(); }
            }

            void WithOrdinaryMpp(Action<MSP.Window, string> operation)
            {
                var linked = app.ActiveWindow;
                var peerPath = Path.Combine(Path.GetDirectoryName(path), "ordinary-probe.mpp");
                Check(app.Projects.Count == 1 && IsActive(app, path) && File.Exists(peerPath),
                    "opened the ordinary fixture beside the checked working MPP", proof);
                Check(app.FileOpenEx(Name: peerPath, NoAuto: true, DoNotLoadFromEnterprise: true,
                    openPool: MSP.PjPoolOpen.pjDoNotOpenPool) && IsActive(app, peerPath) && app.Projects.Count == 2,
                    "the separate ordinary MPP is active in Project", proof);
                var peerWindow = app.ActiveWindow;
                try { operation(linked, peerPath); }
                finally
                {
                    peerWindow.Activate();
                    if (IsActive(app, peerPath))
                        app.FileCloseEx(Save: Discard);
                }
                Check(app.Projects.Count == 1 && IsActive(app, path), "closed only the ordinary fixture", proof);
            }

            void CheckHistory()
            {
                const string draftTitle = "DINEXT U09 unsaved draft";
                WithOrdinaryMpp((linked, peerPath) =>
                {
                    var peer = app.ActiveWindow;
                    var ordinary = app.ActiveProject.Tasks.Cast<MSP.Task>()
                        .First(task => task != null && task.UniqueID != uid && !(bool)task.Summary &&
                            !(bool)task.Milestone && !(bool)task.Manual);
                    var draftUid = ordinary.UniqueID;
                    var ordinaryTitle = ordinary.Name;
                    linked.Activate();
                    var saved = ReadSavedBytes(path);
                    string DraftTaskTitle() => app.ActiveProject.Tasks.get_UniqueID(draftUid).Name;
                    void FromOrdinary(string command, string label, Func<int> entries, Func<bool> attempt)
                    {
                        Check(entries() > 0, $"U09 native {command} has entries before checking the toolbar", proof);
                        CheckQuickAccessHistory(processId, path, command, label, "the linked MPP", proof);
                        peer.Activate();
                        Check(IsActive(app, peerPath), $"U09 native {command} started from the ordinary MPP", proof);
                        CheckQuickAccessHistory(processId, peerPath, command, label, "the ordinary MPP beside the linked MPP", proof);
                        Check(attempt(), $"U09 native {command} executed in Project", proof);
                        Check(ordinary.Name == ordinaryTitle, $"U09 native {command} preserved the ordinary MPP's task", proof);
                        if (!IsActive(app, path))
                            linked.Activate();
                    }
                    void CheckHistoryBoundary(string operation)
                    {
                        var title = DraftTaskTitle();
                        Check(title == draftTitle || title == ordinaryTitle,
                            operation + " left the recorded draft or the checked title in the linked MPP", proof);
                        if (title == draftTitle)
                        {
                            const string sendMismatch = "Reopen or save the journaled edit before sending.";
                            Reject(sendMismatch, () => Call(service, "Freeze"));
                            Reject(sendMismatch, () => Call(service, "Deliver"));
                            proof.Add(operation + " could not send the unsaved native draft");
                        }
                        else
                        {
                            Reject("checkpoint_mismatch", () => Call(service, "Save"));
                            proof.Add(operation + " could not commit a draft that differed from the native document");
                        }
                        TryNative(() => app.FileSave());
                        Check(ReadSavedBytes(path).SequenceEqual(saved) && SavedContent() == checkpoint &&
                            (string)Call(service, "States") == "Queued,Applied",
                            operation + " did not save the draft or replace the approved package", proof);
                        CheckServerUnchanged(operation);
                    }

                    InNativeTransaction("U09 pending title", () => Call(service, "Rename", draftUid, draftTitle));
                    Check(DraftTaskTitle() == draftTitle && app.GetUndoListCount() > 0 &&
                        (string)Call(service, "States") == "Queued,Applied",
                        "the second journal edit created a native Undo entry without saving", proof);

                    FromOrdinary("Undo", "Отменить", () => app.GetUndoListCount(), () => app.EditUndo());
                    Check(DraftTaskTitle() == ordinaryTitle, "U09 native Undo restored the checked title", proof);
                    CheckHistoryBoundary("U09 native Undo");

                    FromOrdinary("Redo", "Вернуть", () => app.GetRedoListCount(), () => app.EditRedo());
                    Check(DraftTaskTitle() == draftTitle, "U09 native Redo restored the unsaved draft", proof);
                    CheckHistoryBoundary("U09 native Redo");

                    var linkedTask = app.ActiveProject.Tasks.get_UniqueID(draftUid);
                    var nameField = app.FieldConstantToFieldName(MSP.PjField.pjTaskName);
                    var input = new ProjectWindowInput(processId);
                    void PressShortcut(MSP.Window window, string file, string scope, char key, Func<int> entries)
                    {
                        var label = $"U09 Ctrl+{key} in {scope}";
                        window.Activate();
                        Check(IsActive(app, file), label + " targeted the selected fixture", proof);
                        var count = entries();
                        Check(count > 0, label + " had a native history entry", proof);
                        var row = app.ActiveProject.Tasks.get_UniqueID(draftUid);
                        Check(app.SelectTaskField(row.ID, nameField, false), label + " selected the task grid", proof);
                        var before = linkedTask.Name;
                        var target = FindProjectWindow(processId, file, scope).Current.NativeWindowHandle;
                        var focus = input.PressControlShortcut(new IntPtr(target), key);
                        if (linkedTask.Name == before)
                        {
                            // The next keyboard message must reach the same grid even when the shortcut is disabled.
                            Check(IsActive(app, file), label + " left the same fixture active", proof);
                            input.PostKey(focus, 0x28); // Down arrow
                            ProjectWindowInput.WaitUntil(() => app.ActiveCell.Task?.UniqueID != row.UniqueID,
                                label + " did not process the following keyboard navigation.");
                            Check(entries() == count && linkedTask.Name == before,
                                label + " did not consume history after the grid processed a keyboard message", proof);
                        }
                        else
                        {
                            proof.Add(label + " changed the in-memory task title");
                        }
                        Check(ordinary.Name == ordinaryTitle, label + " preserved the ordinary MPP's task", proof);
                        if (!IsActive(app, path))
                            linked.Activate();
                        CheckHistoryBoundary(label);
                    }

                    foreach (var fixture in new[]
                    {
                        (Window: linked, Path: path, Scope: "the linked MPP"),
                        (Window: peer, Path: peerPath, Scope: "the ordinary MPP beside the linked MPP")
                    })
                    {
                        PressShortcut(fixture.Window, fixture.Path, fixture.Scope, 'Z', () => app.GetUndoListCount());
                        if (DraftTaskTitle() == draftTitle)
                            Check(app.EditUndo() && DraftTaskTitle() == ordinaryTitle,
                                "U09 prepared a native Redo entry after the blocked keyboard Undo", proof);
                        PressShortcut(fixture.Window, fixture.Path, fixture.Scope, 'Y', () => app.GetRedoListCount());
                        if (DraftTaskTitle() == ordinaryTitle)
                            Check(app.EditRedo() && DraftTaskTitle() == draftTitle,
                                "U09 restored the pending draft after the blocked keyboard Redo", proof);
                    }

                    Check(app.FileCloseEx(Save: Discard), "closed the linked MPP without saving the native draft", proof);
                    Call(service, "DetachClosedDocument");
                    Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                        (string)Call(service, "OpenOffline") == "UnsavedDiscarded" &&
                        (string)Call(service, "States") == "Queued,Discarded" &&
                        DraftTaskTitle() == ordinaryTitle && SavedContent() == checkpoint,
                        "U09 reopened the checked MPP and discarded the unsaved draft", proof);
                });
            }

            void CheckComposition()
            {
                const string poolError = "общий пул ресурсов";
                var directory = Path.GetDirectoryName(path);
                var peerPath = Path.Combine(directory, "ordinary-probe.mpp");
                var xmlPath = Path.Combine(directory, "ordinary-probe.xml");
                string Composition() => json.Serialize(new
                {
                    app.ActiveProject.ResourcePoolName,
                    Resources = app.ActiveProject.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                        .Select(resource => new { resource.UniqueID, resource.Name, resource.MaxUnits }).ToArray(),
                    Subprojects = app.ActiveProject.Subprojects.Count,
                    Tasks = app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
                        .Select(task => new { task.UniqueID, task.Name, task.Subproject, task.OutlineLevel,
                            task.Start, task.Finish, task.Predecessors, task.Text8, task.Text12 }).ToArray(),
                });
                void CheckCompositionRoute(string operation, Action attempt, bool allowMemoryChanges = false)
                {
                    var before = Composition();
                    var saved = ReadSavedBytes(path);
                    TryNative(attempt);
                    Check(app.Projects.Count == 1 && IsActive(app, path),
                        operation + " returned to the same linked MPP", proof);
                    var changed = Composition() != before;
                    Check(allowMemoryChanges || !changed, operation + " completed in the expected native scope", proof);
                    TryNative(() => app.FileSave());
                    if (changed)
                    {
                        foreach (var command in new[] { "Save", "Freeze", "Deliver" })
                            RejectUnverifiedDocument(() => Call(service, command));
                        proof.Add(operation + " changed the open model but could not be saved or sent");
                    }
                    else
                    {
                        Reject("В журнале нет сохранённых правок", () => Call(service, "Freeze"));
                        proof.Add(operation + " left the checked model with no new journaled changes");
                    }
                    Check(ReadSavedBytes(path).SequenceEqual(saved) && SavedContent() == checkpoint &&
                        (string)Call(service, "States") == "Queued",
                        operation + " left the approved MPP and queued edit intact after native save", proof);
                    CheckServerUnchanged(operation);
                    if (changed)
                        ReopenCheckpoint(operation, Composition, before);
                }
                Check(File.Exists(peerPath) && File.Exists(xmlPath), "U08 prepared separate Project MPP and XML inputs", proof);
                CheckCompositionRoute("U08 direct task subproject", () =>
                    app.ActiveProject.Tasks.get_UniqueID(uid).Subproject = peerPath);
                CheckCompositionRoute("U08 direct insertion", () =>
                {
                    Check(app.SelectRow(app.ActiveProject.Tasks.get_UniqueID(uid).ID, false),
                        "U08 selected a row in the linked MPP", proof);
                    app.ConsolidateProjects(Filenames: peerPath, NewWindow: false, AttachToSources: true,
                        openPool: MSP.PjPoolOpen.pjDoNotOpenPool);
                });
                CheckCompositionRoute("U08 direct XML append", () =>
                {
                    try
                    {
                        app.FileOpenEx(Name: xmlPath, Merge: MSP.PjMergeType.pjAppend, TaskInformation: true,
                            NoAuto: true, FormatID: "MSProject.XML", openPool: MSP.PjPoolOpen.pjDoNotOpenPool,
                            DoNotLoadFromEnterprise: true);
                    }
                    catch (COMException error) when (error.HResult == 0x044D ||
                        error.HResult == unchecked((int)0x800A044D))
                    {
                        proof.Add("Project rejected the XML append entry point with error 0x044D");
                    }
                });
                CheckCompositionRoute("U08 XML wizard Append",
                    () => ProjectXmlImportWizard.Import(app, processId, xmlPath, merge: false), allowMemoryChanges: true);
                CheckCompositionRoute("U08 XML wizard Merge",
                    () => ProjectXmlImportWizard.Import(app, processId, xmlPath, merge: true), allowMemoryChanges: true);

                WithOrdinaryMpp((linked, poolPath) =>
                {
                    linked.Activate();
                    Check(IsActive(app, path), "U08 selected the linked MPP before sharing resources", proof);
                    CheckNativeDrift("U08 shares the ordinary resource pool",
                        () => app.ActiveProject.ResourcePoolName,
                        () => Check(app.ResourceSharing(Share: true, Name: Path.GetFileName(poolPath), Pool: true) &&
                            string.Equals(app.ActiveProject.ResourcePoolName, poolPath, StringComparison.OrdinalIgnoreCase),
                            "U08 Project linked the ordinary resource pool in memory", proof),
                        poolError, poolError,
                        beforeClose: () => Check(app.ResourceSharing(Share: false),
                            "U08 detached the ordinary pool before closing the fixture", proof));
                });
                WithOrdinaryMpp((linked, _) =>
                {
                    var peerWindow = app.ActiveWindow;
                    linked.Activate();
                    string Pool() => app.Projects.Cast<MSP.Project>().Single(project =>
                        Path.GetFileName(project.FullName) == "ordinary-probe.mpp").ResourcePoolName;
                    CheckNativeDrift("U08 ordinary plan shares the working resource pool", Pool,
                        () =>
                        {
                            peerWindow.Activate();
                            Check(app.ResourceSharing(Share: true, Name: Path.GetFileName(path), Pool: true) &&
                                string.Equals(Pool(), path, StringComparison.OrdinalIgnoreCase),
                                "U08 the ordinary plan started consuming the working resource pool", proof);
                            linked.Activate();
                        }, poolError, poolError,
                        beforeClose: () =>
                        {
                            peerWindow.Activate();
                            Check(app.ResourceSharing(Share: false),
                                "U08 detached the working pool before closing the fixture", proof);
                            linked.Activate();
                        });
                });
            }

            void CheckScheduleInputs()
            {
                const MSP.PjAssignmentTimescaledData actual = MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledActualWork;
                const MSP.PjAssignmentTimescaledData planned = MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledWork;
                const MSP.PjAssignmentTimescaledData baseline = MSP.PjAssignmentTimescaledData.pjAssignmentTimescaledBaselineWork;
                CheckNativeDrift("U06 actual work and U10 Save/Save As", () => Cell(actual).Value, () => Cell(actual).Value = 90,
                    checkSaveAs: true);
                CheckNativeDrift("U06 planned work", () => Cell(planned).Value, () =>
                {
                    var cell = Cell(planned);
                    cell.Value = Equals(cell.Value, "180") ? 210 : 180;
                });
                CheckNativeDrift("U04 independent baseline cell", () => Cell(baseline).Value, () =>
                {
                    var cell = Cell(baseline);
                    cell.Value = Equals(cell.Value, "90") ? 60 : 90;
                });
                CheckNativeDrift("U07 task split", () => Find(editedTitle).SplitParts.Count, () =>
                {
                    var task = Find(editedTitle);
                    var start = Convert.ToDateTime(task.Start, CultureInfo.InvariantCulture);
                    task.Split(start.AddHours(1), start.AddHours(2));
                });
                CheckNativeDrift("U13 calendar exception", () => app.ActiveProject.Calendar.Exceptions.Count, () =>
                {
                    var date = Convert.ToDateTime(Find(editedTitle).Start, CultureInfo.InvariantCulture).Date.AddDays(7);
                    app.ActiveProject.Calendar.Exceptions.Add(MSP.PjExceptionType.pjDaily, Start: date, Finish: date,
                        Name: "DINEXT unverified holiday");
                }, "project_calendar_changed", "project_calendar_changed");
                CheckNativeDrift("U13 Text8 lookup", () => ReadLookupEntry(app), () =>
                    app.CustomFieldValueListAdd(LookupField, "DINEXT unverified role", Index: 1),
                    "project_task_lookup_changed", "project_task_lookup_changed");
                CheckNativeDrift("U13 status date", () => app.ActiveProject.StatusDate, () =>
                    app.ProjectSummaryInfo(StatusDate: new DateTime(2028, 3, 5)));
            }

            void CheckTaskOrder()
            {
                MSP.Task[] Tasks() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
                string TaskOrder() => json.Serialize(Tasks().OrderBy(task => task.ID)
                    .Select(task => new { task.ID, task.UniqueID, task.WBS }).ToArray());
                string Hierarchy() => json.Serialize(Tasks().OrderBy(task => task.UniqueID).Select(task => new
                {
                    task.UniqueID,
                    task.OutlineLevel,
                    Parent = task.OutlineLevel > 1 ? task.OutlineParent?.UniqueID : null,
                }).ToArray());
                string TaskCalendars() => json.Serialize(Tasks().OrderBy(task => task.UniqueID)
                    .Select(task => new { task.UniqueID, task.Calendar, task.IgnoreResourceCalendar }).ToArray());

                var nameField = app.FieldConstantToFieldName(MSP.PjField.pjTaskName);
                bool SortByName(bool renumber) =>
                    app.Sort(Key1: nameField, Ascending1: true, Renumber: renumber, Outline: true);

                var originalOrder = TaskOrder();
                var originalHierarchy = Hierarchy();
                var originalCalendars = TaskCalendars();
                Check(SortByName(renumber: false) && TaskOrder() == originalOrder && Hierarchy() == originalHierarchy,
                    "U03 view sort kept the physical row IDs, WBS and hierarchy", proof);
                Reject("В журнале нет сохранённых правок", () => Call(service, "Freeze"));
                CheckServerUnchanged("U03 sort without renumbering");

                var originalEnumeration = Tasks().Select(task => task.UniqueID).ToArray();
                CheckNativeDrift("U03 sort with renumbering", TaskOrder, () =>
                {
                    Check(SortByName(renumber: true) && Hierarchy() == originalHierarchy,
                        "U03 native sort kept the same task UIDs and parents", proof);
                    Check(!Tasks().Select(task => task.UniqueID).SequenceEqual(originalEnumeration) &&
                        TaskCalendars() == originalCalendars,
                        "U03 reordered the native task collection while keeping task calendar settings", proof);
                }, checkSaveAs: true);
                Check(Hierarchy() == originalHierarchy, "U03 reopened the original hierarchy after renumbering", proof);
            }

            void CheckStructureInput()
            {
                const int sourceUid = 10;
                const int destinationUid = 4;
                const string indent = "U03 Alt+Shift+Right";
                const string outdent = "U03 Alt+Shift+Left";
                var input = new ProjectWindowInput(processId);
                var nameField = app.FieldConstantToFieldName(MSP.PjField.pjTaskName);
                var ribbon = (Office.CommandBars)app.CommandBars;
                MSP.Task Row(int id) => app.ActiveProject.Tasks.get_UniqueID(id);
                MSP.Task[] Tasks() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
                string Structure() => json.Serialize(Tasks().OrderBy(task => task.ID).Select(task => new
                {
                    task.UniqueID, task.OutlineLevel, task.WBS, task.Name, task.Start, task.Finish,
                    task.Predecessors, task.Calendar, task.Work,
                    Parent = task.OutlineLevel > 1 ? task.OutlineParent?.UniqueID : null,
                }).ToArray());

                void Select(string file, int id, bool fullRow)
                {
                    Check(IsActive(app, file), "U03 selected the expected synthetic document", proof);
                    var task = Row(id);
                    Check(fullRow ? app.SelectRow(task.ID, false) &&
                        app.ActiveSelection.Tasks.Cast<MSP.Task>().Select(row => row.UniqueID).SequenceEqual(new[] { id })
                        : app.SelectTaskField(task.ID, nameField, false) && app.ActiveCell.Task?.UniqueID == id,
                        $"U03 selected the intended task UID {id}", proof);
                }

                void CheckWorkingRoute(string operation, Action attempt)
                {
                    var before = Structure();
                    var saved = ReadSavedBytes(path);
                    TryNative(attempt);
                    Check(IsActive(app, path), operation + " returned to the linked MPP", proof);
                    var changed = Structure() != before;
                    TryNative(() => app.FileSave());
                    if (changed)
                    {
                        foreach (var command in new[] { "Save", "Freeze", "Deliver" })
                            RejectUnverifiedDocument(() => Call(service, command));
                        proof.Add(operation + " changed the open model but was rejected by the journal");
                    }
                    else
                    {
                        proof.Add(operation + " preserved the open hierarchy and task values");
                    }
                    Check(ReadSavedBytes(path).SequenceEqual(saved) && SavedContent() == checkpoint &&
                        (string)Call(service, "States") == "Queued",
                        operation + " preserved the saved MPP and verified queue", proof);
                    CheckServerUnchanged(operation);
                    if (changed)
                        ReopenCheckpoint(operation, Structure, before);
                }

                WithOrdinaryMpp((_, peer) =>
                {
                    Check(app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt),
                        "U03 opened Gantt in the ordinary MPP", proof);
                    var originalParent = Row(sourceUid).OutlineParent.UniqueID;
                    Select(peer, sourceUid, fullRow: false);
                    input.PressOutlineShortcut(indent: true);
                    Check(Row(sourceUid).OutlineParent.UniqueID == 9, indent + " changed the parent in the ordinary MPP", proof);
                    Select(peer, sourceUid, fullRow: false);
                    input.PressOutlineShortcut(indent: false);
                    Check(Row(sourceUid).OutlineParent.UniqueID == originalParent,
                        outdent + " restored the parent in the ordinary MPP", proof);
                });
                Select(path, sourceUid, fullRow: false);
                CheckWorkingRoute(indent, () => input.PressOutlineShortcut(indent: true));
                Select(path, sourceUid, fullRow: false);
                CheckWorkingRoute(outdent, () => input.PressOutlineShortcut(indent: false));

                var originalSequence = input.ClipboardSequence;
                var previousClipboard = Clipboard.GetDataObject();
                uint ownedSequence = 0;
                void WriteClipboard(Action action)
                {
                    var before = input.ClipboardSequence;
                    Check(before == originalSequence || before == ownedSequence && input.OwnsClipboard,
                        "U03 no other application replaced the clipboard", proof);
                    try { action(); }
                    finally
                    {
                        var after = input.ClipboardSequence;
                        if (after != before && input.OwnsClipboard)
                            ownedSequence = after;
                    }
                }

                void PasteStructuredRow(string file, Action paste)
                {
                    Select(file, destinationUid, fullRow: true);
                    Check(ownedSequence != 0 && ownedSequence == input.ClipboardSequence && input.OwnsClipboard &&
                        Clipboard.GetDataObject()?.GetDataPresent("MPDB", autoConvert: false) == true &&
                        ownedSequence == input.ClipboardSequence && input.OwnsClipboard,
                        "U03 Project supplied a structured task row to the selected destination", proof);
                    WriteClipboard(paste);
                }

                try
                {
                    WithOrdinaryMpp((_, peer) =>
                    {
                        Check(app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt),
                            "U03 opened the ordinary MPP for row cut and paste", proof);
                        var taskName = Row(sourceUid).Name;
                        var taskCount = Tasks().Length;
                        Select(peer, sourceUid, fullRow: true);
                        WriteClipboard(() => ribbon.ExecuteMso("Cut"));
                        Check(!Tasks().Any(task => task.UniqueID == sourceUid) && Tasks().Length == taskCount - 1,
                            "U03 Cut removed the selected row in the ordinary MPP", proof);
                        PasteStructuredRow(peer, () => ribbon.ExecuteMso("Paste"));
                        var inserted = Tasks().Single(task => task.Name == taskName);
                        Check(Tasks().Length == taskCount && inserted.ID < Row(destinationUid).ID,
                            "U03 Paste inserted the cut task before the destination in the ordinary MPP", proof);
                    });

                    Select(path, sourceUid, fullRow: true);
                    CheckWorkingRoute("U03 Cut", () => WriteClipboard(() => ribbon.ExecuteMso("Cut")));
                    Select(path, sourceUid, fullRow: true);
                    WriteClipboard(() => Check(app.EditCopy(), "U03 copied a synthetic Project row for the Paste probe", proof));
                    PasteStructuredRow(path, () => CheckWorkingRoute("U03 Paste", () => ribbon.ExecuteMso("Paste")));
                }
                finally
                {
                    if (ownedSequence != 0 && ownedSequence == input.ClipboardSequence && input.OwnsClipboard)
                    {
                        if (previousClipboard == null)
                            Clipboard.Clear();
                        else
                            Clipboard.SetDataObject(previousClipboard, true);
                    }
                }
                ReopenCheckpoint("U03 shortcuts and row clipboard", Structure, Structure());
                Check((string)Call(service, "States") == "Queued", "U03 reopened the same checked queue", proof);
            }

            void CheckLeveling()
            {
                var resource = app.ActiveProject.Resources[1];
                Check(resource.Assignments.Count == 2 && (bool)resource.Overallocated,
                    "U14 fixture has two assignments competing for one resource", proof);
                string Schedule() => json.Serialize(app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
                    .Select(task => new { task.UniqueID, task.Start, task.Finish, task.LevelingDelay }).ToArray());
                CheckNativeDrift("U14 Level Now", Schedule, () => app.LevelNow(All: true));
                var accepted = Schedule();
                Check(app.CalculateProject() && Schedule() == accepted && SavedContent() == checkpoint,
                    "U14 recalculating the verified schedule preserved its protected fields", proof);
                CheckServerUnchanged("U14 Calculate Project");
            }

            if (commands == "History")
                CheckHistory();
            else if (commands == "Composition")
                CheckComposition();
            else if (commands == "Structure")
                CheckTaskOrder();
            else if (commands == "StructureInput")
                CheckStructureInput();
            else if (config.TryGetValue("ProbeLeveling", out var leveling) && Equals(leveling, true))
                CheckLeveling();
            else
                CheckScheduleInputs();

            Check(DeliverWithRetry(service) == "ReceiptStored", "verified Project edit reached Dinext after reopening", proof);
            Call(service, "Confirm");
            var final = Snapshot();
            var previousTasks = ((IEnumerable)initial["tasks"]).Cast<Dictionary<string, object>>().ToArray();
            var currentTasks = ((IEnumerable)final["tasks"]).Cast<Dictionary<string, object>>().ToArray();
            var expectedTaskId = (string)config["FixtureTaskId"];
            var previousById = previousTasks.ToDictionary(task => (string)task["taskId"]);
            var updated = currentTasks.Single(task => Equals(task["taskId"], expectedTaskId));
            var original = previousById[expectedTaskId];
            Check(currentTasks.Length == previousTasks.Length && !Equals(final["revision"], initial["revision"]) &&
                Equals(updated["title"], editedTitle) && !Equals(updated["version"], original["version"]) &&
                currentTasks.Where(task => !Equals(task["taskId"], expectedTaskId))
                    .All(task => json.Serialize(task) == json.Serialize(previousById[(string)task["taskId"]])) &&
                Equals(Message(receiptUrl)["batchId"], batch) &&
                (string)Call(service, "States") == (commands == "History" ? "Acknowledged,Discarded" : "Acknowledged"),
                "only the authorized task changed on Dinext and received the expected receipt", proof);
        }
    }

    private static AutomationElement FindProjectWindow(int processId, string path, string scope)
    {
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
        var name = Path.GetFileNameWithoutExtension(path);
        var window = windows.Cast<AutomationElement>().FirstOrDefault(item =>
            item.Current.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
        if (window == null)
        {
            var titles = string.Join(", ", windows.Cast<AutomationElement>().Select(item => item.Current.Name));
            throw new InvalidOperationException($"Could not select the synthetic Project window in {scope}. Windows: {titles}.");
        }
        return window;
    }

    private static void CheckQuickAccessHistory(int processId, string path, string command, string label, string scope, List<string> proof)
    {
        var window = FindProjectWindow(processId, path, scope);
        var toolbar = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ToolBar),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "Панель быстрого доступа"),
                new PropertyCondition(AutomationElement.NameProperty, "Quick Access Toolbar"))));
        if (toolbar == null)
            throw new InvalidOperationException($"Could not find Project's Quick Access Toolbar in {scope}.");
        var buttons = toolbar.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton));
        var button = buttons.Cast<AutomationElement>().SingleOrDefault(item =>
            item.Current.Name.StartsWith(command, StringComparison.OrdinalIgnoreCase) ||
            item.Current.Name.StartsWith(label, StringComparison.OrdinalIgnoreCase));
        if (button == null)
        {
            var names = string.Join(", ", buttons.Cast<AutomationElement>().Select(item => item.Current.Name));
            throw new InvalidOperationException($"Could not find the Project Quick Access {command} menu in {scope}. Menus: {names}.");
        }

        var menu = button.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem));
        if (menu == null)
            throw new InvalidOperationException($"Could not find the list control for Project's {command} button in {scope}.");
        var list = (ExpandCollapsePattern)menu.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        ProjectWindowInput.WaitUntil(() => !button.Current.IsEnabled && !menu.Current.IsEnabled,
            $"The Project Quick Access {command} menu was enabled in {scope}.");
        var before = list.Current.ExpandCollapseState;
        if (before != ExpandCollapseState.LeafNode)
        {
            try { list.Expand(); }
            catch (ElementNotEnabledException) { }
        }
        var after = list.Current.ExpandCollapseState;
        Check(after == ExpandCollapseState.Collapsed || after == ExpandCollapseState.LeafNode,
            $"U09 Quick Access {command} list remained unavailable in {scope} ({before} to {after})", proof);
    }

    private static string ReadLookupEntry(MSP.Application app)
    {
        try { return app.CustomFieldValueListGetItem(LookupField, MSP.PjValueListItem.pjValueListValue, 1) ?? ""; }
        catch (COMException error) when (error.HResult == 0x044D || error.HResult == unchecked((int)0x800A044D))
        {
            return "";
        }
    }

    private static void RejectUnverifiedDocument(Action operation)
    {
        var reasons = new[]
        {
            "Текстовые поля задач MPP изменились вне журнала",
            "The native tasks differ from the configured mapping.",
            "checkpoint_mismatch",
            "project_calendar_changed",
            "project_task_lookup_changed",
            "Reopen or save the journaled edit before sending.",
        };
        try { operation(); }
        catch (Exception error)
        {
            if (reasons.Any(reason => error.GetBaseException().Message.Contains(reason)))
                return;
            throw new InvalidOperationException("The native operation failed at an unexpected journal boundary.", error);
        }
        throw new InvalidOperationException("The journal accepted an unverified change to the working MPP.");
    }
}
