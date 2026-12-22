using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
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
        private MSP.Application guardedApplication;
        private Timer cleanup;
        private Timer nativeSave;
        private MSP.Project pendingSave;
        private bool savingNativeDraft;
        private MSP.Application Application => getApplication();

        internal ProjectJournalRibbon(Func<MSP.Application> getApplication) => this.getApplication = getApplication;

        public string GetCustomUI(string ribbonId) =>
            @"<customUI xmlns=""http://schemas.microsoft.com/office/2009/07/customui"">
                <ribbon><tabs><tab id=""dinextTab"" label=""Dinext"">
                  <group id=""dinextJournalGroup"" label=""Обмен с Dinext"">
                    <button id=""dinextLink"" label=""Привязать MPP"" onAction=""LinkPlan""/>
                    <button id=""dinextJournal"" label=""Журнал правок"" onAction=""ShowJournal""/>
                  </group>
                </tab></tabs></ribbon>
              </customUI>";

        internal void Start()
        {
            if (guardedApplication != null)
                return;
            cleanup = new Timer { Interval = 1000 };
            cleanup.Tick += RemoveClosed;
            nativeSave = new Timer { Interval = 1 };
            nativeSave.Tick += SaveNativeDraft;
            guardedApplication = Application;
            guardedApplication.ProjectBeforeSave2 += BeforeNativeSave;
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

        internal void ApplyPrimaryView(MSP.PjViewScreen screen) => ProjectJournalView.ApplyPrimaryView(Application, screen);

        internal ProjectJournalHost GetHost(ProjectJournalFiles files)
        {
            Start();
            files.RequireOriginalPath();
            RemoveClosed(null, EventArgs.Empty);
            if (!files.HasConnection)
                throw new InvalidOperationException("Привяжите этот MPP через вкладку Dinext.");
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
            if (guardedApplication != null)
                guardedApplication.ProjectBeforeSave2 -= BeforeNativeSave;
            guardedApplication = null;
            nativeSave?.Dispose();
            nativeSave = null;
            pendingSave = null;
            cleanup?.Dispose();
            cleanup = null;
            foreach (var path in open.Keys.ToArray())
                ReleaseHost(path);
        }

        private static bool IsLinked(MSP.Project project)
        {
            var path = project?.FullName;
            return ProjectJournalFiles.IsMppPath(path) && new ProjectJournalFiles(path).HasConnection;
        }

        private void BeforeNativeSave(MSP.Project project, bool saveAs, MSP.EventInfo info)
        {
            try
            {
                if (info.Cancel || !IsLinked(project))
                    return;
                if (!saveAs && open.TryGetValue(project.FullName, out var host) && host.Contains(project) &&
                    !host.CancelCommand("Project.Save", null, null))
                    return;

                info.Cancel = true;
                if (saveAs)
                    Application.StatusBar = "Рабочий MPP Dinext сохраняется по адресу привязки.";
                else if (!savingNativeDraft && ProjectEventTrace.SameComIdentity(project, Application.ActiveProject))
                {
                    // SaveCheckpoint invokes FileSave. Defer validation until this event has returned.
                    pendingSave = project;
                    nativeSave.Start();
                }
            }
            catch (Exception error)
            {
                info.Cancel = true;
                System.Diagnostics.Trace.TraceWarning("Dinext could not verify the managed MPP save: {0}", error.HResult);
            }
        }

        private void SaveNativeDraft(object sender, EventArgs args)
        {
            nativeSave.Stop();
            var project = pendingSave;
            pendingSave = null;
            if (!ProjectEventTrace.SameComIdentity(project, Application.ActiveProject))
                return;

            savingNativeDraft = true;
            try
            {
                var host = GetHost(new ProjectJournalFiles(project.FullName));
                host.Save();
                Application.StatusBar = host.HasPendingNativeChange
                    ? "Правка сохранена в журнале Dinext. Отправьте её из журнала."
                    : "MPP сохранён. Проверенные правки доступны в журнале Dinext.";
            }
            catch (Exception error)
            {
                Application.StatusBar = ProjectJournalWindow.Explain(error);
            }
            finally { savingNativeDraft = false; }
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
