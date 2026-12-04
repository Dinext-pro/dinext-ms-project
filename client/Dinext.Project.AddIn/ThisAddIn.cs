using System;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.Office.Tools;
using Microsoft.VisualStudio.Tools.Applications.Runtime;
using Office = Microsoft.Office.Core;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    [StartupObject(0)]
    public sealed class ThisAddIn : AddInBase
    {
        private MSP.Application application;
        private ProjectEventTrace trace;
        private ManagedJournalAutomation journalProbe;
        private ProjectJournalRibbon ribbon;

        public ThisAddIn(Factory factory, IServiceProvider serviceProvider)
            : base(factory, serviceProvider, "AddIn", "ThisAddIn")
        {
        }

        protected override void Initialize()
        {
            base.Initialize();
            application = GetHostItem<MSP.Application>(typeof(MSP.Application), "Application");
        }

        protected override void FinishInitialization()
        {
            Startup += StartTrace;
            Shutdown += StopTrace;
            OnStartup();
        }

        protected override void InitializeDataBindings()
        {
        }

        protected override Office.IRibbonExtensibility CreateRibbonExtensibilityObject() => JournalRibbon();

        private ProjectJournalRibbon JournalRibbon() => ribbon ?? (ribbon = new ProjectJournalRibbon(() => application));

        protected override object RequestComAddInAutomationService()
        {
            if (journalProbe != null)
                return journalProbe;
            var configurationPath = Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_CONFIG");
            var token = Environment.GetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN");
            if (string.IsNullOrWhiteSpace(configurationPath))
                return base.RequestComAddInAutomationService();

            journalProbe = new ManagedJournalAutomation(application, JournalRibbon(), configurationPath, token);
            Environment.SetEnvironmentVariable("DINEXT_PROJECT_JOURNAL_PROBE_TOKEN", null);
            return journalProbe;
        }

        private void StartTrace(object sender, EventArgs args)
        {
            JournalRibbon().Start();
            var configurationPath = Environment.GetEnvironmentVariable("DINEXT_PROJECT_TRACE_CONFIG");
            if (string.IsNullOrEmpty(configurationPath))
                return;
            var configuration = new JavaScriptSerializer().Deserialize<TraceConfiguration>(
                File.ReadAllText(configurationPath));
            var scenario = new TraceScenario(configuration.PlanPath, configuration.TracePath,
                configuration.CaseId, configuration.BlockedValue, configuration.BlockedActions);
            trace = new ProjectEventTrace(application, scenario);
        }

        private void StopTrace(object sender, EventArgs args)
        {
            journalProbe?.Shutdown();
            journalProbe = null;
            ribbon?.Stop();
            trace?.Dispose();
            trace = null;
        }

        public sealed class TraceConfiguration
        {
            public string PlanPath { get; set; }
            public string TracePath { get; set; }
            public string CaseId { get; set; }
            public string BlockedValue { get; set; }
            public string[] BlockedActions { get; set; }
        }
    }
}
