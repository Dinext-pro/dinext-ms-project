using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Dinext.Project.Protocol;
using Office = Microsoft.Office.Core;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ProjectJournalRibbon : Office.IRibbonExtensibility
    {
        private readonly Func<MSP.Application> getApplication;
        private readonly Dictionary<string, ProjectJournalHost> open = new Dictionary<string, ProjectJournalHost>(StringComparer.OrdinalIgnoreCase);
        private ProjectEventTrace guard;
        private Timer cleanup;
        private Timer historyAfterClose;
        private MSP._EProjectApp2_Event projectEvents;
        private Office.IRibbonUI ribbon;
        private MSP.Application Application => getApplication();

        internal ProjectJournalRibbon(Func<MSP.Application> getApplication) => this.getApplication = getApplication;

        public string GetCustomUI(string ribbonId) =>
            @"<customUI xmlns=""http://schemas.microsoft.com/office/2009/07/customui"" onLoad=""LoadRibbon"">
                <commands>
                  <command idMso=""Undo"" getEnabled=""CanUseNativeHistory""/>
                  <command idMso=""Redo"" getEnabled=""CanUseNativeHistory""/>
                  <command idMso=""TaskSplit"" onAction=""CheckSplitCommand""/>
                  <command idMso=""BaselineSave"" onAction=""CheckBaselineCommand""/>
                  <command idMso=""BaselineClear"" onAction=""CheckBaselineCommand""/>
                  <command idMso=""ProjectInformationDialog"" onAction=""CheckProjectInformationCommand""/>
                  <command idMso=""Organizer"" onAction=""CheckOrganizerCommand""/>
                  <command idMso=""ChangeWorkingTime"" onAction=""CheckCalendarAndFieldsCommand""/>
                  <command idMso=""CustomFieldDialog"" onAction=""CheckCalendarAndFieldsCommand""/>
                  <command idMso=""SubprojectInsert"" onAction=""CheckSubprojectCommand""/>
                  <command idMso=""ResourcesShare"" onAction=""CheckResourcePoolCommand""/>
                  <command idMso=""ResourcePoolRefresh"" onAction=""CheckResourcePoolCommand""/>
                  <command idMso=""ResourcePoolUpdate"" onAction=""CheckResourcePoolCommand""/>
                  <command idMso=""SortByDialog"" onAction=""CheckTaskSortCommand""/>
                  <command idMso=""LevelSelection"" onAction=""CheckLevelingCommand""/>
                  <command idMso=""LevelResource"" onAction=""CheckLevelingCommand""/>
                  <command idMso=""LevelNow"" onAction=""CheckLevelingCommand""/>
                  <command idMso=""LevelingOptions"" onAction=""CheckLevelingCommand""/>
                  <command idMso=""LevelingClear"" onAction=""CheckLevelingCommand""/>
                </commands>
                <ribbon><tabs><tab id=""dinextTab"" label=""Dinext"">
                  <group id=""dinextJournalGroup"" label=""Обмен с Dinext"">
                    <button id=""dinextLink"" label=""Привязать MPP"" onAction=""LinkPlan""/>
                    <button id=""dinextJournal"" label=""Журнал правок"" onAction=""ShowJournal""/>
                    <button id=""dinextCreateTask"" label=""Создать задачу"" onAction=""CreateTask""/>
                    <button id=""dinextMoveTask"" label=""Перенести выбранную задачу"" onAction=""MoveSelectedTask""/>
                    <button id=""dinextDeleteTask"" label=""Удалить выбранную задачу"" onAction=""DeleteSelectedTask""/>
                    <button id=""dinextAssignResource"" label=""Назначить ресурс"" onAction=""AssignResource""/>
                    <button id=""dinextDuration"" label=""Изменить длительность"" onAction=""ChangeDuration""/>
                  </group>
                  <group id=""dinextViews"" label=""Представления"">
                    <button id=""dinextGantt"" label=""Диаграмма Ганта"" onAction=""ShowGantt""/>
                    <button id=""dinextTaskSheet"" label=""Лист задач"" onAction=""ShowTaskSheet""/>
                  </group>
                </tab></tabs></ribbon>
              </customUI>";

        public void LoadRibbon(Office.IRibbonUI ribbon) => this.ribbon = ribbon;

        public bool CanUseNativeHistory(Office.IRibbonControl control)
        {
            // Project's native history can apply to a plan other than the active one.
            try { return !HasLinkedPlan(Application); }
            catch (COMException) { return false; }
        }

        public void CheckSplitCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Разделение задачи в связанном с Dinext MPP недоступно.");

        public void CheckBaselineCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Установка и очистка базового плана недоступны в связанном с Dinext MPP.");

        public void CheckProjectInformationCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Изменение параметров расписания в связанном с Dinext MPP недоступно.");

        public void CheckOrganizerCommand(Office.IRibbonControl control, ref bool cancelDefault)
        {
            var application = Application;
            // Organizer can select any open plan, including one that is not active.
            cancelDefault = HasLinkedPlan(application);
            if (cancelDefault)
                application.StatusBar = "Чтобы открыть Организатор, закройте связанные с Dinext планы.";
        }

        public void CheckCalendarAndFieldsCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Изменение календарей и настраиваемых полей в связанном с Dinext MPP недоступно.");

        public void CheckSubprojectCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Вставка подпроекта в связанном с Dinext MPP недоступна.");

        public void CheckResourcePoolCommand(Office.IRibbonControl control, ref bool cancelDefault)
        {
            var application = Application;
            // A sharer can change a pool in another open plan.
            cancelDefault = HasLinkedPlan(application);
            if (cancelDefault)
                application.StatusBar = "Чтобы изменить общий пул ресурсов, закройте связанные с Dinext планы.";
        }

        public void CheckTaskSortCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Сортировка с перенумерацией задач недоступна в связанном с Dinext MPP.");

        public void CheckLevelingCommand(Office.IRibbonControl control, ref bool cancelDefault) =>
            CancelLinkedCommand(ref cancelDefault, "Выравнивание ресурсов для связанного с Dinext MPP недоступно.");

        private void CancelLinkedCommand(ref bool cancelDefault, string message)
        {
            var application = Application;
            cancelDefault = IsLinked(application.ActiveProject);
            if (cancelDefault)
                application.StatusBar = message;
        }

        internal void Start()
        {
            if (guard != null)
                return;
            var application = Application;
            guard = new ProjectEventTrace(application, IsLinked, Cancel);
            cleanup = new Timer { Interval = 1000 };
            cleanup.Tick += RemoveClosed;
            historyAfterClose = new Timer { Interval = 100 };
            historyAfterClose.Tick += RefreshHistoryAfterClose;
            projectEvents = application;
            projectEvents.NewProject += RefreshHistoryForProject;
            projectEvents.WindowActivate += RefreshHistoryForWindow;
            projectEvents.ProjectBeforeClose2 += ScheduleHistoryRefresh;
        }

        private void RefreshHistoryForProject(MSP.Project project) => RefreshNativeHistory();

        private void RefreshHistoryForWindow(MSP.Window window) => RefreshNativeHistory();

        private void ScheduleHistoryRefresh(MSP.Project project, MSP.EventInfo info)
        {
            if (IsLinked(project))
                historyAfterClose.Start();
        }

        private void RefreshHistoryAfterClose(object sender, EventArgs args)
        {
            historyAfterClose.Stop();
            RefreshNativeHistory();
        }

        private void RefreshNativeHistory()
        {
            try
            {
                ribbon?.InvalidateControlMso("Undo");
                ribbon?.InvalidateControlMso("Redo");
            }
            catch (COMException error)
            {
                System.Diagnostics.Trace.TraceWarning("Project did not refresh its Undo and Redo controls: {0}", error.ErrorCode);
            }
        }

        public void LinkPlan(Office.IRibbonControl control) => Run(() =>
        {
            var current = Application.ActiveProject;
            var files = new ProjectJournalFiles(current?.FullName);
            files.RequireOriginalPath();
            var previous = files.HasConnection ? files.Load() : null;
            if (current.ReadOnly || (previous != null && !current.Saved && !files.MayRetryInitialBinding(previous)))
                throw new InvalidOperationException("Сохраните MPP перед привязкой и откройте его для записи.");
            using var form = new ProjectJournalSetup(previous);
            if (form.ShowDialog() != DialogResult.OK)
                return;
            ProjectJournalView.RequireSupportedLayout(current);
            if (previous == null)
                files.Save(ProjectJournalConnection.BindExport(current, files.PlanPath, form.SiteAddress,
                    form.Tokens, form.Account), replace: false);
            else
            {
                previous.RequireAccount(form.Account);
                if (files.MayRetryInitialBinding(previous) &&
                    open.TryGetValue(files.PlanPath, out var provisional) && !provisional.CanEdit)
                    ReleaseHost(files.PlanPath);
                if (!files.TryRetryInitialBinding(current, previous, form.Tokens, form.Account))
                {
                    if (!current.Saved)
                        throw new InvalidOperationException("Сохраните MPP перед повторным входом в Dinext.");
                    previous.OAuth = form.Tokens;
                    using var server = new ProjectJournalServer(previous);
                    server.GetSnapshot(previous);
                    files.Save(previous, replace: true);
                }
                ReleaseHost(files.PlanPath);
            }
            RefreshNativeHistory();
            GetHost(files).Open(offline: false);
            MessageBox.Show("Журнал привязан к этому MPP.", "Dinext", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });

        public void ShowJournal(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var host = GetHost(files);
            using var window = new ProjectJournalWindow(host);
            window.ShowDialog();
        });

        public void CreateTask(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var host = GetHost(files);
            using var form = new ProjectJournalTaskCreationWindow();
            if (form.ShowDialog() == DialogResult.OK && host.CreateTask(form.TaskTitle) != null)
                Application.StatusBar = "Задача создана в рабочем MPP и Dinext.";
        });

        public void MoveSelectedTask(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var host = GetHost(files);
            var receipt = host.MoveSelectedTask((title, targets) =>
            {
                using var window = new ProjectJournalTaskMoveWindow(title, targets);
                return window.ShowDialog() == DialogResult.OK ? window.Selection : null;
            });
            if (receipt != null)
                Application.StatusBar = "Задача перенесена в рабочем MPP и Dinext.";
            else if (host.PendingTaskMove != null)
                Application.StatusBar = "Перенос сохранён в журнале для отправки.";
        });

        public void DeleteSelectedTask(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var receipt = GetHost(files).DeleteSelectedTask(title => MessageBox.Show(
                $"Удалить задачу «{title}» из рабочего MPP и Dinext?", "Dinext",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes);
            if (receipt != null)
                Application.StatusBar = "Задача удалена из рабочего MPP и Dinext.";
        });

        public void ChangeDuration(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var host = GetHost(files);
            var receipt = host.ChangeSelectedDuration((title, minutes) =>
            {
                using var window = new ProjectJournalDurationWindow(title, minutes);
                return window.ShowDialog() == DialogResult.OK ? (int?)window.Minutes : null;
            });
            if (receipt != null)
                Application.StatusBar = "Длительность и рассчитанные даты сохранены в MPP и Dinext.";
            else if (host.PendingDuration != null)
                Application.StatusBar = "Изменение длительности сохранено для отправки.";
        });

        public void AssignResource(Office.IRibbonControl control) => Run(() =>
        {
            var files = new ProjectJournalFiles(Application.ActiveProject?.FullName);
            var host = GetHost(files);
            var receipt = host.AssignSelectedTask((title, options) =>
            {
                using var window = new ProjectJournalAssignmentWindow(title, options);
                return window.ShowDialog() == DialogResult.OK ? window.Selection : null;
            });
            if (receipt == null)
            {
                if (host.PendingAssignment?.QueuedOffline == true)
                    Application.StatusBar = "Назначение сохранено в очереди Dinext.";
                return;
            }
            Application.StatusBar = "Назначение сохранено в рабочем MPP и Dinext.";
            try
            {
                host.CheckAssignmentCapacities((_, capacity) => ProjectJournalAssignmentWindow.ShowExcess(capacity));
            }
            catch (Exception error) when (error is ExchangeException || error is HttpRequestException || error is TaskCanceledException)
            {
                MessageBox.Show("Назначение сохранено. Проверка дневного фонда сейчас недоступна.\n" +
                    ProjectJournalWindow.Explain(error), "Dinext", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        });

        public void ShowGantt(Office.IRibbonControl control) =>
            Run(() => ApplyPrimaryView(MSP.PjViewScreen.pjGantt));

        public void ShowTaskSheet(Office.IRibbonControl control) =>
            Run(() => ApplyPrimaryView(MSP.PjViewScreen.pjTaskSheet));

        internal void ApplyPrimaryView(MSP.PjViewScreen screen)
        {
            Start();
            guard.ApplyPrimaryView(screen);
        }

        internal ProjectJournalHost GetHost(ProjectJournalFiles files)
        {
            Start();
            files.RequireOriginalPath();
            RemoveClosed(null, EventArgs.Empty);
            if (!files.HasConnection)
                throw new InvalidOperationException("Привяжите этот MPP через вкладку Dinext.");
            ProjectJournalView.RequireSupportedLayout(Application.ActiveProject);
            if (!open.TryGetValue(files.PlanPath, out var host))
            {
                host = new ProjectJournalHost(Application, files.Load(), files);
                open.Add(files.PlanPath, host);
            }
            cleanup.Start();
            return host;
        }

        internal void ReleaseHost(string path)
        {
            if (!open.TryGetValue(path, out var host))
                return;
            open.Remove(path);
            host.Dispose();
            if (open.Count == 0)
                cleanup?.Stop();
        }

        private void RemoveClosed(object sender, EventArgs args)
        {
            try
            {
                foreach (var entry in open.ToArray())
                    if (!entry.Value.OwnsOpenProject && !string.Equals(Application.ActiveProject?.FullName,
                            entry.Key, StringComparison.OrdinalIgnoreCase))
                        ReleaseHost(entry.Key);
            }
            catch (COMException)
            {
                // Project may be between windows during a modal transition.
            }
        }

        internal void Stop()
        {
            if (projectEvents != null)
            {
                projectEvents.NewProject -= RefreshHistoryForProject;
                projectEvents.WindowActivate -= RefreshHistoryForWindow;
                projectEvents.ProjectBeforeClose2 -= ScheduleHistoryRefresh;
                projectEvents = null;
            }
            historyAfterClose?.Dispose();
            historyAfterClose = null;
            ribbon = null;
            cleanup?.Dispose();
            cleanup = null;
            foreach (var path in open.Keys.ToArray())
                ReleaseHost(path);
            guard?.Dispose();
            guard = null;
        }

        private static bool HasLinkedPlan(MSP.Application application) => application.Projects.Cast<MSP.Project>().Any(IsLinked);

        private static bool IsLinked(MSP.Project project)
        {
            var path = project?.FullName;
            return ProjectJournalFiles.IsMppPath(path) && new ProjectJournalFiles(path).HasConnection;
        }

        private bool Cancel(MSP.Project project, string action, int? uid, object value)
        {
            if (action == "Project.Close")
                return false;
            return !open.TryGetValue(project.FullName, out var host) || !host.Contains(project) ||
                host.CancelCommand(action, uid, value);
        }

        private static void Run(Action action)
        {
            try { action(); }
            catch (Exception error)
            {
                MessageBox.Show(ProjectJournalWindow.Explain(error), "Dinext", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
