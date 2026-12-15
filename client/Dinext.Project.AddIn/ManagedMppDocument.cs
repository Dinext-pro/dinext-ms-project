using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed partial class ManagedMppDocument
        : IManagedTaskTypeDocument, IDisposable
    {
        private static readonly string[] PropertyNames =
            { "DinextPlanId", "DinextCheckpointScope", "DinextCheckpointId", "DinextCheckpointFingerprint" };
        private static readonly MSP.PjField[] ProtectedTextFields = Enumerable.Range(1, 30)
            .Select(slot => (MSP.PjField)Enum.Parse(typeof(MSP.PjField),
                "pjTaskText" + slot.ToString(CultureInfo.InvariantCulture))).ToArray();
        private static readonly MSP.PjCustomField[] TaskTextLookups = Enumerable.Range(1, 30)
            .Select(slot => (MSP.PjCustomField)Enum.Parse(typeof(MSP.PjCustomField),
                "pjCustomTaskText" + slot.ToString(CultureInfo.InvariantCulture))).ToArray();
        private const string CalendarCheckpointVersion = "v2";
        private const string TaskTypeCheckpointVersion = "v3";
        private const string ScheduleCheckpointVersion = "v4";
        private const string TypedScheduleCheckpointVersion = "v5";

        private readonly MSP.Application application;
        private readonly MSP.Project project;
        private readonly string planPath;
        private readonly PlanScope scope;
        private readonly string scopeFingerprint;
        private readonly IReadOnlyDictionary<int, int> calendarTaskOrder;
        internal string CalendarFingerprint { get; }
        internal IReadOnlyDictionary<int, string> ProtectedTaskText { private get; set; }
        internal string TaskLookupFingerprint { get; set; }
        private readonly IReadOnlyDictionary<int, string> taskIds;
        private readonly bool protectSchedule;
        internal ManagedMppTaskTypes TaskTypes { get; private set; }
        private readonly ProjectEventTrace events;
        private bool calendarVerified;
        private int? allowedTask;
        private string allowedAction;
        private string allowedValue;
        private bool saving;
        internal bool InterruptAfterSave { get; set; }

        public ManagedMppDocument(MSP.Application application, TraceScenario scenario,
            PlanScope scope, IReadOnlyDictionary<int, string> taskIds)
            : this(application, scenario.PlanPath, scope, taskIds)
        {
            events = new ProjectEventTrace(application, scenario, Contains, CancelCommand);
        }

        public ManagedMppDocument(MSP.Application application, string path, PlanScope scope,
            IReadOnlyDictionary<int, string> taskIds, string expectedCalendar = null,
            IReadOnlyDictionary<int, string> expectedTaskText = null, string expectedTaskLookup = null,
            ManagedMppTaskTypes taskTypes = null, IReadOnlyDictionary<int, string> expectedTypedTaskText = null,
            bool protectNewSchedule = false, bool attachNativeDraft = false)
        {
            this.application = application;
            planPath = Path.GetFullPath(path);
            this.scope = scope;
            this.taskIds = taskIds;
            using (var stream = new MemoryStream())
            {
                using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
                writer.Write(scope.Site);
                writer.Write(scope.User);
                writer.Write(scope.ProjectId);
                writer.Write(scope.PlanId);
                writer.Flush();
                scopeFingerprint = Hash(stream.ToArray());
            }
            project = application.ActiveProject;
            RequireActive();
            var properties = MppCheckpointStorage.ReadProperties(planPath, PropertyNames);
            var unsealed = properties.All(value => value == null);
            var version = properties[3]?.Split(':')[0];
            protectSchedule = version == ScheduleCheckpointVersion || version == TypedScheduleCheckpointVersion
                || unsealed && protectNewSchedule;
            var usesTypes = version == TaskTypeCheckpointVersion || version == TypedScheduleCheckpointVersion
                || unsealed && taskTypes != null;
            if (usesTypes && (taskTypes == null || expectedTypedTaskText == null))
                throw new InvalidDataException("Отсутствует привязка справочника типа задачи для этого MPP.");
            TaskTypes = usesTypes ? taskTypes : null;
            if (taskIds.Values.Distinct(StringComparer.Ordinal).Count() != taskIds.Count)
                throw new ArgumentException("The journal requires a one-to-one native task mapping.", nameof(taskIds));
            var stable = attachNativeDraft ? ReadSavedPlan(ReadDocumentContext) : ReadDocumentContext(project);
            calendarTaskOrder = stable.Order;
            CalendarFingerprint = stable.Calendar;
            if (expectedCalendar != null && CalendarFingerprint != expectedCalendar)
                throw new MppCalendarChangedException();
            calendarVerified = attachNativeDraft || expectedCalendar != null || project.Saved;
            ProtectedTaskText = (usesTypes ? expectedTypedTaskText : expectedTaskText) ?? stable.Text;
            TaskLookupFingerprint = expectedTaskLookup ?? stable.Lookup;
            if (attachNativeDraft)
            {
                VerifyTaskText(ProtectedTaskText, stable.Text);
                if (TaskLookupFingerprint != stable.Lookup)
                    throw new MppTaskLookupChangedException();
            }
            else
                VerifyProtectedFields();

            (Dictionary<int, int> Order, string Calendar, Dictionary<int, string> Text, string Lookup) ReadDocumentContext(MSP.Project source)
            {
                var rows = source.Tasks.Cast<MSP.Task>().Where(task => task != null).ToArray();
                var order = rows.Select((task, index) => (task.UniqueID, Index: index))
                    .ToDictionary(task => task.UniqueID, task => task.Index);
                return (order, MppCalendarFingerprint.Capture(source, rows),
                    attachNativeDraft ? CaptureTaskText(source, TaskTypes) : null,
                    attachNativeDraft ? CaptureTaskLookup(source) : null);
            }
        }

        public bool Contains(MSP.Project candidate) =>
            ProjectEventTrace.SameComIdentity(project, candidate) &&
            string.Equals(Path.GetFullPath(candidate.FullName), planPath, StringComparison.OrdinalIgnoreCase);

        public void Dispose() => events?.Dispose();

        public ManagedTitleDocumentState Capture() => CaptureWithTaskTypes(TaskTypes);

        internal IReadOnlyList<KeyValuePair<int, string>> ReadTaskTitles()
        {
            RequireActive();
            return taskIds.Keys.OrderBy(uid => uid)
                .Select(uid => new KeyValuePair<int, string>(uid, ReadMappedTask(uid).Name)).ToArray();
        }

        internal string ReadTaskType(int uid)
        {
            RequireActive();
            return TaskTypes?.Contains(uid) == true ? TaskTypes.GetTypeId(ReadMappedTask(uid)) : null;
        }

        private MSP.Task ReadMappedTask(int uid) => project.Tasks.get_UniqueID(uid) ??
            throw new InvalidDataException($"В связанном MPP отсутствует задача с UID {uid}.");

        internal ManagedTitleDocumentState CaptureWithTaskTypes(ManagedMppTaskTypes taskTypes)
        {
            RequireActive();
            VerifyCalendar();
            return CaptureDraft(project, taskIds, taskTypes, protectSchedule);
        }

        internal static ManagedTitleDocumentState CaptureDraft(MSP.Project project, IReadOnlyDictionary<int, string> taskIds,
            ManagedMppTaskTypes taskTypes = null, bool protectSchedule = false,
            bool compareAfterDeletion = false, MSP.Task removedTask = null, MppAssignmentAddition addition = null,
            IReadOnlyDictionary<string, string> expectedTypes = null, MppDurationProjection duration = null,
            ISet<int> moveSummaries = null)
        {
            RequireOwnResourcePool(project);
            if (!protectSchedule && project.Resources.Count != 0)
                throw new InvalidOperationException("The title journal requires a plan with no resources.");

            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            var typeIds = taskTypes == null ? null : new Dictionary<string, string>(StringComparer.Ordinal);
            var removedUid = removedTask?.UniqueID;
            var removedRow = removedTask?.ID;
            var activeTasks = project.Tasks.Cast<MSP.Task>().Where(task => task != null && task.UniqueID != removedUid);
            var tasks = (moveSummaries == null ? activeTasks : activeTasks.OrderBy(task => task.UniqueID)).ToArray();
            using var digest = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, digest, CryptoStreamMode.Write);
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
            foreach (var task in tasks)
            {
                var uid = task.UniqueID;
                if (!taskIds.TryGetValue(uid, out var id))
                    throw new InvalidOperationException("The native tasks differ from the configured mapping.");
                if (!protectSchedule && (!(task.Manual is bool manual && manual) || task.OutlineLevel != 1 ||
                    task.Assignments.Count != 0 || !string.IsNullOrEmpty(task.Predecessors)))
                    throw new InvalidOperationException("The title journal requires mapped manual leaf tasks without links.");

                titles.Add(id, task.Name);
                writer.Write(uid);
                writer.Write(moveSummaries != null ? 0 : task.ID > removedRow ? task.ID - 1 : task.ID);
                writer.Write(id);
                var summaryMoved = moveSummaries?.Contains(uid) == true;
                var dateChanges = summaryMoved || duration?.IncludesDates(uid) == true;
                WriteValue(writer, dateChanges ? null : (object)task.Start);
                WriteValue(writer, dateChanges ? null : (object)task.Finish);
                WriteValue(writer, summaryMoved || duration?.IncludesDuration(uid) == true ? null : (object)task.Duration);
                WriteValue(writer, summaryMoved ? null : addition == null ? task.Work : addition.NormalizeWork(task, remaining: false));
                WriteValue(writer, summaryMoved ? null : (object)task.ActualWork);
                WriteValue(writer, task.BaselineStart);
                WriteValue(writer, task.BaselineFinish);
                WriteValue(writer, task.ConstraintType);
                WriteValue(writer, task.ConstraintDate);
                if (taskTypes?.Contains(uid) == true)
                    typeIds.Add(id, expectedTypes == null ? taskTypes.GetTypeId(task) : expectedTypes[id]);
                if (taskTypes?.Contains(uid) != true || taskTypes.FieldId != MSP.PjField.pjTaskText8)
                    WriteValue(writer, task.Text8);
            }
            if (titles.Count != taskIds.Count)
                throw new InvalidOperationException("The native tasks differ from the configured mapping.");
            if (protectSchedule)
                MppScheduleFingerprint.Write(writer, project, tasks, compareAfterDeletion, removedRow, addition, duration, moveSummaries);
            writer.Flush();
            stream.FlushFinalBlock();
            return new ManagedTitleDocumentState(BitConverter.ToString(digest.Hash).Replace("-", "").ToLowerInvariant(), titles, typeIds);
        }

        internal Dictionary<int, string> CaptureSavedTaskText()
        {
            RequireActive();
            var current = CaptureTaskText(project, TaskTypes);
            if (project.Saved)
                return current;
            var saved = ReadSavedPlan(savedProject => CaptureTaskText(savedProject, TaskTypes));
            VerifyTaskText(saved, current);
            return saved;
        }

        internal bool MatchesSavedModel(PlanCheckpoint checkpoint)
        {
            if (Capture().Fingerprint != checkpoint.Fingerprint)
                return false;
            if (project.Saved)
                return true;
            // Project can flag view state as dirty after opening. Verify the actual saved plan before upgrading it.
            return ReadSavedPlan(saved =>
            {
                VerifyTaskText(ProtectedTaskText, CaptureTaskText(saved));
                return CaptureDraft(saved, taskIds, TaskTypes, protectSchedule).Fingerprint == checkpoint.Fingerprint &&
                    MppCalendarFingerprint.Capture(saved) == CalendarFingerprint &&
                    string.Equals(CaptureTaskLookup(saved), TaskLookupFingerprint, StringComparison.Ordinal);
            });
        }

        internal CatalogEntry[] VerifyTaskTypeContext(ManagedPlanSnapshot snapshot, bool useSavedPlan = false)
        {
            RequireActive();
            if (TaskTypes != null)
                return TaskTypes.CompatibleEntries(snapshot);
            if (useSavedPlan)
                ReadSavedPlan(saved => { VerifyTaskTypeContext(saved, taskIds, snapshot); return true; });
            else
                VerifyTaskTypeContext(project, taskIds, snapshot);
            return null;
        }

        internal static void VerifyTaskTypeContext(MSP.Project project, IReadOnlyDictionary<int, string> taskIds,
            ManagedPlanSnapshot snapshot)
        {
            var taskTypes = snapshot.TaskTypes;
            if (taskTypes == null)
                return;
            var profile = snapshot.EffectiveProfile;
            var typeKeys = new HashSet<string>(profile.Profile.Mappings.Where(mapping => mapping.Source.Field == "type")
                .Select(mapping => mapping.Key), StringComparer.Ordinal);
            if (!profile.Profile.Rules.Any(rule => rule.Severity == "block" && (typeKeys.Contains(rule.Field) ||
                (rule.Operator == "requiredWhen" && typeKeys.Contains(rule.Parameters.GetProperty("field").GetString())))))
                return;

            var field = (MSP.PjField)Enum.Parse(typeof(MSP.PjField), taskTypes.Field);
            var catalog = profile.Catalogs[taskTypes.Catalog];
            foreach (var pair in taskIds)
            {
                if (!taskTypes.Values.TryGetValue(pair.Value, out var typeId))
                    continue;
                var task = project.Tasks.get_UniqueID(pair.Key);
                var expected = catalog.Lookup(typeId, importToDinext: false) ?? string.Empty;
                if (task == null || !string.Equals(task.GetField(field) ?? string.Empty, expected, StringComparison.Ordinal))
                    throw new MppTaskTypeMismatchException(pair.Key);
            }
        }

        internal static Dictionary<int, string> CaptureTaskText(MSP.Project project, ManagedMppTaskTypes taskTypes = null)
        {
            var result = new Dictionary<int, string>();
            foreach (MSP.Task task in project.Tasks)
            {
                if (task == null)
                    continue;
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
                var managedType = taskTypes?.Contains(task.UniqueID) == true ? taskTypes.FieldId : (MSP.PjField?)null;
                foreach (var field in ProtectedTextFields)
                {
                    if (field != managedType)
                        WriteValue(writer, task.GetField(field));
                }
                writer.Flush();
                result.Add(task.UniqueID, Hash(buffer.ToArray()));
            }
            return result;
        }

        internal void EnableTaskTypes(ManagedMppTaskTypes types, IReadOnlyDictionary<int, string> protectedText)
        {
            VerifyProtectedFields();
            VerifyTaskText(protectedText, CaptureTaskText(project, types));
            TaskTypes = types;
            ProtectedTaskText = protectedText;
        }

        internal static string CaptureTaskLookup(MSP.Project project)
        {
            var app = project.Application;
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
            foreach (var field in TaskTextLookups)
            {
                writer.Write((int)field);
                for (var index = 1; ; index++)
                {
                    // Project reports a missing row as an empty value or a missing-item COM error.
                    var value = ReadLookupValue(app, field, index);
                    writer.Write(value);
                    if (value.Length == 0)
                        break;
                }
            }
            writer.Flush();
            return Hash(buffer.ToArray());
        }

        private static string ReadLookupValue(MSP.Application app, MSP.PjCustomField field, int index)
        {
            const int missingItem = 0x044D;
            const int automationMissingItem = unchecked((int)0x800A044D);
            try { return app.CustomFieldValueListGetItem(field, MSP.PjValueListItem.pjValueListValue, index) ?? string.Empty; }
            catch (COMException error) when (error.HResult == missingItem || error.HResult == automationMissingItem)
            {
                return string.Empty;
            }
        }

        internal string CaptureSavedTaskLookup()
        {
            RequireActive();
            var saved = ReadSavedPlan(CaptureTaskLookup);
            if (!string.Equals(saved, CaptureTaskLookup(project), StringComparison.Ordinal))
                throw new MppTaskLookupChangedException();
            return saved;
        }

        internal void VerifyProtectedFields()
        {
            RequireActive();
            if (ProtectedTaskText != null)
                VerifyTaskText(ProtectedTaskText, CaptureTaskText(project, TaskTypes));
            if (TaskLookupFingerprint != null && !string.Equals(TaskLookupFingerprint, CaptureTaskLookup(project),
                StringComparison.Ordinal))
                throw new MppTaskLookupChangedException();
        }

        internal static void VerifyTaskText(IReadOnlyDictionary<int, string> protectedText,
            IReadOnlyDictionary<int, string> current)
        {
            var changed = protectedText.Keys.Union(current.Keys).Where(uid =>
                !protectedText.TryGetValue(uid, out var expected) ||
                !current.TryGetValue(uid, out var observed) || expected != observed).OrderBy(uid => uid).ToArray();
            if (changed.Length != 0)
                throw new InvalidDataException(
                    $"Текстовые поля задач MPP изменились вне журнала. UID {string.Join(", ", changed)}.");
        }

        public void Rename(string taskId, string title)
        {
            RequireActive();
            var uid = taskIds.Single(entry => entry.Value == taskId).Key;
            var task = ReadMappedTask(uid);
            MutateTask(uid, "Task.Name", title, () => task.Name = title);
        }

        public void SetTaskType(string taskId, string typeId)
        {
            RequireActive();
            var uid = taskIds.Single(entry => entry.Value == taskId).Key;
            if (TaskTypes?.Contains(uid) != true)
                throw new MppTaskTypeMismatchException(uid);
            var task = ReadMappedTask(uid);
            var code = TaskTypes.GetCode(typeId);
            var field = TaskTypes.FieldId;
            MutateTask(uid, TaskFieldAction(field), code, () => task.SetField(field, code));
        }

        internal ManagedTitleDocumentState InitializeVerifiedTaskTypes(TaskTypeSnapshot snapshot)
        {
            var additions = new List<KeyValuePair<string, string>>();
            foreach (var uid in TaskTypes.TaskUids)
            {
                var taskId = taskIds[uid];
                if (!snapshot.Values.TryGetValue(taskId, out var expected))
                    throw new MppTaskTypeMismatchException(uid);
                var before = ReadTaskType(uid);
                if (before == expected)
                    continue;
                if (before != null)
                    throw new MppTaskTypeMismatchException(uid);
                additions.Add(new KeyValuePair<string, string>(taskId, expected));
            }
            var intended = CaptureDraft(project, taskIds, TaskTypes, protectSchedule, expectedTypes: snapshot.Values);
            foreach (var entry in additions)
                SetTaskType(entry.Key, entry.Value);
            var observed = Capture();
            if (observed.Fingerprint != intended.Fingerprint)
                throw new InvalidDataException("Project изменил график при заполнении типов задач из Dinext.");
            return observed;
        }

        internal static string TaskFieldAction(MSP.PjField field)
        {
            if (field == MSP.PjField.pjTaskName)
                return "Task.Name";
            var index = Array.IndexOf(ProtectedTextFields, field);
            return index < 0 ? "Task.Change" : "Task.Text" + (index + 1).ToString(CultureInfo.InvariantCulture);
        }

        private void MutateTask(int uid, string action, string value, Action change)
        {
            allowedTask = uid;
            allowedAction = action;
            allowedValue = value;
            try
            {
                change();
            }
            finally
            {
                allowedTask = null;
                allowedAction = null;
                allowedValue = null;
            }
        }

        public PlanCheckpoint ReadCheckpoint() => ReadCheckpoint(requireCalendar: false);

        internal PlanCheckpoint ReadCheckpoint(bool requireCalendar, bool verifyProtectedFields = true)
        {
            RequireActive();
            if (verifyProtectedFields)
                VerifyProtectedFields();
            var values = MppCheckpointStorage.ReadProperties(planPath, PropertyNames);
            if (values.All(value => value == null))
            {
                VerifyUnsealedCalendar();
                return null;
            }
            if (values[0] != scope.PlanId || values[1] != scopeFingerprint ||
                !Guid.TryParseExact(values[2], "D", out var id) || id == Guid.Empty ||
                string.IsNullOrEmpty(values[3]))
                throw new InvalidDataException("The saved MPP checkpoint does not belong to this managed plan.");

            // Legacy checkpoints have just the journal fingerprint. The next authorized save also seals the calendar.
            var parts = values[3].Split(':');
            if (!requireCalendar && TaskTypes == null && parts.Length == 1 && IsFingerprint(parts[0]))
            {
                VerifyUnsealedCalendar();
                return new PlanCheckpoint(id, parts[0]);
            }
            if (parts.Length != 3 || parts[0] != CheckpointVersion ||
                !IsFingerprint(parts[1]) || !IsFingerprint(parts[2]))
                throw new InvalidDataException("The saved MPP checkpoint has an unknown format.");
            if (parts[2] != CalendarFingerprint)
                throw new MppCalendarChangedException();
            return new PlanCheckpoint(id, parts[1]);
        }

        public static bool HasManagedProperties(string path) =>
            MppCheckpointStorage.ReadProperties(path, PropertyNames).Any(value => value != null);

        private string CheckpointVersion => protectSchedule
            ? TaskTypes == null ? ScheduleCheckpointVersion : TypedScheduleCheckpointVersion
            : TaskTypes == null ? CalendarCheckpointVersion : TaskTypeCheckpointVersion;

        public PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected) => SaveCheckpoint(expected, enableProperties: false);

        internal PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected, bool enableProperties)
        {
            RequireActive();
            RequireOwnResourcePool(project);
            VerifyCalendar();
            VerifyProtectedFields();
            if (protectSchedule && Capture().Fingerprint != expected.Fingerprint)
                throw new InvalidDataException("Расписание в MPP изменилось перед сохранением контрольной точки.");
            if ((bool)Get(project, "RemoveFileProperties"))
            {
                if (!enableProperties)
                    throw new InvalidOperationException("Project is configured to remove the saved checkpoint.");
                project.RemoveFileProperties = false;
            }

            var properties = Get(project, "CustomDocumentProperties");
            var fingerprint = string.Join(":", CheckpointVersion, expected.Fingerprint, CalendarFingerprint);
            var values = new[] { scope.PlanId, scopeFingerprint, expected.Id.ToString("D"), fingerprint };
            for (var index = 0; index < PropertyNames.Length; index++)
                WriteProperty(properties, PropertyNames[index], values[index]);

            saving = true;
            try
            {
                if (!application.FileSave())
                    throw new IOException("Project did not save the managed MPP.");
            }
            finally
            {
                saving = false;
            }
            var observed = ReadCheckpoint(requireCalendar: true);
            if (observed == null || observed.Id != expected.Id || observed.Fingerprint != expected.Fingerprint)
                throw new IOException("Project did not persist the expected MPP checkpoint.");
            if (InterruptAfterSave)
                throw new IOException("Simulated interruption after writing the MPP checkpoint.");
            return observed;
        }

        private void RequireActive()
        {
            if (!Contains(application.ActiveProject) || project.ReadOnly || !File.Exists(planPath))
                throw new InvalidOperationException("Open the linked writable MPP in Project.");
        }

        internal static void RequireOwnResourcePool(MSP.Project project)
        {
            var path = project.FullName;
            var paths = StringComparer.OrdinalIgnoreCase;
            if (!paths.Equals(project.ResourcePoolName, path))
                throw new InvalidDataException("MPP использует общий пул ресурсов. Отключите его перед продолжением.");

            string physicalPath = null;
            foreach (MSP.Project open in project.Application.Projects)
            {
                var poolPath = open?.ResourcePoolName;
                if (!ProjectJournalFiles.IsMppPath(poolPath) || paths.Equals(poolPath, open.FullName))
                    continue;

                if (paths.Equals(poolPath, path) || paths.Equals(ProjectJournalFiles.ResolvePlanPath(poolPath),
                    physicalPath ??= ProjectJournalFiles.ResolvePlanPath(path)))
                    throw new InvalidDataException("Другой открытый MPP использует этот план как общий пул ресурсов. Отключите пул в том проекте.");
            }
        }

        private void VerifyCalendar()
        {
            // Keep the saved fingerprint format. Compare live task calendars in their order at open.
            // The separate schedule fingerprint checks row IDs and outline changes.
            var tasks = project.Tasks.Cast<MSP.Task>().Where(task => task != null)
                .OrderBy(task => calendarTaskOrder.TryGetValue(task.UniqueID, out var index) ? index : int.MaxValue);
            if (MppCalendarFingerprint.Capture(project, tasks) != CalendarFingerprint)
                throw new MppCalendarChangedException();
        }

        private void VerifyUnsealedCalendar()
        {
            if (calendarVerified)
                return;

            // Opening an MPP can mark its view as dirty. Read the calendar from the saved bytes before adopting it.
            if (ReadSavedPlan(MppCalendarFingerprint.Capture) != CalendarFingerprint)
                throw new MppCalendarChangedException();
            calendarVerified = true;
        }

        private T ReadSavedPlan<T>(Func<MSP.Project, T> capture)
        {
            var result = ReadSavedPlan(application, planPath, capture);
            RequireActive();
            return result;
        }

        internal static string ReadArtifactSha256(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var digest = SHA256.Create();
            return BitConverter.ToString(digest.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        internal static T ReadSavedPlan<T>(MSP.Application application, string planPath, Func<MSP.Project, T> capture,
            string expectedContentSha256 = null)
        {
            var originalWindow = application.ActiveWindow;
            var copy = Path.Combine(Path.GetTempPath(), $"Dinext-checkpoint-{Guid.NewGuid():N}.mpp");
            var created = false;
            T result;
            try
            {
                using (var source = new FileStream(planPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    source.CopyTo(target);
                    if (source.Length != target.Length)
                        throw new IOException("MPP изменился во время проверки сохранённой редакции.");
                }

                if (expectedContentSha256 != null && MppCheckpointStorage.ReadContentDigest(copy) != expectedContentSha256)
                    throw new InvalidDataException("MPP изменился после проверки файла в Dinext.");
                if (!application.FileOpenEx(Name: copy, ReadOnly: true, NoAuto: true,
                        openPool: MSP.PjPoolOpen.pjDoNotOpenPool, IgnoreReadOnlyRecommended: true, DoNotLoadFromEnterprise: true))
                    throw new IOException("Project не открыл сохранённую редакцию MPP для проверки.");
                var saved = application.ActiveProject;
                if (!string.Equals(saved?.FullName, copy, StringComparison.OrdinalIgnoreCase) || !saved.ReadOnly)
                    throw new IOException("Project не открыл копию MPP в режиме чтения.");
                result = capture(saved);
            }
            finally
            {
                try
                {
                    if (string.Equals(application.ActiveProject?.FullName, copy, StringComparison.OrdinalIgnoreCase))
                        application.FileCloseEx(Save: MSP.PjSaveType.pjDoNotSave);
                    originalWindow.Activate();
                }
                finally
                {
                    if (created)
                        File.Delete(copy);
                }
            }
            return result;
        }

        private static bool IsFingerprint(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

        public bool CancelCommand(string action, int? uid, object value)
        {
            if (action == "Project.Close")
                return false;
            if (action == "Project.Save")
                return !saving;
            return action != allowedAction || !allowedTask.HasValue || uid != allowedTask ||
                !string.Equals(value as string, allowedValue, StringComparison.Ordinal);
        }

        private static void WriteProperty(object properties, string name, string value)
        {
            var count = Convert.ToInt32(Get(properties, "Count"), CultureInfo.InvariantCulture);
            for (var index = 1; index <= count; index++)
            {
                var property = Get(properties, "Item", index);
                if (string.Equals(Get(property, "Name") as string, name, StringComparison.Ordinal))
                {
                    property.GetType().InvokeMember("Value", BindingFlags.SetProperty, null, property, new object[] { value });
                    return;
                }
            }
            properties.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, properties,
                new object[] { name, false, 4, value, Type.Missing });
        }

        private static object Get(object instance, string name, params object[] arguments) =>
            instance.GetType().InvokeMember(name, BindingFlags.GetProperty, null, instance, arguments);

        private static string Hash(byte[] bytes)
        {
            using var digest = SHA256.Create();
            return BitConverter.ToString(digest.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static void WriteValue(BinaryWriter writer, object value)
        {
            if (value is DateTime date)
                writer.Write(date.ToString("O", CultureInfo.InvariantCulture));
            else
                writer.Write(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        }
    }

    internal sealed class MppTaskLookupChangedException : InvalidOperationException
    {
        internal MppTaskLookupChangedException() : base("project_task_lookup_changed") { }
    }

    internal sealed class MppTaskTypeMismatchException : InvalidOperationException
    {
        internal int TaskUid { get; }

        internal MppTaskTypeMismatchException(int taskUid) : base("project_task_type_mismatch") => TaskUid = taskUid;
    }
}
