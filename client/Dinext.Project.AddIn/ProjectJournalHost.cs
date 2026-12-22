using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ProjectJournalHost : IDisposable
    {
        private readonly MSP.Application application;
        private ProjectJournalConnection connection;
        private ProjectJournalServer server;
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
        private bool processingStructureChange;
        internal bool ProbeBlocksTransport { get; set; }

        public bool CanEdit => session != null;
        public bool CanEditTaskTypes => CanEdit && document.TaskTypes != null &&
            (workflow.Policy.EditableTaskTypeIds?.Count ?? 0) > 0;
        public bool Offline { get; private set; }
        public string OfflineFailure { get; private set; }
        public RecoveryResult? Recovery => session?.Recovery;
        public FrozenBatch Batch => journal?.ReadOpenBatch();
        public AssignmentEntry PendingAssignment => journal?.ReadPendingAssignment();
        public DurationChange PendingDuration => journal?.ReadPendingDurationChange();
        public TaskMoveEntry PendingTaskMove => journal?.ReadPendingTaskMove();
        public TaskCreationEntry PendingTaskCreation => journal?.ReadPendingTaskCreation();
        public TaskDeletionEntry PendingTaskDeletion => journal?.ReadPendingTaskDeletion();
        public bool HasPendingNativeChange => PendingAssignment != null || PendingDuration != null || PendingTaskMove != null ||
            PendingTaskCreation != null || PendingTaskDeletion != null;
        public IReadOnlyList<JournalEdit> Edits => journal?.ReadEdits() ?? Array.Empty<JournalEdit>();
        public SavedTitleHistoryAction SavedHistory =>
            session?.AvailableSavedTitleHistoryAction() ?? SavedTitleHistoryAction.None;
        public bool Contains(MSP.Project project) => document?.Contains(project) == true;
        public bool OwnsOpenProject => processingStructureChange || application.Projects.Cast<MSP.Project>().Any(Contains);

        public ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection, ProjectJournalFiles files)
            : this(application, connection, files.PlanPath, files.DatabasePath, files.LockPath,
                new WindowsManagedAuthority(files.AuthorityPath), files, null)
        {
        }

        public ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection, TraceScenario trace)
            : this(application, connection, trace.PlanPath, Path.ChangeExtension(trace.PlanPath, ".sqlite"),
                Path.ChangeExtension(trace.PlanPath, ".lock"), null, null, trace)
        {
        }

        private ProjectJournalHost(MSP.Application application, ProjectJournalConnection connection,
            string planPath, string databasePath, string lockPath, WindowsManagedAuthority authority,
            ProjectJournalFiles files, TraceScenario trace)
        {
            this.application = application;
            this.connection = connection;
            this.planPath = planPath;
            this.databasePath = databasePath;
            this.lockPath = lockPath;
            this.authority = authority;
            this.files = files;
            this.trace = trace;
            server = CreateServer();
        }

        private ProjectJournalServer CreateServer(TimeSpan? timeout = null) =>
            new ProjectJournalServer(connection, files, timeout, () => ProbeBlocksTransport);

        public bool Open(bool offline, Func<bool> confirmDirtySource = null)
        {
            if (processingStructureChange)
                throw new InvalidOperationException("В журнале уже меняется состав задач.");
            try
            {
                OpenLocal();
                if (files != null)
                {
                    RecoverTaskDeletion(offline, confirmDirtySource);
                    RecoverTaskCreation(offline, confirmDirtySource);
                    RecoverAssignment(offline, confirmDirtySource);
                    RecoverDurationResolution(offline, confirmDirtySource);
                    RecoverDuration(offline, confirmDirtySource);
                    RecoverTaskMove(offline, confirmDirtySource);
                }
                var nativeDraft = trace == null && session == null && !application.ActiveProject.Saved &&
                    ManagedMppDocument.HasManagedProperties(planPath);
                AttachDocument(nativeDraft);
                if (session != null)
                    VerifySavedDocument();
                Offline = offline;
                if (offline)
                    return RestoreOffline(nativeDraft);

                var (snapshot, clock, onlineWorkflow) = ReadOnlineWorkflow(nativeDraft);
                var persisted = document.ReadCheckpoint(requireCalendar: false, verifyProtectedFields: !nativeDraft);
                var saved = nativeDraft ? document.ReadVerifiedSavedState(persisted) : null;
                if (persisted == null)
                {
                    if (journal.IsInitialized)
                        throw new InvalidDataException("В сохранённом MPP отсутствует контрольная точка журнала.");
                    var issued = connection.InitialArtifactSha256 != null;
                    if (issued)
                    {
                        connection.RequireInitialContent(planPath);
                        var source = server.Run(() => server.Client.ResolveWorkingMppAsync(connection.InitialArtifactSha256));
                        connection.RequireInitialRevision(source, snapshot);
                    }
                    var active = application.ActiveProject;
                    var initial = issued ? ManagedMppDocument.CaptureDraft(active, connection.TaskIds, protectSchedule: true)
                        : document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    if (connection.InitialScheduleFingerprint != null && initial.Fingerprint != connection.InitialScheduleFingerprint)
                        throw new InvalidDataException("Расписание MPP изменилось после привязки. Откройте сохранённый файл.");
                    try
                    {
                        if (issued)
                        {
                            ManagedMppDocument.VerifyTaskText(connection.ProtectedTaskText, ManagedMppDocument.CaptureTaskText(active));
                            if (document.TaskTypes != null)
                                initial = document.InitializeVerifiedTaskTypes(snapshot.TaskTypes);
                        }
                        persisted = document.SaveCheckpoint(new PlanCheckpoint(Guid.NewGuid(), initial.Fingerprint), enableProperties: issued);
                    }
                    catch (Exception error) when (issued && !ManagedMppDocument.HasManagedProperties(planPath))
                    {
                        throw new InvalidDataException(
                            "Первая контрольная точка не записана. Закройте MPP без сохранения и снова откройте скачанный файл.", error);
                    }
                }
                else if (!journal.IsInitialized)
                {
                    var initial = saved ?? document.Capture();
                    VerifyTitles(initial, snapshot.Snapshot);
                    if (initial.Fingerprint != persisted.Fingerprint)
                        throw new InvalidDataException("Контрольная точка MPP не соответствует его содержимому.");
                }

                var opened = new ManagedTitleDocumentSession(journal, onlineWorkflow, document, persisted,
                    promoteActivationAuthority: false, verifiedSavedState: saved);
                AcceptOnlineWorkflow(snapshot, clock, onlineWorkflow);
                if (!nativeDraft)
                    PinDocumentBindings();
                if (!nativeDraft && PendingAssignment == null && PendingDuration == null && PendingTaskMove == null &&
                    TryEnableTaskTypes(snapshot, onlineWorkflow, persisted) is { } typedCheckpoint)
                {
                    onlineWorkflow = new ManagedTitleWorkflow(journal, snapshot, clock, enableTaskType: true);
                    opened = new ManagedTitleDocumentSession(journal, onlineWorkflow, document, typedCheckpoint);
                    AcceptOnlineWorkflow(snapshot, clock, onlineWorkflow);
                }
                session = opened;
                workflow = onlineWorkflow;
                return true;
            }
            catch
            {
                DisableEditing();
                CloseLocal();
                throw;
            }
        }

        private PlanCheckpoint TryEnableTaskTypes(ManagedPlanSnapshot snapshot, ManagedTitleWorkflow active, PlanCheckpoint current)
        {
            var project = application.ActiveProject;
            if (files == null || document.TaskTypes != null || snapshot.TaskTypes == null ||
                snapshot.TaskTypes.EditableTaskIds.Count == 0 ||
                !TitlesAgree(document.Capture(), snapshot.Snapshot) || !document.MatchesSavedModel(current))
                return null;

            ManagedMppTaskTypes binding;
            try { binding = ManagedMppTaskTypes.Bind(project, connection.TaskIds, snapshot); }
            catch (MppTaskTypeMismatchException) { return null; }
            if (binding == null)
                return null;

            var protectedText = ManagedMppDocument.CaptureTaskText(project, binding);
            var typed = document.CaptureWithTaskTypes(binding);
            var activation = Guid.NewGuid();
            var pending = active.BeginTaskTypeActivation(activation, current, typed.Fingerprint);
            if (pending == null)
                return null;

            var previousBinding = connection.TaskTypes;
            var previousText = connection.TypedProtectedTaskText;
            connection.TaskTypes = binding;
            connection.TypedProtectedTaskText = protectedText;
            try { files.Save(connection, replace: true); }
            catch
            {
                connection.TaskTypes = previousBinding;
                connection.TypedProtectedTaskText = previousText;
                throw;
            }
            document.EnableTaskTypes(binding, protectedText);
            if (document.Capture().Fingerprint != pending.Fingerprint)
                throw new InvalidDataException("Содержимое MPP изменилось перед включением типа задачи.");
            var observed = document.SaveCheckpoint(pending);
            active.CompleteSave(activation, observed);
            return observed;
        }

        public IReadOnlyList<KeyValuePair<int, string>> Tasks() => document.ReadTaskTitles();

        public void Rename(int uid, string title)
        {
            if (!connection.TaskIds.TryGetValue(uid, out var taskId))
                throw new ArgumentOutOfRangeException(nameof(uid));
            RequireSession().Rename(taskId, title);
        }

        public IReadOnlyList<CatalogEntry> EditableTaskTypes(int uid)
        {
            if (!CanEdit || document.TaskTypes?.Contains(uid) != true || !connection.TaskIds.TryGetValue(uid, out var taskId) ||
                workflow.Policy.EditableTaskTypeIds?.Contains(taskId, StringComparer.Ordinal) != true)
                return Array.Empty<CatalogEntry>();
            return workflow.TaskTypeOptions;
        }

        public string CurrentTaskType(int uid) => document.ReadTaskType(uid);

        public void SetTaskType(int uid, string typeId, string title)
        {
            if (!connection.TaskIds.TryGetValue(uid, out var taskId))
                throw new ArgumentOutOfRangeException(nameof(uid));
            RequireSession().SetTaskType(taskId, typeId, title);
        }

        public int EditTasks(string text)
        {
            var current = RequireSession();
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("Вставьте UID задачи и значения для правки.");
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n');
            var tasks = new List<ManagedTaskEdit>();
            var typeIds = workflow.TaskTypeOptions.ToDictionary(entry => entry.Code, entry => entry.Id, StringComparer.Ordinal);
            for (var index = 0; index < lines.Length; index++)
            {
                var row = index + 1;
                var fields = lines[index].Split('\t');
                if ((fields.Length != 2 && fields.Length != 3) ||
                    !int.TryParse(fields[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                    throw new FormatException($"Строка {row}. Укажите UID и название. Для изменения типа добавьте третий столбец.");
                if (!connection.TaskIds.TryGetValue(uid, out var taskId))
                    throw new FormatException($"Строка {row}. UID {uid} отсутствует в привязке.");
                if (fields.Length == 2)
                {
                    tasks.Add(new ManagedTaskEdit(taskId, fields[1]));
                    continue;
                }

                string typeId = null;
                if (fields[2].Length != 0 && !typeIds.TryGetValue(fields[2], out typeId))
                    throw new FormatException($"Строка {row}. Выберите тип задачи из справочника Dinext.");
                tasks.Add(new ManagedTaskEdit(taskId, typeId, fields[1].Length == 0 ? null : fields[1]));
            }
            return current.EditTasks(tasks);
        }

        public bool CancelCommand(string action, int? uid, object value) =>
            document?.CancelCommand(action, uid, value) ?? action != "Project.Close";

        public PlanCheckpoint Save() => trace == null ? SaveNativeDraft() : RequireSession().Save();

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
                delivery.Status == ManagedTitleDeliveryStatus.Conflict && delivery.Code == "policy_changed")
                InvalidateAuthority();
            return delivery;
        }

        public void Confirm()
        {
            var current = VerifySavedDocument();
            var batch = Batch;
            if (batch?.State != BatchState.ReceiptStored)
                throw new InvalidOperationException("В журнале нет квитанции для сверки.");
            var (snapshot, clock, refreshed) = ReadOnlineWorkflow();
            try { VerifyReceiptTasks(current, snapshot, batch, Edits); }
            catch (InvalidDataException)
            {
                InvalidateAuthority();
                throw;
            }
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
            AcceptOnlineWorkflow(snapshot, clock, freshWorkflow);
            if (preview.ServerRevision != snapshot.Snapshot.Revision)
                throw new InvalidOperationException("Данные Dinext изменились. Откройте конфликт заново.");
            var verified = RequireSession().PreviewConflict(freshWorkflow, preview.BatchId);
            if (!preview.Entries.Select(ConflictValues).SequenceEqual(verified.Entries.Select(ConflictValues)))
                throw new InvalidOperationException("Состав конфликта изменился. Откройте конфликт заново.");
            var batch = RequireSession().ResolveConflict(freshWorkflow, verified, choices);
            workflow = freshWorkflow;
            Offline = false;
            return batch;
        }

        private bool RestoreOffline(bool nativeDraft)
        {
            DisableEditing();
            OfflineFailure = "offline_cache_missing";
            if (authority == null || !journal.IsInitialized)
                return false;
            var enableTaskType = document.TaskTypes != null;
            var available = authority.TryRestore(journal, connection.Scope(), out var snapshot, out var restored,
                out var reason, connection.ProfileId, enableTaskType);
            if (!available && enableTaskType && reason == "snapshot_changed" &&
                authority.TryRestore(journal, connection.Scope(), out var legacySnapshot, out _, connection.ProfileId))
            {
                document.VerifyTaskTypeContext(legacySnapshot, nativeDraft);
                var checkpoint = document.ReadCheckpoint(requireCalendar: false, verifyProtectedFields: !nativeDraft);
                if (checkpoint != null && (nativeDraft ? document.ReadVerifiedSavedState(checkpoint) : document.Capture())
                    .Fingerprint == checkpoint.Fingerprint &&
                    journal.RecoverTaskTypeActivation(checkpoint))
                    available = authority.TryRestore(journal, connection.Scope(), out snapshot, out restored,
                        out reason, connection.ProfileId, enableTaskType);
            }
            OfflineFailure = reason;
            if (!available)
                return false;
            VerifyCreatedTaskGenerations(snapshot.Snapshot);
            document.VerifyTaskTypeContext(snapshot, nativeDraft);
            var persisted = document.ReadCheckpoint(requireCalendar: false, verifyProtectedFields: !nativeDraft);
            if (persisted == null)
                throw new InvalidDataException("В сохранённом MPP отсутствует контрольная точка журнала.");
            var saved = nativeDraft ? document.ReadVerifiedSavedState(persisted) : null;
            var opened = new ManagedTitleDocumentSession(journal, restored, document, persisted, verifiedSavedState: saved);
            if (!nativeDraft)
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
            var project = application.ActiveProject;
            if (files != null && HasPath(project, planPath))
                ManagedMppDocument.RequireOwnResourcePool(project);
            if (ownership != null)
                return;
            var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                VstoSqlite.Initialize();
                Directory.CreateDirectory(Path.GetDirectoryName(databasePath));
                journal = new ScopedJournal(databasePath, connection.Scope());
                ownership = lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private void AttachDocument(bool nativeDraft = false)
        {
            if (document != null)
                return;
            document = trace == null
                ? OpenBoundDocument(planPath, connection, nativeDraft)
                : new ManagedMppDocument(application, trace, connection.Scope(), connection.TaskIds);
            if (files != null && document.TaskLookupFingerprint == null)
                document.TaskLookupFingerprint = document.CaptureSavedTaskLookup();
        }

        private ManagedMppDocument OpenBoundDocument(string path, ProjectJournalConnection binding, bool nativeDraft = false) =>
            new ManagedMppDocument(application, path, binding.Scope(), binding.TaskIds, binding.CalendarFingerprint,
                binding.ProtectedTaskText, binding.TaskLookupFingerprint, binding.TaskTypes, binding.TypedProtectedTaskText,
                binding.InitialScheduleFingerprint != null, attachNativeDraft: nativeDraft);

        private (ManagedPlanSnapshot snapshot, VerifiedServerClock clock, ManagedTitleWorkflow workflow) ReadOnlineWorkflow(bool nativeDraft = false)
        {
            var snapshot = ReadWorkflowSnapshot();
            try
            {
                var compatible = document.VerifyTaskTypeContext(snapshot, nativeDraft);
                if (compatible != null && !ReferenceEquals(compatible, document.TaskTypes.Entries))
                {
                    var previous = document.TaskTypes.Entries;
                    document.TaskTypes.Entries = compatible;
                    try { files.Save(connection, replace: true); }
                    catch
                    {
                        document.TaskTypes.Entries = previous;
                        throw;
                    }
                }
            }
            catch (Exception error) when (error is MppTaskTypeMismatchException || error is MppTaskTypeCatalogChangedException)
            {
                InvalidateAuthority();
                throw;
            }
            var clock = authority == null ? new VerifiedServerClock() : WindowsManagedAuthority.CreateClock();
            clock.SetServerTime(snapshot.ServerTime);
            return (snapshot, clock, new ManagedTitleWorkflow(journal, snapshot, clock, enableTaskType: document.TaskTypes != null));
        }

        private ManagedPlanSnapshot ReadWorkflowSnapshot()
        {
            if (authority == null)
                return GetAuthorizedSnapshot();
            try { return GetAuthorizedSnapshot(includeAssignmentOptions: true); }
            catch (Exception error) when (error is TaskCanceledException || error is HttpRequestException ||
                error is ExchangeException unavailable && unavailable.StatusCode >= 500)
            {
                return GetAuthorizedSnapshot();
            }
        }

        private void AcceptOnlineWorkflow(ManagedPlanSnapshot snapshot, VerifiedServerClock clock, ManagedTitleWorkflow accepted)
        {
            accepted.AcceptSnapshot();
            authority?.Persist(journal, accepted, snapshot, clock);
        }

        private ManagedPlanSnapshot GetAuthorizedSnapshot(bool includeAssignmentOptions = false)
        {
            try
            {
                var snapshot = server.GetSnapshot(connection, includeAssignmentOptions);
                VerifyCreatedTaskGenerations(snapshot.Snapshot);
                return snapshot;
            }
            catch (ExchangeException error) when ((error.StatusCode == 403 || error.StatusCode == 404) &&
                error.Code != "journal_oauth_required")
            {
                InvalidateAuthority();
                throw;
            }
        }

        private void VerifyCreatedTaskGenerations(ProjectSnapshot snapshot)
        {
            var generations = connection.CreatedTaskGenerations;
            if (generations == null || generations.Count == 0)
                return;
            var observed = snapshot.Tasks.ToDictionary(task => task.TaskId, task => task.Creation, StringComparer.Ordinal);
            if (generations.All(pair => connection.TaskIds.TryGetValue(pair.Key, out var id) &&
                observed.TryGetValue(id, out var creation) && creation == pair.Value))
                return;
            InvalidateAuthority();
            throw new InvalidDataException("Созданная через журнал задача исчезла или была заменена в Dinext. Нужна сверка привязки MPP.");
        }

        private void DisableEditing()
        {
            session = null;
            workflow = null;
        }

        private void InvalidateAuthority()
        {
            try { journal.InvalidateSnapshot(); }
            finally { DisableEditing(); }
        }

        private ManagedTitleDocumentSession RequireSession(bool verifyProtectedFields = true)
        {
            if (session == null)
                throw new InvalidOperationException("Откройте журнал с действующим снимком.");
            if (verifyProtectedFields)
            {
                if (PendingAssignment != null)
                    throw new InvalidOperationException("Завершите обмен назначением в журнале Dinext.");
                if (PendingDuration != null)
                    throw new InvalidOperationException("Завершите отправку изменения длительности в журнале Dinext.");
                if (PendingTaskMove != null)
                    throw new InvalidOperationException("Завершите перенос задачи в журнале Dinext.");
                document.VerifyProtectedFields();
            }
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
            if (trace == null)
                document.VerifyUnchangedNativeMetadata();
            return current;
        }

        internal static void VerifyTitles(ManagedTitleDocumentState document, ProjectSnapshot snapshot)
        {
            if (!TitlesAgree(document, snapshot))
                throw new InvalidDataException("Задачи и названия в MPP расходятся со снимком Dinext.");
        }

        private static bool TitlesAgree(ManagedTitleDocumentState document, ProjectSnapshot snapshot) =>
            document.Titles.Count == snapshot.Tasks.Count &&
            snapshot.Tasks.All(task => document.Titles.TryGetValue(task.TaskId, out var title) && title == task.Title);

        private static (string, bool, string, string, string, bool, string, string, string) ConflictValues(ManagedTitleConflictEntry item) =>
            (item.TaskId, item.HasTitle, item.BaseTitle, item.LocalTitle, item.ServerTitle, item.TaskType != null,
                item.TaskType?.BaseTypeId, item.TaskType?.LocalTypeId, item.TaskType?.ServerTypeId);

        private static void VerifyReceiptTasks(ManagedTitleDocumentState document, ManagedPlanSnapshot snapshot, FrozenBatch batch,
            IReadOnlyList<JournalEdit> edits)
        {
            using var request = JsonDocument.Parse(batch.RequestJson);
            var confirmed = snapshot.Snapshot.Tasks.ToDictionary(task => task.TaskId, task => task.Title, StringComparer.Ordinal);
            var saved = edits.Where(edit => edit.State == EditState.Saved).ToLookup(edit => edit.Change.EntityId, StringComparer.Ordinal);
            foreach (var operation in request.RootElement.GetProperty("operations").EnumerateArray())
            {
                var id = operation.GetProperty("taskId").GetString();
                if (operation.TryGetProperty("title", out var title) &&
                    (!confirmed.TryGetValue(id, out var serverTitle) || serverTitle != title.GetString() ||
                     !document.Titles.TryGetValue(id, out var nativeTitle) ||
                     nativeTitle != ExpectedAfterLaterEdits(saved[id], "task.title", serverTitle)))
                    throw new InvalidDataException("Задача из квитанции расходится с MPP или текущим снимком Dinext.");
                if (operation.TryGetProperty("typeId", out var type) &&
                    (snapshot.TaskTypes == null || !snapshot.TaskTypes.Values.TryGetValue(id, out var serverType) ||
                     serverType != type.GetString() || document.TaskTypes == null ||
                     !document.TaskTypes.TryGetValue(id, out var nativeType) ||
                     nativeType != ExpectedAfterLaterEdits(saved[id], "task.type", serverType)))
                    throw new InvalidDataException("Задача из квитанции расходится с MPP или текущим снимком Dinext.");
            }
        }

        private static string ExpectedAfterLaterEdits(IEnumerable<JournalEdit> laterEdits, string field, string confirmed)
        {
            foreach (var change in laterEdits.SelectMany(edit => edit.Change.Fields).Where(change => change.FieldKey == field))
            {
                using var original = JsonDocument.Parse(change.OriginalJson);
                using var proposed = JsonDocument.Parse(change.ProposedJson);
                if (original.RootElement.GetString() != confirmed)
                    throw new InvalidDataException("Сохранённая последовательность правок расходится с квитанцией.");
                confirmed = proposed.RootElement.GetString();
            }
            return confirmed;
        }

        public void Dispose()
        {
            DisableEditing();
            try { CloseLocal(); }
            finally { server.Dispose(); }
        }

        private void CloseLocal()
        {
            try { document?.Dispose(); }
            finally
            {
                document = null;
                ownership?.Dispose();
                ownership = null;
            }
        }
    }
}
