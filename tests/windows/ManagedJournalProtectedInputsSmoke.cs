using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

internal static partial class ManagedJournalSmoke
{
    private static void CheckProtectedInputs(MSP.Application app, string path, object service,
        Dictionary<string, object> config, List<string> proof)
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
                bool checkSaveAs = false)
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
                Check(app.FileCloseEx(Save: Discard), operation + " closed the unverified in-memory changes", proof);
                Call(service, "DetachClosedDocument");
                Check(app.FileOpenEx(Name: path, NoAuto: true, DoNotLoadFromEnterprise: true) &&
                    (string)Call(service, "OpenOffline") == "Unchanged" &&
                    Equals(read(), before) && SavedContent() == checkpoint,
                    operation + " restored the checked value from the same saved MPP", proof);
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

            if (config.TryGetValue("ProbeLeveling", out var leveling) && Equals(leveling, true))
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
                Message(receiptUrl).Count > 0 && (string)Call(service, "States") == "Acknowledged",
                "only the authorized task changed on Dinext and received the expected receipt", proof);
        }
    }

    private static string ReadLookupEntry(MSP.Application app)
    {
        try { return app.CustomFieldValueListGetItem(LookupField, MSP.PjValueListItem.pjValueListValue, 1) ?? ""; }
        catch (COMException error) when (error.HResult == 0x044D || error.HResult == unchecked((int)0x800A044D))
        {
            return "";
        }
    }
}
