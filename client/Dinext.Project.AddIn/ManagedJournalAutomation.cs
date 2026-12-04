using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    // Exposed by VSTO only for an explicitly configured localhost acceptance run.
    // It exercises the in-Project document and journal without enabling the strict production profile.
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class ManagedJournalAutomation : StandardOleMarshalObject
    {
        private static readonly Uri LocalSite = new Uri("http://127.0.0.1:8000/");
        private readonly MSP.Application application;
        private readonly ProbeConfiguration configuration;
        private readonly TraceScenario scenario;
        private readonly HttpClient http;
        private readonly ExchangeClient client;
        private readonly Guid planId;
        private readonly IReadOnlyDictionary<int, string> taskIds;
        private ManagedMppDocument document;
        private ScopedJournal journal;
        private FileStream ownership;
        private ManagedTitleWorkflow workflow;
        private ManagedTitleDocumentSession session;

        internal ManagedJournalAutomation(MSP.Application application, string configurationPath, string token)
        {
            this.application = application;
            var path = Path.GetFullPath(configurationPath);
            configuration = new JavaScriptSerializer().Deserialize<ProbeConfiguration>(File.ReadAllText(path));
            planId = Guid.ParseExact(configuration.PlanId, "D");
            var directory = Path.GetDirectoryName(path);
            scenario = new TraceScenario(Path.Combine(directory, "journal-probe.mpp"),
                Path.Combine(directory, "journal-vsto.jsonl"), "journal-2019", null, null);
            if (string.IsNullOrWhiteSpace(token) || configuration.TaskIds == null ||
                configuration.TaskIds.Any(entry => string.IsNullOrWhiteSpace(entry.Value)) ||
                string.IsNullOrWhiteSpace(configuration.ProjectId) || string.IsNullOrWhiteSpace(configuration.UserId) ||
                string.IsNullOrWhiteSpace(configuration.SiteId) || string.IsNullOrWhiteSpace(configuration.ProfileId))
                throw new InvalidDataException("The localhost journal probe configuration is incomplete.");
            taskIds = configuration.TaskIds.ToDictionary(entry => int.Parse(entry.Key, NumberStyles.None,
                CultureInfo.InvariantCulture), entry => entry.Value);
            if (taskIds.Count == 0 || taskIds.Keys.Any(uid => uid <= 0))
                throw new InvalidDataException("The localhost journal probe task mapping is invalid.");
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(45) };
            http.DefaultRequestHeaders.Host = "localhost:8000";
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
            client = new ExchangeClient(http, LocalSite);
        }

        public string Open()
        {
            if (session != null)
                throw new InvalidOperationException("The journal probe is already open.");
            var snapshot = GetSnapshot();
            try
            {
                ownership = new FileStream(Path.ChangeExtension(scenario.PlanPath, ".lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var scope = ManagedTitleWorkflow.ScopeFor(snapshot);
                document = new ManagedMppDocument(application, scenario, scope, taskIds);
                VstoSqlite.Initialize();
                try
                {
                    journal = new ScopedJournal(Path.ChangeExtension(scenario.PlanPath, ".sqlite"), scope);
                }
                catch (TypeInitializationException error)
                {
                    throw new InvalidOperationException("SQLite failed to initialize: " + error.GetBaseException().Message, error);
                }
                var clock = new VerifiedServerClock();
                clock.SetServerTime(snapshot.ServerTime);
                workflow = new ManagedTitleWorkflow(journal, snapshot, clock);
                var persisted = document.ReadCheckpoint();
                if (persisted == null)
                {
                    if (journal.IsInitialized)
                        throw new InvalidDataException("The saved checkpoint of the journal is missing.");
                    var initial = document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    persisted = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), initial.Fingerprint));
                }
                else if (!journal.IsInitialized)
                {
                    // A retry can recover a first bind interrupted after saving the MPP.
                    var initial = document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    if (initial.Fingerprint != persisted.Fingerprint)
                        throw new InvalidDataException("The saved checkpoint does not match the initial draft.");
                }
                session = new ManagedTitleDocumentSession(journal, workflow, document, persisted);
                workflow.AcceptSnapshot();
                return session.Recovery.ToString();
            }
            catch
            {
                CloseSession();
                throw;
            }
        }

        public void Rename(int uniqueId, string title)
        {
            var current = RequireSession();
            if (!taskIds.TryGetValue(uniqueId, out var taskId))
                throw new ArgumentOutOfRangeException(nameof(uniqueId));
            current.Rename(taskId, title);
        }

        public string Save() => RequireSession().Save().Id.ToString("D");

        public void SimulateInterruptedSave()
        {
            var current = RequireSession();
            document.InterruptAfterSave = true;
            try { current.Save(); }
            finally { document.InterruptAfterSave = false; }
        }

        public string States() => string.Join(",", RequireJournal().ReadEdits().Select(edit => edit.State.ToString()));

        public string Freeze()
        {
            VerifySavedDocument();
            var saved = journal.ReadEdits().Where(edit => edit.State == EditState.Saved)
                .Select(edit => edit.Change.OpId).ToArray();
            if (saved.Length == 0)
                throw new InvalidOperationException("There are no saved title changes to send.");
            return workflow.FreezeSaved(Guid.NewGuid(), saved).BatchId.ToString("D");
        }

        public string Deliver()
        {
            VerifySavedDocument();
            var outbox = workflow.CreateOutbox(client);
            var delivery = Task.Run(() => outbox.SendAsync()).GetAwaiter().GetResult();
            return string.IsNullOrEmpty(delivery.Code) ? delivery.Status.ToString() : $"{delivery.Status}/{delivery.Code}";
        }

        public void Confirm()
        {
            var current = VerifySavedDocument();
            var batch = journal.ReadOpenBatch();
            if (batch == null || batch.State != BatchState.ReceiptStored)
                throw new InvalidOperationException("There is no stored receipt to confirm.");
            VerifyTitles(current, GetSnapshot().Snapshot);
            journal.ConfirmReceiptApplied(batch.BatchId);
        }

        public void DetachClosedDocument()
        {
            if (document == null)
                return;
            foreach (MSP.Project open in application.Projects)
                if (open != null && document.Contains(open))
                    throw new InvalidOperationException("Close the synthetic MPP before detaching its journal.");
            CloseSession();
        }

        internal void Shutdown()
        {
            CloseSession();
            http.Dispose();
        }

        private void CloseSession()
        {
            session = null;
            journal = null;
            workflow = null;
            try { document?.Dispose(); }
            finally
            {
                document = null;
                ownership?.Dispose();
                ownership = null;
            }
        }

        private ManagedPlanSnapshot GetSnapshot()
        {
            // Start network I/O outside Project's STA. Document calls stay on the
            // host thread even when a caller invokes this service through COM.
            var snapshot = Task.Run(() => client.GetManagedSnapshotAsync(configuration.ProjectId, planId, configuration.ProfileId))
                .GetAwaiter().GetResult();
            if (snapshot.SiteId != configuration.SiteId || snapshot.UserId != configuration.UserId)
                throw new InvalidDataException("The authenticated localhost scope differs from the probe scope.");
            return snapshot;
        }

        private ScopedJournal RequireJournal()
        {
            RequireSession();
            return journal;
        }

        private ManagedTitleDocumentSession RequireSession() =>
            session ?? throw new InvalidOperationException("Open the synthetic MPP journal first.");

        private ManagedTitleDocumentState VerifySavedDocument()
        {
            var expected = RequireSession().Checkpoint;
            var saved = document.ReadCheckpoint();
            var current = document.Capture();
            if (saved == null || saved.Id != expected.Id || saved.Fingerprint != expected.Fingerprint ||
                current.Fingerprint != expected.Fingerprint)
                throw new InvalidDataException("Reopen or save the journaled edit before sending.");
            return current;
        }

        private static void VerifyTitles(ManagedTitleDocumentState document, ProjectSnapshot snapshot)
        {
            if (document.Titles.Count != snapshot.Tasks.Count ||
                snapshot.Tasks.Any(task => !document.Titles.TryGetValue(task.TaskId, out var title) || title != task.Title))
                throw new InvalidDataException("The titles in the MPP do not match the authenticated server snapshot.");
        }

        public sealed class ProbeConfiguration
        {
            public string SiteId { get; set; }
            public string UserId { get; set; }
            public string ProjectId { get; set; }
            public string PlanId { get; set; }
            public string ProfileId { get; set; }
            public Dictionary<string, string> TaskIds { get; set; }
        }
    }
}
