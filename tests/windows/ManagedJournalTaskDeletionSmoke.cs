using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunTaskDeletion(MSP.Application app, string path, object service, string mode, List<string> proof)
    {
        const int target = 3;
        var phases = mode.Split('-');
        var restarting = phases[2] == "resume";
        var stage = phases[3];
        var directory = Path.GetDirectoryName(path);
        var originalPath = Path.Combine(directory, "u12-original.mpp");
        var expectedPath = Path.Combine(directory, "u12-survivors.json");
        var originalGraphPath = Path.Combine(directory, "u12-original-graph.json");
        int[] Uids() => Ready(() => app.ActiveProject.Tasks.Cast<MSP.Task>().Where(task => task != null)
            .Select(task => task.UniqueID).OrderBy(uid => uid).ToArray());
        void SelectTarget()
        {
            var row = stage == "Filtered" ? 1 : app.ActiveProject.Tasks.get_UniqueID(target).ID;
            Check(app.SelectRow(row, false) &&
                app.ActiveSelection.Tasks.Cast<MSP.Task>().Select(task => task.UniqueID).SequenceEqual(new[] { target }),
                "selected only UID 3 in the Project task table", proof);
        }

        if (!restarting)
        {
            Check(app.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: MSP.PjViewType.pjViewGantt),
                "selected the built-in single-pane Gantt for the fixture", proof);
            var fixture = app.ActiveProject;
            fixture.GetType().InvokeMember("RemoveFileProperties", BindingFlags.SetProperty, null, fixture,
                new object[] { false });
            if (stage == "Filtered")
            {
                const string filter = "Dinext U12 visible target";
                var uniqueId = app.FieldConstantToFieldName(MSP.PjField.pjTaskUniqueID);
                Check(app.FilterEdit(filter, TaskFilter: true, Create: true, FieldName: uniqueId, Test: "равно",
                        Value: target, ShowInMenu: false, ShowSummaryTasks: false) && app.FilterApply(filter),
                    "saved a filter that hides the two other tasks", proof);
            }
            if (stage == "Protected")
                fixture.Tasks.get_UniqueID(target).PhysicalPercentComplete = 25;
            Check(app.FileSave(), "saved the synthetic F02 copy with checkpoint properties enabled", proof);
            Check((string)Call(service, "Open") == "Unchanged" && Uids().SequenceEqual(new[] { 1, 2, 3 }),
                "bound the three-task synthetic schedule on localhost", proof);
            Check(app.FileCloseEx(Save: Discard), "closed the bound fixture before recording the original bytes", proof);
            Call(service, "DetachClosedDocument");
            File.WriteAllBytes(originalPath, ReadSavedBytes(path));
            Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                (string)Call(service, "Open") == "Unchanged", "reopened the saved original checkpoint", proof);
            File.WriteAllText(expectedPath, TaskDeletionSurvivors(app, target));
            File.WriteAllText(originalGraphPath, TaskDeletionSurvivors(app, 0));
            SelectTarget();
            TryNative(() => { app.EditDelete(); });
            Check(Uids().Contains(target), "the ordinary delete command left the linked task in place", proof);
            SelectTarget();
            var selected = app.ActiveSelection.Tasks.Cast<MSP.Task>().Single();
            Check((selected.Parent as MSP.Project)?.FullName == path, "the selected UID belongs to the active source MPP", proof);
            if (stage == "Protected" || stage == "DirtySource")
            {
                CheckRejectedDeletion(app, service, stage, originalGraphPath, proof);
                return;
            }
            Check((string)Call(service, "DeleteSelectedTask", false, "") == "" &&
                Uids().SequenceEqual(new[] { 1, 2, 3 }) && TaskDeletionSurvivors(app, target) == File.ReadAllText(expectedPath),
                "declining the preview kept the task graph unchanged", proof);
            if (stage != "Normal" && stage != "Filtered")
            {
                var interrupted = stage == "ServerRejected" ? "CandidateSaved" : stage;
                Reject("Simulated interruption after task deletion stage " + interrupted,
                    () => Call(service, "DeleteSelectedTask", true, interrupted));
                if (stage == "FileReplaced")
                    Check(Uids().SequenceEqual(new[] { 1, 2 }) && Directory.EnumerateFiles(directory, ".dinext-delete-*.bak").Count() == 1,
                        "the installed MPP and the original backup survived the interruption", proof);
                else
                    Check(TaskDeletionSurvivors(app, 0) == File.ReadAllText(originalGraphPath),
                        "the interruption left the original linked MPP intact", proof);
                return;
            }
            Check(Guid.TryParse((string)Call(service, "DeleteSelectedTask", true, ""), out _),
                "the journal received the native task deletion receipt from localhost", proof);
        }
        else
        {
            if (stage == "ServerRejected" || stage == "Protected" || stage == "DirtySource")
            {
                if (stage == "ServerRejected")
                    Reject("stale_revision", () => Call(service, "Open"));
                Check((string)Call(service, "Open") == "Unchanged" && Uids().Contains(target) &&
                    TaskDeletionSurvivors(app, 0) == File.ReadAllText(originalGraphPath),
                    "the unchanged working MPP survived a new Project process", proof);
                return;
            }
            if (stage == "CandidateSaved")
            {
                Reject("Удаление ждёт подтверждения", () => Call(service, "OpenOffline"));
                Check(Uids().Contains(target), "an unsubmitted candidate did not replace the original offline", proof);
            }
            var useSavedReceipt = stage == "ReceiptStored" || stage == "FileReplaced";
            if (useSavedReceipt)
                Check((string)Call(service, "OpenOffline") == "OfflineSnapshotUnavailable" && !Uids().Contains(target),
                    "the stored receipt installed the verified MPP without refreshing the old snapshot", proof);
            Check((string)Call(service, useSavedReceipt ? "RefreshOnline" : "Open") == "Unchanged",
                "the linked plan recovered in a new Project process", proof);
            if (stage == "Prepared")
            {
                Check(TaskDeletionSurvivors(app, 0) == File.ReadAllText(originalGraphPath),
                    "an interruption before saving the candidate preserved the original tasks", proof);
                SelectTarget();
                Check(Guid.TryParse((string)Call(service, "DeleteSelectedTask", true, ""), out _),
                    "a fresh confirmation worked after discarding the incomplete candidate", proof);
            }
        }

        Check(Ready(() => IsActive(app, path)) && Uids().SequenceEqual(new[] { 1, 2 }),
            "the working MPP reopened with just the selected UID removed", proof);
        Check(Ready(() => TaskDeletionSurvivors(app, target) == File.ReadAllText(expectedPath) &&
            app.ActiveProject.Tasks.get_UniqueID(2).ID == 2 && app.ActiveProject.Tasks.get_UniqueID(2).WBS == "2"),
            "surviving UIDs, dates and dependency were preserved with native row and WBS renumbering", proof);
        Check(!ReadSavedBytes(path).SequenceEqual(ReadSavedBytes(originalPath)),
            "the updated graph was persisted to the original path", proof);
    }

    private static void CheckRejectedDeletion(MSP.Application app, object service, string stage,
        string originalGraphPath, List<string> proof)
    {
        if (stage == "Protected")
        {
            var target = app.ActiveProject.Tasks.get_UniqueID(3);
            Check(Convert.ToInt32(target.PhysicalPercentComplete) == 25 && Convert.ToInt32(target.PercentComplete) == 0 &&
                Convert.ToInt32(target.PercentWorkComplete) == 0,
                "Project saved physical progress with the ordinary progress meters at zero", proof);
            Reject("Можно удалить только самостоятельную незапущенную задачу",
                () => Call(service, "DeleteSelectedTask", true, ""));
        }
        else
        {
            var project = app.ActiveProject;
            var savedNotes = project.ProjectNotes;
            var notes = savedNotes + " Synthetic U12 unsaved comment.";
            project.ProjectNotes = notes;
            Check(!project.Saved, "the linked MPP has unsaved native notes", proof);
            Reject("Сохраните или откройте заново", () => Call(service, "DeleteSelectedTask", true, ""));
            Check(project.ProjectNotes == notes, "the safeguard kept unsaved notes in memory", proof);
            project.ProjectNotes = savedNotes;
            var autoLink = !Convert.ToBoolean(project.AutoLinkTasks);
            project.AutoLinkTasks = autoLink;
            Reject("Сохраните или откройте заново", () => Call(service, "DeleteSelectedTask", true, ""));
            Check(Convert.ToBoolean(project.AutoLinkTasks) == autoLink,
                "the safeguard kept the unsaved automatic linking setting in memory", proof);
        }
        Check(app.ActiveProject.Tasks.get_UniqueID(3) != null &&
            TaskDeletionSurvivors(app, 0) == File.ReadAllText(originalGraphPath),
            "the safeguard kept the selected task and original MPP", proof);
    }

    private static string TaskDeletionSurvivors(MSP.Application app, int removedUid) =>
        new JavaScriptSerializer().Serialize(app.ActiveProject.Tasks.Cast<MSP.Task>()
            .Where(task => task != null && task.UniqueID != removedUid)
            .Select(task => new
            {
                task.UniqueID, task.Name, task.Start, task.Finish, task.Duration, task.Calendar,
                Links = task.TaskDependencies.Cast<MSP.TaskDependency>()
                    .Where(link => link.From.UniqueID == task.UniqueID)
                    .Select(link => new { To = link.To.UniqueID, link.Type, link.Lag, link.LagType }).ToArray(),
            }).ToArray());
}
