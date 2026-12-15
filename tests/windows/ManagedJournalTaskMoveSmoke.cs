using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void RunTaskMove(MSP.Application app, string path, object service, string mode, List<string> proof)
    {
        const int Outer = 1;
        const int Operations = 2;
        const int Installation = 3;
        const int Inspection = 4;
        const int Milestone = 5;
        const int ManualDuration = 10;
        MSP.Task Row(int uid) => app.ActiveProject.Tasks.get_UniqueID(uid);
        int? Parent(int uid) => Row(uid).OutlineLevel > 1 ? Row(uid).OutlineParent.UniqueID : (int?)null;
        string Content() => (string)Call(service, "SavedDurationContentDigest");
        int[] Children(int uid) => app.ActiveProject.Tasks.Cast<MSP.Task>()
            .Where(task => task != null && Parent(task.UniqueID) == uid).OrderBy(task => task.ID)
            .Select(task => task.UniqueID).ToArray();

        void Select(int uid) => Check(app.EditGoTo(ID: Row(uid).ID) && app.SelectRow(),
            "selected the native task UID " + uid, proof);

        void CheckProtectedSchedule()
        {
            var relationship = Row(Inspection).TaskDependencies.Cast<MSP.TaskDependency>()
                .Single(link => link.From.UniqueID == Installation && link.To.UniqueID == Inspection);
            var expected = DateTime.ParseExact("2027-03-09T11:00:00", "s", CultureInfo.InvariantCulture);
            var actual = Row(Inspection).Start;
            var lag = Convert.ToInt32(relationship.Lag);
            var units = Convert.ToInt32(relationship.LagType);
            if (!Equals(actual, expected) || lag != 120 || units != 3)
                throw new InvalidDataException($"F14 inspection: start {actual}, lag {lag}, lag format {units}.");
            Check(relationship.Type == MSP.PjTaskLinkType.pjFinishToStart &&
                app.ActiveProject.Calendar.Exceptions.Count > 0 &&
                app.ActiveProject.Tasks.Cast<MSP.Task>().Count(task => task != null) == 11,
                "the work calendar, exact start, 120 working minutes, task identities and link type agree", proof);
        }

        Call(service, "ShowGantt");
        if (mode == "working-move-stage")
        {
            Check((string)Call(service, "Open") == "Unchanged" && Parent(Milestone) == Operations,
                "bound the verified F14 using personal OAuth and read the original hierarchy", proof);
            var original = Content();
            Select(Milestone);
            Reject("Simulated interruption after task move stage CandidateSaved",
                () => Call(service, "MoveSelectedTask", Outer, Operations, "CandidateSaved"));
            Check((string)Call(service, "PendingTaskMoveState") == "CandidateSaved" && Content() == original &&
                Parent(Milestone) == Operations, "persisted the move candidate without changing the working MPP", proof);
            CheckProtectedSchedule();
            return;
        }

        if (mode == "working-move-resume")
        {
            Check((string)Call(service, "OpenOfflineWithoutTransport") == "Unchanged" &&
                (string)Call(service, "PendingTaskMoveState") == "CandidateSaved" && Parent(Milestone) == Operations,
                "reopened the original MPP offline with its pending move", proof);
            Call(service, "RestoreTransport");
            Check((string)Call(service, "RefreshOnline") == "Unchanged" &&
                (string)Call(service, "PendingTaskMoveState") == "" && Parent(Milestone) == Outer &&
                Row(Milestone).ID + 1 == Row(Operations).ID, "installed the first move on its receipt", proof);
            Select(ManualDuration);
            Reject("Simulated interruption after task move stage FileReplaced",
                () => Call(service, "MoveSelectedTask", Operations, Inspection, "FileReplaced"));
            Check((string)Call(service, "PendingTaskMoveState") == "ReceiptStored" &&
                Parent(ManualDuration) == Operations && Row(ManualDuration).ID + 1 == Row(Inspection).ID &&
                Directory.EnumerateFiles(Path.GetDirectoryName(path), ".dinext-move-*.bak").Count() == 1,
                "the in-branch move used the updated revision and kept a backup until recovery", proof);
            CheckProtectedSchedule();
            return;
        }

        Check(mode == "working-move-reopen" &&
            (string)Call(service, "OpenOfflineWithoutTransport") == "OfflineSnapshotUnavailable" &&
            (string)Call(service, "PendingTaskMoveState") == "" &&
            Parent(Milestone) == Outer && Row(ManualDuration).ID + 1 == Row(Inspection).ID &&
            !Directory.EnumerateFiles(Path.GetDirectoryName(path), ".dinext-move-*.bak").Any(),
            "finished installing the confirmed move offline after Project restarted", proof);
        Call(service, "RestoreTransport");
        Check((string)Call(service, "RefreshOnline") == "Unchanged", "refreshed personal authority for the new revision", proof);
        var savedBeforeGroup = Content();
        Select(Outer);
        Reject("task_move_cycle", () => Call(service, "MoveSelectedTask", Operations, 0, ""));
        Select(Operations);
        Reject("task_move_invalid_parent", () => Call(service, "MoveSelectedTask", Milestone, 0, ""));
        Check((string)Call(service, "PendingTaskMoveState") == "" && Content() == savedBeforeGroup &&
            Parent(Operations) == Outer && Parent(Milestone) == Outer,
            "blocked putting a stage under its descendant or an existing milestone before changing the plan", proof);
        var children = Children(Operations);
        var groupBatch = (string)Call(service, "MoveSelectedTask", 0, Outer, "");
        Check(Guid.TryParse(groupBatch, out _) &&
            Parent(Operations) == null && Row(Operations).ID == 1 && Parent(Milestone) == Outer &&
            Children(Operations).SequenceEqual(children),
            "moved the Operations group to the root with the ordered identities of its children", proof);
        proof.Add("accepted group move batch " + groupBatch);
        Check(Convert.ToInt32(Row(Outer).Duration) == 0 && Equals(Row(Outer).Milestone, true) &&
            Convert.ToInt32(Row(Outer).ActualWork) == 0 && !(Row(Outer).ActualStart is DateTime) &&
            Convert.ToInt32(Row(Operations).Work) == 480 && Convert.ToInt32(Row(Operations).ActualWork) == 120,
            "Project recalculated the former parent's zero-duration summary and kept the moved group's work and actual work", proof);
        CheckProtectedSchedule();
        Check(app.FileCloseEx(Save: Discard), "closed the saved MPP with the accepted group move", proof);
        Call(service, "DetachClosedDocument");
        Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            (string)Call(service, "Open") == "Unchanged" && Parent(Operations) == null &&
            Children(Operations).SequenceEqual(children),
            "reopened and verified the accepted group and its children", proof);
        Select(Operations);
        Check(Guid.TryParse((string)Call(service, "MoveSelectedTask", Outer, 0, ""), out _) &&
            Parent(Operations) == Outer && Children(Operations).SequenceEqual(children) &&
            Convert.ToInt32(Row(Outer).Work) == 480 && Convert.ToInt32(Row(Outer).ActualWork) == 120,
            "returned the same group under its original parent with its children intact", proof);
        Select(Milestone);
        Check(Guid.TryParse((string)Call(service, "MoveSelectedTask", Operations, 6, ""), out _) &&
            Parent(Milestone) == Operations && Row(Milestone).ID + 1 == Row(6).ID,
            "moved the same milestone back under Operations before the requested task", proof);
        CheckProtectedSchedule();
        Check(app.FileCloseEx(Save: Discard) &&
            app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
            Parent(Milestone) == Operations && Row(ManualDuration).ID + 1 == Row(Inspection).ID,
            "the checked order survived a native MPP reopen", proof);
    }
}
