using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalHost : IDisposable
    {
        private readonly MSP.Application application;
        private readonly ProjectJournalConnection connection;
        private readonly ProjectJournalServer server;
        private readonly string planPath;
        private readonly string databasePath;
        private readonly string lockPath;
        private readonly TraceScenario trace;
        private readonly WindowsManagedAuthority authority;
        private readonly ProjectJournalFiles files;
        private FileStream ownership;
        private ManagedMppDocument document;
        private ScopedJournal journal;
        private ManagedTitleWorkflow workflow;
        private ManagedTitleDocumentSession session;

        public bool CanEdit => session != null;
        public bool Offline { get; private set; }
        public string OfflineFailure { get; private set; }
        public RecoveryResult? Recovery => session?.Recovery;
        public FrozenBatch Batch => journal?.ReadOpenBatch();
        public IReadOnlyList<JournalEdit> Edits => journal?.ReadEdits() ?? Array.Empty<JournalEdit>();
        public SavedTitleHistoryAction SavedHistory =>
            session?.AvailableSavedTitleHistoryAction() ?? SavedTitleHistoryAction.None;
        public bool Contains(MSP.Project project) => document?.Contains(project) == true;
        public bool OwnsOpenProject => application.Projects.Cast<MSP.Project>().Any(Contains);

        public ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection, ProjectJournalFiles files)
            : this(application, connection, files.PlanPath, files.DatabasePath, files.LockPath,
                new WindowsManagedAuthority(files.AuthorityPath), null)
        {
            this.files = files;
        }

        public ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection, TraceScenario trace)
            : this(application, connection, trace.PlanPath, Path.ChangeExtension(trace.PlanPath, ".sqlite"),
                Path.ChangeExtension(trace.PlanPath, ".lock"), null, trace)
        {
        }

        private ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection,
            string planPath, string databasePath, string lockPath, WindowsManagedAuthority authority, TraceScenario trace)
        {
            this.application = application;
            this.connection = connection;
            this.planPath = planPath;
            this.databasePath = databasePath;
            this.lockPath = lockPath;
            this.authority = authority;
            this.trace = trace;
            server = new ProjectJournalServer(connection.Site, connection.Token);
        }

        public bool Open(bool offline)
        {
            OpenLocal();
            try
            {
                if (session != null)
                    VerifySavedDocument();
                Offline = offline;
                if (offline)
                    return RestoreOffline();

                var (snapshot, clock, onlineWorkflow) = ReadOnlineWorkflow();
                var persisted = document.ReadCheckpoint();
                if (persisted == null)
                {
                    if (journal.IsInitialized)
                        throw new InvalidDataException("В сохранённом MPP отсутствует контрольная точка журнала.");
                    var initial = document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    persisted = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), initial.Fingerprint));
                }
                else if (!journal.IsInitialized)
                {
                    var initial = document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    if (initial.Fingerprint != persisted.Fingerprint)
                        throw new InvalidDataException("Контрольная точка MPP не соответствует его содержимому.");
                }

                var opened = new ManagedTitleDocumentSession(journal, onlineWorkflow, document, persisted);
                AcceptOnlineWorkflow(snapshot, clock, onlineWorkflow);
                PinDocumentBindings();
                session = opened;
                workflow = onlineWorkflow;
                return true;
            }
            catch
            {
                DisableEditing();
                throw;
            }
        }

        public IReadOnlyList<KeyValuePair<int, string>> Tasks()
        {
            var state = document.Capture();
            return connection.TaskIds.OrderBy(pair => pair.Key)
                .Select(pair => new KeyValuePair<int, string>(pair.Key, state.Titles[pair.Value])).ToArray();
        }

        public void Rename(int uid, string title)
        {
            if (!connection.TaskIds.TryGetValue(uid, out var taskId))
                throw new ArgumentOutOfRangeException(nameof(uid));
            RequireSession().Rename(taskId, title);
        }

        public int RenameMany(string text)
        {
            var current = RequireSession();
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("Вставьте UID задачи и новое название.");
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n');
            var titles = new List<KeyValuePair<string, string>>();
            for (var index = 0; index < lines.Length; index++)
            {
                var fields = lines[index].Split('\t');
                if (fields.Length != 2 || !int.TryParse(fields[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                    throw new FormatException($"Строка {index + 1}. Укажите UID задачи и новое название в двух столбцах.");
                if (!connection.TaskIds.TryGetValue(uid, out var taskId))
                    throw new FormatException($"Строка {index + 1}. UID {uid} отсутствует в привязке.");
                titles.Add(new KeyValuePair<string, string>(taskId, fields[1]));
            }
            return current.RenameMany(titles);
        }

        public bool CancelCommand(string action, int? uid, object value) =>
            document?.CancelCommand(action, uid, value) ?? action != "Project.Close";

        public PlanCheckpoint Save() => RequireSession().Save();

        public int UndoSavedTitles() => RequireSession().UndoSavedTitles();

        public int RedoSavedTitles() => RequireSession().RedoSavedTitles();

        internal void SaveWithInterruption()
        {
            var current = RequireSession();
            document.InterruptAfterSave = true;
            try { current.Save(); }
            finally { document.InterruptAfterSave = false; }
        }

        public FrozenBatch Freeze()
        {
            VerifySavedDocument();
            return workflow.FreezeNextSaved(Guid.NewGuid())
                ?? throw new InvalidOperationException("В журнале нет сохранённых правок для отправки.");
        }

        public ManagedTitleDelivery Deliver()
        {
            VerifySavedDocument();
            var outbox = workflow.CreateOutbox(server.Client);
            var delivery = server.Run(() => outbox.SendAsync());
            if (delivery.Status == ManagedTitleDeliveryStatus.AccessDenied ||
                delivery.Status == ManagedTitleDeliveryStatus.AuthenticationRequired ||
                delivery.Status == ManagedTitleDeliveryStatus.Conflict && delivery.Code == "policy_changed")
            {
                journal.InvalidateSnapshot();
                DisableEditing();
            }
            return delivery;
        }

        public void Confirm()
        {
            var current = VerifySavedDocument();
            var batch = Batch;
            if (batch?.State != BatchState.ReceiptStored)
                throw new InvalidOperationException("В журнале нет квитанции для сверки.");
            var (snapshot, clock, refreshed) = ReadOnlineWorkflow();
            VerifyReceiptTitles(current, snapshot.Snapshot, batch);
            journal.ConfirmReceiptApplied(batch.BatchId);
            AcceptOnlineWorkflow(snapshot, clock, refreshed);
            session = new ManagedTitleDocumentSession(journal, refreshed, document, session.Checkpoint);
            workflow = refreshed;
            Offline = false;
        }

        public ManagedTitleConflict PreviewConflict()
        {
            VerifySavedDocument();
            var batch = Batch;
            if (batch?.State != BatchState.Conflict)
                throw new InvalidOperationException("В журнале нет отклонённого пакета для сверки.");
            var (snapshot, clock, freshWorkflow) = ReadOnlineWorkflow();
            AcceptOnlineWorkflow(snapshot, clock, freshWorkflow);
            return RequireSession().PreviewConflict(freshWorkflow, batch.BatchId);
        }

        public FrozenBatch ResolveConflict(ManagedTitleConflict preview, IReadOnlyList<ManagedTitleConflictChoice> choices)
        {
            VerifySavedDocument();
            var (snapshot, clock, freshWorkflow) = ReadOnlineWorkflow();
            if (preview.ServerRevision != snapshot.Snapshot.Revision)
                throw new InvalidOperationException("Данные Dinext изменились. Откройте конфликт заново.");
            AcceptOnlineWorkflow(snapshot, clock, freshWorkflow);
            var verified = RequireSession().PreviewConflict(freshWorkflow, preview.BatchId);
            if (!preview.Entries.Select(ConflictValues).SequenceEqual(verified.Entries.Select(ConflictValues)))
                throw new InvalidOperationException("Состав конфликта изменился. Откройте конфликт заново.");
            var batch = RequireSession().ResolveConflict(freshWorkflow, verified, choices);
            workflow = freshWorkflow;
            Offline = false;
            return batch;
        }

        private bool RestoreOffline()
        {
            DisableEditing();
            OfflineFailure = "offline_cache_missing";
            if (authority == null || !journal.IsInitialized)
                return false;
            var available = authority.TryRestore(journal, connection.Scope(), out var snapshot, out var restored,
                out var reason, connection.ProfileId);
            OfflineFailure = reason;
            if (!available)
                return false;
            document.VerifyTaskTypeContext(snapshot);
            var persisted = document.ReadCheckpoint();
            if (persisted == null)
                throw new InvalidDataException("В сохранённом MPP отсутствует контрольная точка журнала.");
            var opened = new ManagedTitleDocumentSession(journal, restored, document, persisted);
            PinDocumentBindings();
            session = opened;
            workflow = restored;
            return true;
        }

        private void PinDocumentBindings()
        {
            if (files == null || connection.CalendarFingerprint != null && connection.ProtectedTaskText != null &&
                connection.TaskLookupFingerprint != null)
                return;
            var previousCalendar = connection.CalendarFingerprint;
            var previousTaskText = connection.ProtectedTaskText;
            var previousLookup = connection.TaskLookupFingerprint;
            var taskText = previousTaskText ?? document.CaptureSavedTaskText();
            connection.ProtectedTaskText = taskText;
            connection.TaskLookupFingerprint = document.TaskLookupFingerprint;
            connection.CalendarFingerprint = document.CalendarFingerprint;
            try
            {
                files.Save(connection, replace: true);
                document.ProtectedTaskText = taskText;
            }
            catch
            {
                connection.CalendarFingerprint = previousCalendar;
                connection.ProtectedTaskText = previousTaskText;
                connection.TaskLookupFingerprint = previousLookup;
                throw;
            }
        }

        private void OpenLocal()
        {
            if (trace == null)
                ProjectJournalView.RequireSupportedLayout(application.ActiveProject);
            if (document != null)
                return;
            var scope = connection.Scope();
            var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            ManagedMppDocument attached = null;
            try
            {
                attached = trace == null
                    ? new ManagedMppDocument(application, planPath, scope, connection.TaskIds,
                        connection.CalendarFingerprint, connection.ProtectedTaskText, connection.TaskLookupFingerprint)
                    : new ManagedMppDocument(application, trace, scope, connection.TaskIds);
                if (files != null && attached.TaskLookupFingerprint == null)
                    attached.TaskLookupFingerprint = attached.CaptureSavedTaskLookup();
                VstoSqlite.Initialize();
                Directory.CreateDirectory(Path.GetDirectoryName(databasePath));
                journal = new ScopedJournal(databasePath, scope);
                document = attached;
                ownership = lease;
            }
            catch
            {
                attached?.Dispose();
                lease.Dispose();
                throw;
            }
        }

        private (ManagedPlanSnapshot snapshot, VerifiedServerClock clock, ManagedTitleWorkflow workflow) ReadOnlineWorkflow()
        {
            var snapshot = GetAuthorizedSnapshot();
            try { document.VerifyTaskTypeContext(snapshot); }
            catch (MppTaskTypeMismatchException)
            {
                journal.InvalidateSnapshot();
                DisableEditing();
                throw;
            }
            var clock = authority == null ? new VerifiedServerClock() : WindowsManagedAuthority.CreateClock();
            clock.SetServerTime(snapshot.ServerTime);
            return (snapshot, clock, new ManagedTitleWorkflow(journal, snapshot, clock));
        }

        private void AcceptOnlineWorkflow(ManagedPlanSnapshot snapshot, VerifiedServerClock clock, ManagedTitleWorkflow accepted)
        {
            accepted.AcceptSnapshot();
            authority?.Persist(journal, accepted, snapshot, clock);
        }

        private ManagedPlanSnapshot GetAuthorizedSnapshot()
        {
            try { return server.GetSnapshot(connection); }
            catch (ExchangeException error) when (error.StatusCode == 401 || error.StatusCode == 403 || error.StatusCode == 404)
            {
                journal.InvalidateSnapshot();
                DisableEditing();
                throw;
            }
        }

        private void DisableEditing()
        {
            session = null;
            workflow = null;
        }

        private ManagedTitleDocumentSession RequireSession(bool verifyProtectedFields = true)
        {
            if (session == null)
                throw new InvalidOperationException("Откройте журнал с действующим снимком.");
            if (trace == null)
                ProjectJournalView.RequireSupportedLayout(application.ActiveProject);
            if (verifyProtectedFields)
                document.VerifyProtectedFields();
            return session;
        }

        private ManagedTitleDocumentState VerifySavedDocument()
        {
            var expected = RequireSession(verifyProtectedFields: false).Checkpoint;
            var saved = document.ReadCheckpoint();
            var current = document.Capture();
            if (saved == null || saved.Id != expected.Id || saved.Fingerprint != expected.Fingerprint ||
                current.Fingerprint != expected.Fingerprint)
                throw new InvalidDataException("Reopen or save the journaled edit before sending.");
            return current;
        }

        internal static void VerifyTitles(ManagedTitleDocumentState document, ProjectSnapshot snapshot)
        {
            if (document.Titles.Count != snapshot.Tasks.Count ||
                snapshot.Tasks.Any(task => !document.Titles.TryGetValue(task.TaskId, out var title) || title != task.Title))
                throw new InvalidDataException("Задачи и названия в MPP расходятся со снимком Dinext.");
        }

        private static (string, string, string, string) ConflictValues(ManagedTitleConflictEntry item) =>
            (item.TaskId, item.BaseTitle, item.LocalTitle, item.ServerTitle);

        private static void VerifyReceiptTitles(ManagedTitleDocumentState document, ProjectSnapshot snapshot, FrozenBatch batch)
        {
            using var request = JsonDocument.Parse(batch.RequestJson);
            var confirmed = snapshot.Tasks.ToDictionary(task => task.TaskId, task => task.Title, StringComparer.Ordinal);
            foreach (var operation in request.RootElement.GetProperty("operations").EnumerateArray())
            {
                var id = operation.GetProperty("taskId").GetString();
                var expected = operation.GetProperty("title").GetString();
                if (!document.Titles.TryGetValue(id, out var native) || native != expected ||
                    !confirmed.TryGetValue(id, out var serverTitle) || serverTitle != expected)
                    throw new InvalidDataException("Задача из квитанции расходится с MPP или текущим снимком Dinext.");
            }
        }

        public void Dispose()
        {
            DisableEditing();
            try { document?.Dispose(); }
            finally
            {
                document = null;
                ownership?.Dispose();
                ownership = null;
                server.Dispose();
            }
        }
    }
}
