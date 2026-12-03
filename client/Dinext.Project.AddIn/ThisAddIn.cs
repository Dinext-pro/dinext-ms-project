using System;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.Office.Tools;
using Microsoft.VisualStudio.Tools.Applications.Runtime;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    [StartupObject(0)]
    public sealed class ThisAddIn : AddInBase
    {
        private MSP.Application application;
        private ProjectEventTrace trace;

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

        private void StartTrace(object sender, EventArgs args)
        {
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
