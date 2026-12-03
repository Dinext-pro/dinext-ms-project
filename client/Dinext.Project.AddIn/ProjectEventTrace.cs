using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectEventTrace : IDisposable
    {
        private readonly MSP.Application application;
        private readonly MSP._EProjectApp2_Event events;
        private readonly TraceScenario scenario;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();

        public ProjectEventTrace(MSP.Application application, TraceScenario scenario)
        {
            this.application = application;
            events = application;
            this.scenario = scenario;
            Directory.CreateDirectory(Path.GetDirectoryName(scenario.TracePath));
            Record("AddIn.Startup");
            application.ProjectBeforeTaskChange2 += BeforeTaskChange;
            application.ProjectBeforeTaskNew2 += BeforeTaskNew;
            application.ProjectBeforeTaskDelete2 += BeforeTaskDelete;
            application.ProjectBeforeResourceChange2 += BeforeResourceChange;
            application.ProjectBeforeResourceNew2 += BeforeResourceNew;
            application.ProjectBeforeResourceDelete2 += BeforeResourceDelete;
            application.ProjectBeforeAssignmentChange2 += BeforeAssignmentChange;
            application.ProjectBeforeAssignmentNew2 += BeforeAssignmentNew;
            application.ProjectBeforeAssignmentDelete2 += BeforeAssignmentDelete;
            application.ProjectBeforeSave2 += BeforeSave;
            application.ProjectBeforeClose2 += BeforeClose;
            application.ProjectCalculate += OnCalculate;
            application.ProjectAfterSave += AfterSave;
            application.NewProject += OnProjectOpened;
            events.WindowActivate += OnWindowActivate;
        }

        public void Dispose()
        {
            application.ProjectBeforeTaskChange2 -= BeforeTaskChange;
            application.ProjectBeforeTaskNew2 -= BeforeTaskNew;
            application.ProjectBeforeTaskDelete2 -= BeforeTaskDelete;
            application.ProjectBeforeResourceChange2 -= BeforeResourceChange;
            application.ProjectBeforeResourceNew2 -= BeforeResourceNew;
            application.ProjectBeforeResourceDelete2 -= BeforeResourceDelete;
            application.ProjectBeforeAssignmentChange2 -= BeforeAssignmentChange;
            application.ProjectBeforeAssignmentNew2 -= BeforeAssignmentNew;
            application.ProjectBeforeAssignmentDelete2 -= BeforeAssignmentDelete;
            application.ProjectBeforeSave2 -= BeforeSave;
            application.ProjectBeforeClose2 -= BeforeClose;
            application.ProjectCalculate -= OnCalculate;
            application.ProjectAfterSave -= AfterSave;
            application.NewProject -= OnProjectOpened;
            events.WindowActivate -= OnWindowActivate;
            Record("AddIn.Shutdown");
        }

        private MSP.Project SingleActivePlan()
        {
            return application.Projects.Count == 1 ? application.ActiveProject : null;
        }

        private void Before(MSP.Project project, string action, MSP.EventInfo info, int? field = null,
            int? uniqueId = null, object value = null)
        {
            if (project == null)
                return;
            var path = project.FullName;
            if (!scenario.MatchesPlan(path))
                return;

            var cancellationBefore = info.Cancel;
            if (scenario.ShouldCancel(path, action, value))
                info.Cancel = true;
            Record(action, field, uniqueId, cancellationBefore, info.Cancel);
        }

        private void BeforeTaskChange(MSP.Task task, MSP.PjField field, object value, MSP.EventInfo info)
        {
            var action = field == MSP.PjField.pjTaskName ? "Task.Name"
                : field == MSP.PjField.pjTaskText8 ? "Task.Text8" : "Task.Change";
            Before(SingleActivePlan(), action, info, (int)field, task.UniqueID, value);
        }

        private void BeforeTaskNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Task.New", info);

        private void BeforeTaskDelete(MSP.Task task, MSP.EventInfo info) =>
            Before(SingleActivePlan(), "Task.Delete", info, uniqueId: task.UniqueID);

        private void BeforeResourceChange(MSP.Resource resource, MSP.PjField field, object value, MSP.EventInfo info)
        {
            var action = field == MSP.PjField.pjResourceBaselineWork || field == MSP.PjField.pjResourceBaselineCost ||
                field == MSP.PjField.pjResourceBaselineBudgetWork || field == MSP.PjField.pjResourceBaselineBudgetCost
                ? "Resource.Baseline"
                : "Resource.Change";
            Before(SingleActivePlan(), action, info, (int)field, resource.UniqueID);
        }

        private void BeforeResourceNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Resource.New", info);

        private void BeforeResourceDelete(MSP.Resource resource, MSP.EventInfo info) =>
            Before(SingleActivePlan(), "Resource.Delete", info, uniqueId: resource.UniqueID);

        private void BeforeAssignmentChange(MSP.Assignment assignment, MSP.PjAssignmentField field, object value,
            MSP.EventInfo info) =>
            Before(SingleActivePlan(), "Assignment.Change", info, (int)field, assignment.UniqueID);

        private void BeforeAssignmentNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Assignment.New", info);

        private void BeforeAssignmentDelete(MSP.Assignment assignment, MSP.EventInfo info) =>
            Before(SingleActivePlan(), "Assignment.Delete", info, uniqueId: assignment.UniqueID);

        private void BeforeSave(MSP.Project project, bool saveAs, MSP.EventInfo info) =>
            Before(project, saveAs ? "Project.SaveAs" : "Project.Save", info);

        private void BeforeClose(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Project.Close", info);

        private void AfterSave() => RecordForPlan(SingleActivePlan(), "Project.AfterSave");

        private void OnCalculate(MSP.Project project) => RecordForPlan(project, "Project.Calculate");

        private void OnProjectOpened(MSP.Project project) => RecordForPlan(project, "Project.NewOrOpen");

        private void OnWindowActivate(MSP.Window window) => RecordForPlan(SingleActivePlan(), "Project.Activate");

        private void RecordForPlan(MSP.Project project, string action)
        {
            if (project != null && scenario.MatchesPlan(project.FullName))
                Record(action);
        }

        private void Record(string action, int? field = null, int? uniqueId = null,
            bool? cancellationBefore = null, bool? cancellationAfter = null)
        {
            var entry = serializer.Serialize(new
            {
                scenario.CaseId,
                TimeUtc = DateTimeOffset.UtcNow.ToString("O"),
                Action = action,
                Field = field,
                UniqueId = uniqueId,
                CancelBefore = cancellationBefore,
                CancelAfter = cancellationAfter,
            });
            File.AppendAllText(scenario.TracePath, entry + "\n", new UTF8Encoding(false));
        }
    }
}
