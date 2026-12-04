using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ManagedMppDocument
        : IManagedTitleDocument, IDisposable
    {
        private static readonly string[] PropertyNames =
            { "DinextPlanId", "DinextCheckpointScope", "DinextCheckpointId", "DinextCheckpointFingerprint" };

        private readonly MSP.Application application;
        private readonly MSP.Project project;
        private readonly string planPath;
        private readonly PlanScope scope;
        private readonly string scopeFingerprint;
        private readonly IReadOnlyDictionary<int, string> taskIds;
        private readonly ProjectEventTrace events;
        private int? allowedTask;
        private string allowedTitle;
        private bool saving;
        internal bool InterruptAfterSave { get; set; }

        public ManagedMppDocument(MSP.Application application, TraceScenario scenario,
            PlanScope scope, IReadOnlyDictionary<int, string> taskIds)
            : this(application, scenario.PlanPath, scope, taskIds)
        {
            events = new ProjectEventTrace(application, scenario, Contains, CancelCommand);
        }

        public ManagedMppDocument(MSP.Application application, string path, PlanScope scope,
            IReadOnlyDictionary<int, string> taskIds)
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
            if (taskIds.Count == 0 || taskIds.Values.Distinct(StringComparer.Ordinal).Count() != taskIds.Count)
                throw new ArgumentException("The journal requires a one-to-one native task mapping.", nameof(taskIds));
        }

        public bool Contains(MSP.Project candidate) =>
            ProjectEventTrace.SameComIdentity(project, candidate) &&
            string.Equals(Path.GetFullPath(candidate.FullName), planPath, StringComparison.OrdinalIgnoreCase);

        public void Dispose() => events?.Dispose();

        public ManagedTitleDocumentState Capture()
        {
            RequireActive();
            return CaptureDraft(project, taskIds);
        }

        internal static ManagedTitleDocumentState CaptureDraft(MSP.Project project, IReadOnlyDictionary<int, string> taskIds)
        {
            if (project.Resources.Count != 0)
                throw new InvalidOperationException("The title journal requires a plan with no resources.");

            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true));
            foreach (MSP.Task task in project.Tasks)
            {
                if (task == null)
                    continue;
                var uid = task.UniqueID;
                if (!taskIds.TryGetValue(uid, out var id) || !(task.Manual is bool manual && manual) || task.OutlineLevel != 1 ||
                    task.Assignments.Count != 0 || !string.IsNullOrEmpty(task.Predecessors))
                    throw new InvalidOperationException("The title journal requires mapped manual leaf tasks without links.");

                titles.Add(id, task.Name);
                writer.Write(uid);
                writer.Write(task.ID);
                writer.Write(id);
                WriteValue(writer, task.Start);
                WriteValue(writer, task.Finish);
                WriteValue(writer, task.Duration);
                WriteValue(writer, task.Work);
                WriteValue(writer, task.ActualWork);
                WriteValue(writer, task.BaselineStart);
                WriteValue(writer, task.BaselineFinish);
                WriteValue(writer, task.ConstraintType);
                WriteValue(writer, task.ConstraintDate);
                WriteValue(writer, task.Text8);
            }
            if (titles.Count != taskIds.Count)
                throw new InvalidOperationException("The native tasks differ from the configured mapping.");
            writer.Flush();
            // This is a digest of the fields monitored by the title journal.
            return new ManagedTitleDocumentState(Hash(buffer.ToArray()), titles);
        }

        public void Rename(string taskId, string title)
        {
            RequireActive();
            var uid = taskIds.Single(entry => entry.Value == taskId).Key;
            var task = project.Tasks.get_UniqueID(uid);
            allowedTask = uid;
            allowedTitle = title;
            try
            {
                task.Name = title;
            }
            finally
            {
                allowedTask = null;
                allowedTitle = null;
            }
        }

        public PlanCheckpoint ReadCheckpoint()
        {
            RequireActive();
            var values = MppCheckpointStorage.ReadProperties(planPath, PropertyNames);
            if (values.All(value => value == null))
                return null;
            if (values[0] != scope.PlanId || values[1] != scopeFingerprint ||
                !Guid.TryParseExact(values[2], "D", out var id) || id == Guid.Empty ||
                values[3] == null || values[3].Length != 64 || !values[3].All(Uri.IsHexDigit))
                throw new InvalidDataException("The saved MPP checkpoint does not belong to this managed plan.");
            return new PlanCheckpoint(id, values[3]);
        }

        public static bool HasManagedProperties(string path) =>
            MppCheckpointStorage.ReadProperties(path, PropertyNames).Any(value => value != null);

        public PlanCheckpoint SaveCheckpoint(PlanCheckpoint expected)
        {
            RequireActive();
            if ((bool)Get(project, "RemoveFileProperties"))
                throw new InvalidOperationException("Project is configured to remove the saved checkpoint.");

            var properties = Get(project, "CustomDocumentProperties");
            var values = new[] { scope.PlanId, scopeFingerprint, expected.Id.ToString("D"), expected.Fingerprint };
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
            var observed = ReadCheckpoint();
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

        public bool CancelCommand(string action, int? uid, object value)
        {
            if (action == "Project.Close")
                return false;
            if (action == "Project.Save")
                return !saving;
            return action != "Task.Name" || !allowedTask.HasValue || uid != allowedTask ||
                !(value is string proposed) || !string.Equals(proposed, allowedTitle, StringComparison.Ordinal);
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
}
