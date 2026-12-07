using System;
using System.IO;
using System.Runtime.InteropServices;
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
        private readonly Func<MSP.Project, bool> matchesProject;
        private readonly Func<MSP.Project, string, int?, object, bool> cancelCommand;
        private readonly bool guardViews;
        private readonly bool exactDurationField;
        private readonly bool exactTaskMoveFields;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        private (string Path, MSP.PjViewScreen Screen)? allowedPrimaryView;

        public ProjectEventTrace(MSP.Application application, TraceScenario scenario,
            Func<MSP.Project, bool> matchesProject = null, Func<string, int?, object, bool> cancelCommand = null)
            : this(application, scenario, matchesProject ?? (project => scenario.MatchesPlan(Read(() => project.FullName))),
                (project, action, uid, value) => cancelCommand != null
                    ? cancelCommand(action, uid, value)
                    : scenario.ShouldCancel(scenario.PlanPath, action, value))
        {
        }

        public ProjectEventTrace(MSP.Application application, Func<MSP.Project, bool> matchesProject,
            Func<MSP.Project, string, int?, object, bool> cancelCommand, bool exactDurationField = false,
            bool exactTaskMoveFields = false)
            : this(application, null, matchesProject, cancelCommand, guardViews: true, exactDurationField: exactDurationField,
                exactTaskMoveFields: exactTaskMoveFields)
        {
        }

        private ProjectEventTrace(MSP.Application application, TraceScenario scenario,
            Func<MSP.Project, bool> matchesProject, Func<MSP.Project, string, int?, object, bool> cancelCommand,
            bool guardViews = false, bool exactDurationField = false, bool exactTaskMoveFields = false)
        {
            this.application = application;
            events = application;
            this.scenario = scenario;
            this.matchesProject = matchesProject;
            this.cancelCommand = cancelCommand;
            this.guardViews = guardViews;
            this.exactDurationField = exactDurationField;
            this.exactTaskMoveFields = exactTaskMoveFields;
            if (scenario != null)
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
            events.ProjectBeforeSaveBaseline += BeforeSaveBaseline;
            events.ProjectBeforeClearBaseline += BeforeClearBaseline;
            application.ProjectBeforeSave2 += BeforeSave;
            application.ProjectBeforeClose2 += BeforeClose;
            application.ProjectCalculate += OnCalculate;
            application.ProjectAfterSave += AfterSave;
            application.NewProject += OnProjectOpened;
            events.WindowActivate += OnWindowActivate;
            if (guardViews)
                events.WindowBeforeViewChange += BeforeViewChange;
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
            events.ProjectBeforeSaveBaseline -= BeforeSaveBaseline;
            events.ProjectBeforeClearBaseline -= BeforeClearBaseline;
            application.ProjectBeforeSave2 -= BeforeSave;
            application.ProjectBeforeClose2 -= BeforeClose;
            application.ProjectCalculate -= OnCalculate;
            application.ProjectAfterSave -= AfterSave;
            application.NewProject -= OnProjectOpened;
            events.WindowActivate -= OnWindowActivate;
            if (guardViews)
                events.WindowBeforeViewChange -= BeforeViewChange;
            Record("AddIn.Shutdown");
        }

        private MSP.Project SingleActivePlan()
        {
            return application.Projects.Count == 1 ? application.ActiveProject : null;
        }

        private MSP.Project TaskPlan(MSP.Task task, int uniqueId) =>
            Read(() => task.Parent) as MSP.Project ?? ScopedOwner(task, project => project.Tasks.get_UniqueID(uniqueId));

        private MSP.Project ResourcePlan(MSP.Resource resource, int uniqueId) =>
            Read(() => resource.Parent) as MSP.Project ?? ScopedOwner(resource, project => project.Resources.get_UniqueID(uniqueId));

        private MSP.Project AssignmentPlan(MSP.Assignment assignment, int uniqueId)
        {
            var task = Read(() => assignment.Task) as MSP.Task ?? Read(() => assignment.Parent) as MSP.Task;
            if (task == null)
                return null;

            return Read(() => task.Parent) as MSP.Project ?? ScopedOwner(assignment, project =>
                project.Tasks.get_UniqueID(task.UniqueID)?.Assignments.get_UniqueID(uniqueId));
        }

        private MSP.Project ScopedOwner(object entity, Func<MSP.Project, object> findByUid) => Read(() =>
        {
            foreach (MSP.Project project in application.Projects)
            {
                if (project != null && matchesProject(project) && SameComIdentity(entity, Read(() => findByUid(project))))
                    return project;
            }
            return null;
        });

        internal static bool SameComIdentity(object entity, object candidate)
        {
            if (entity == null || candidate == null)
                return false;
            if (ReferenceEquals(entity, candidate))
                return true;
            if (!Marshal.IsComObject(entity) || !Marshal.IsComObject(candidate))
                return false;

            var first = IntPtr.Zero;
            var second = IntPtr.Zero;
            try
            {
                first = Marshal.GetIUnknownForObject(entity);
                second = Marshal.GetIUnknownForObject(candidate);
                return first == second;
            }
            finally
            {
                if (second != IntPtr.Zero)
                    Marshal.Release(second);
                if (first != IntPtr.Zero)
                    Marshal.Release(first);
            }
        }

        private static T Read<T>(Func<T> read)
        {
            try { return read(); }
            catch (COMException) { return default; }
            catch (InvalidComObjectException) { return default; }
        }

        private void Before(MSP.Project project, string action, MSP.EventInfo info, int? field = null,
            int? uniqueId = null, object value = null)
        {
            if (project == null)
                return;
            if (!matchesProject(project))
                return;

            var cancellationBefore = info.Cancel;
            if (cancelCommand(project, action, uniqueId, value))
                info.Cancel = true;
            Record(action, field, uniqueId, cancellationBefore, info.Cancel);
        }

        private void BeforeTaskChange(MSP.Task task, MSP.PjField field, object value, MSP.EventInfo info)
        {
            var action = ManagedMppDocument.TaskFieldAction(field);
            if (exactDurationField && (field == MSP.PjField.pjTaskDuration || field == MSP.PjField.pjTaskDurationText))
                action = "Task.Duration";
            if (exactTaskMoveFields && (field == MSP.PjField.pjTaskOutlineLevel || field == MSP.PjField.pjTaskOutlineNumber ||
                field == MSP.PjField.pjTaskID || field == MSP.PjField.pjTaskWBS || field == MSP.PjField.pjTaskSummary))
                action = "Task.Outline";
            if (Read(() => task?.UniqueID) is int uniqueId)
                Before(TaskPlan(task, uniqueId), action, info, (int)field, uniqueId, value);
        }

        private void BeforeTaskNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Task.New", info);

        private void BeforeTaskDelete(MSP.Task task, MSP.EventInfo info)
        {
            if (Read(() => task?.UniqueID) is int uniqueId)
                Before(TaskPlan(task, uniqueId), "Task.Delete", info, uniqueId: uniqueId);
        }

        private void BeforeResourceChange(MSP.Resource resource, MSP.PjField field, object value, MSP.EventInfo info)
        {
            var action = field == MSP.PjField.pjResourceBaselineWork || field == MSP.PjField.pjResourceBaselineCost ||
                field == MSP.PjField.pjResourceBaselineBudgetWork || field == MSP.PjField.pjResourceBaselineBudgetCost
                ? "Resource.Baseline"
                : "Resource.Change";
            if (Read(() => resource?.UniqueID) is int uniqueId)
            {
                var project = ResourcePlan(resource, uniqueId);
                // Project emits a synthetic UID 0 resource during baseline changes.
                if (project == null && uniqueId == 0 && action == "Resource.Baseline")
                    project = Read(SingleActivePlan);
                Before(project, action, info, (int)field, uniqueId);
            }
        }

        private void BeforeResourceNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Resource.New", info);

        private void BeforeResourceDelete(MSP.Resource resource, MSP.EventInfo info)
        {
            if (Read(() => resource?.UniqueID) is int uniqueId)
                Before(ResourcePlan(resource, uniqueId), "Resource.Delete", info, uniqueId: uniqueId);
        }

        private void BeforeAssignmentChange(MSP.Assignment assignment, MSP.PjAssignmentField field, object value,
            MSP.EventInfo info)
        {
            if (Read(() => assignment?.UniqueID) is int uniqueId)
                Before(AssignmentPlan(assignment, uniqueId), "Assignment.Change", info, (int)field, uniqueId, field);
        }

        private void BeforeAssignmentNew(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Assignment.New", info);

        private void BeforeAssignmentDelete(MSP.Assignment assignment, MSP.EventInfo info)
        {
            if (Read(() => assignment?.UniqueID) is int uniqueId)
                Before(AssignmentPlan(assignment, uniqueId), "Assignment.Delete", info, uniqueId: uniqueId);
        }

        private void BeforeSaveBaseline(MSP.Project project, bool interim, MSP.PjBaselines baseline,
            MSP.PjSaveBaselineFrom copy, MSP.PjSaveBaselineTo into, bool allTasks, bool rollupToSummaryTasks,
            bool rollupFromSubtasks, MSP.EventInfo info) =>
            Before(project, "Project.Baseline.Save", info, (int)baseline);

        private void BeforeClearBaseline(MSP.Project project, bool interim, MSP.PjBaselines baseline,
            MSP.PjSaveBaselineTo from, bool allTasks, MSP.EventInfo info) =>
            Before(project, "Project.Baseline.Clear", info, (int)baseline);

        private void BeforeSave(MSP.Project project, bool saveAs, MSP.EventInfo info) =>
            Before(project, saveAs ? "Project.SaveAs" : "Project.Save", info);

        private void BeforeClose(MSP.Project project, MSP.EventInfo info) =>
            Before(project, "Project.Close", info);

        internal void ApplyPrimaryView(MSP.PjViewScreen screen)
        {
            var view = screen switch
            {
                MSP.PjViewScreen.pjGantt => MSP.PjViewType.pjViewGantt,
                MSP.PjViewScreen.pjTaskSheet => MSP.PjViewType.pjViewTaskSheet,
                _ => throw new ArgumentOutOfRangeException(nameof(screen)),
            };
            if (allowedPrimaryView.HasValue)
                throw new InvalidOperationException("Дождитесь смены представления.");
            var path = application.ActiveProject?.FullName;
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Откройте проект в Microsoft Project.");

            allowedPrimaryView = (path, screen);
            try
            {
                application.ViewApplyEx(SinglePane: true, ApplyTo: 0, BuiltInView: view);
            }
            finally
            {
                allowedPrimaryView = null;
            }

            if (!string.Equals(application.ActiveProject?.FullName, path, StringComparison.OrdinalIgnoreCase) ||
                !ProjectJournalView.IsSinglePane(application.ActiveWindow, screen))
                throw new InvalidOperationException("Не удалось открыть выбранное представление в одной панели.");
        }

        private void BeforeViewChange(MSP.Window window, MSP.View priorView, MSP.View nextView,
            bool projectHasViewWindow, MSP.EventInfo info)
        {
            // With no prior project view, Project may be opening or activating a window.
            if (window == null || priorView == null || nextView == null)
                return;
            var project = Read(() => ViewProject(window));
            if (project == null || !Read(() => matchesProject(project)))
                return;

            // Project can report the same view for a primary view change and a new lower pane.
            var allowed = allowedPrimaryView;
            if (allowed.HasValue && Read(() => string.Equals(project.FullName, allowed.Value.Path,
                    StringComparison.OrdinalIgnoreCase) && ProjectJournalView.IsSupported(nextView, allowed.Value.Screen)))
                return;

            info.Cancel = true;
            Read(() => application.StatusBar = "Выберите «Диаграмма Ганта» или «Лист задач» на вкладке Dinext.");
        }

        private static MSP.Project ViewProject(MSP.Window window)
        {
            // Project 2019 supplies a separate COM wrapper for the event window.
            return window.Parent switch
            {
                MSP.Project owner => owner,
                MSP.Windows2 windows => windows.Parent as MSP.Project,
                MSP.Windows windows => windows.Parent as MSP.Project,
                _ => null,
            };
        }

        private void AfterSave() => RecordForPlan(SingleActivePlan(), "Project.AfterSave");

        private void OnCalculate(MSP.Project project) => RecordForPlan(project, "Project.Calculate");

        private void OnProjectOpened(MSP.Project project) => RecordForPlan(project, "Project.NewOrOpen");

        private void OnWindowActivate(MSP.Window window) => RecordForPlan(SingleActivePlan(), "Project.Activate");

        private void RecordForPlan(MSP.Project project, string action)
        {
            if (scenario != null && project != null && matchesProject(project))
                Record(action);
        }

        private void Record(string action, int? field = null, int? uniqueId = null,
            bool? cancellationBefore = null, bool? cancellationAfter = null)
        {
            if (scenario == null)
                return;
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
