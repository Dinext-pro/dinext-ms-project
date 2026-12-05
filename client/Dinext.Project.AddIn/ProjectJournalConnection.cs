using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalConnection
    {
        public ProjectJournalConnection() { }

        public string Site { get; set; }
        public string ProjectId { get; set; }
        public string ProfileId { get; set; }
        public string SiteId { get; set; }
        public string UserId { get; set; }
        public Guid PlanId { get; set; }
        public Dictionary<int, string> TaskIds { get; set; }
        public Dictionary<int, string> CreatedTaskGenerations { get; set; }
        public string Token { get; set; }
        public string CalendarFingerprint { get; set; }
        public Dictionary<int, string> ProtectedTaskText { get; set; }
        public string TaskLookupFingerprint { get; set; }
        public ManagedMppTaskTypes TaskTypes { get; set; }
        public Dictionary<int, string> TypedProtectedTaskText { get; set; }
        public string InitialScheduleFingerprint { get; set; }

        public PlanScope Scope() => new PlanScope(SiteId, UserId, ProjectId, PlanId.ToString("D"));

        public static ProjectJournalConnection Bind(MSP.Project project, string path, string site, string projectId,
            string profileId, string mapping, string token)
        {
            RequireNewBinding(project, path);
            var taskIds = ParseMapping(mapping);
            var local = ManagedMppDocument.CaptureDraft(project, taskIds, protectSchedule: true);
            using var server = new ProjectJournalServer(site, token);
            var current = server.Run(() => server.Client.GetSnapshotAsync(projectId));
            ProjectJournalHost.VerifyTitles(local, current);
            var profile = server.Run(() => server.Client.GetEffectiveProfileAsync(projectId, "managed-plan", profileId));
            var plan = server.Run(() => server.Client.BindPlanAsync(projectId));
            var authorization = server.Run(() => server.Client.GetManagedSnapshotAsync(projectId, plan.PlanId, profile.ProfileId));
            var connection = new ProjectJournalConnection
            {
                Site = new Uri(site).AbsoluteUri, ProjectId = projectId, ProfileId = profile.ProfileId,
                SiteId = authorization.SiteId, UserId = authorization.UserId, PlanId = plan.PlanId,
                TaskIds = taskIds, Token = token,
            };
            connection.PinNewDocument(project, authorization);
            return connection;
        }

        internal void PinNewDocument(MSP.Project project, ManagedPlanSnapshot snapshot)
        {
            ManagedMppDocument.VerifyTaskTypeContext(project, TaskIds, snapshot);
            TaskTypes = ManagedMppTaskTypes.Bind(project, TaskIds, snapshot);
            var initial = ManagedMppDocument.CaptureDraft(project, TaskIds, TaskTypes, protectSchedule: true);
            ProjectJournalHost.VerifyTitles(initial, snapshot.Snapshot);
            CalendarFingerprint = MppCalendarFingerprint.Capture(project);
            ProtectedTaskText = ManagedMppDocument.CaptureTaskText(project);
            TypedProtectedTaskText = TaskTypes == null ? null : ManagedMppDocument.CaptureTaskText(project, TaskTypes);
            TaskLookupFingerprint = ManagedMppDocument.CaptureTaskLookup(project);
            InitialScheduleFingerprint = initial.Fingerprint;
        }

        internal static void RequireNewBinding(MSP.Project project, string path)
        {
            if (project.ReadOnly || !project.Saved || !string.Equals(project.FullName, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Сохраните MPP перед привязкой и откройте его для записи.");
            if (ManagedMppDocument.HasManagedProperties(path))
                throw new InvalidOperationException("У этого MPP есть контрольная точка. Откройте исходный файл с его журналом.");
        }

        private static Dictionary<int, string> ParseMapping(string text)
        {
            var pairs = new Dictionary<int, string>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = line.Split('=');
                if (pair.Length != 2 || !int.TryParse(pair[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ||
                    uid < 1 || string.IsNullOrWhiteSpace(pair[1]) || pairs.ContainsKey(uid) || !ids.Add(pair[1].Trim()))
                    throw new FormatException("Укажите по одному соответствию UID=ID задачи Dinext в каждой строке.");
                pairs.Add(uid, pair[1].Trim());
            }
            if (pairs.Count == 0)
                throw new FormatException("Добавьте соответствия задач.");
            return pairs;
        }
    }

    internal sealed class ProjectJournalServer : IDisposable
    {
        private readonly HttpClient http;
        public ExchangeClient Client { get; }

        public ProjectJournalServer(string site, string token)
        {
            var origin = new Uri(site, UriKind.Absolute);
            var local = origin == new Uri("http://localhost:8000/");
            if (string.IsNullOrWhiteSpace(token))
                throw new FormatException("Введите API-ключ и секрет Dinext.");
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = !origin.IsLoopback })
                { Timeout = TimeSpan.FromSeconds(12) };
            if (local)
                http.DefaultRequestHeaders.Host = "localhost:8000";
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("token", token);
            try
            {
                Client = new ExchangeClient(http, local ? new Uri("http://127.0.0.1:8000/") : origin);
            }
            catch
            {
                http.Dispose();
                throw;
            }
        }

        // Complete HTTP off the Project STA. Callers read and update the native MPP on the STA.
        public T Run<T>(Func<Task<T>> request) => Task.Run(request).GetAwaiter().GetResult();

        public ManagedPlanSnapshot GetSnapshot(ProjectJournalConnection connection)
        {
            var snapshot = Run(() => Client.GetManagedSnapshotAsync(connection.ProjectId, connection.PlanId, connection.ProfileId));
            if (snapshot.SiteId != connection.SiteId || snapshot.UserId != connection.UserId)
                throw new InvalidDataException("Вход выполнен с другим пользователем или на другом сайте Dinext.");
            return snapshot;
        }

        public void Dispose() => http.Dispose();
    }

    internal sealed class ProjectJournalFiles
    {
        private readonly string stem;
        public string PlanPath { get; }
        public string DatabasePath => stem + ".sqlite";
        public string AuthorityPath => stem + ".authority";
        public string LockPath => PlanPath + ".dinext.lock";
        private string ConnectionPath => stem + ".connection";
        private readonly byte[] pathBinding;

        public static bool IsMppPath(string path) =>
            !string.IsNullOrEmpty(path) && Path.IsPathRooted(path) &&
            string.Equals(Path.GetExtension(path), ".mpp", StringComparison.OrdinalIgnoreCase);

        public ProjectJournalFiles(string path)
        {
            if (!IsMppPath(path))
                throw new InvalidOperationException("Откройте сохранённый MPP.");
            PlanPath = Path.GetFullPath(path);
            using var hash = SHA256.Create();
            pathBinding = hash.ComputeHash(Encoding.UTF8.GetBytes(PlanPath.ToUpperInvariant()));
            stem = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Dinext", "Project", "Journal", BitConverter.ToString(pathBinding).Replace("-", ""));
        }

        public bool HasConnection => File.Exists(ConnectionPath);

        internal string TaskDeletionCandidatePath(Guid batchId) => stem + "." + batchId.ToString("N") + ".mpp";

        internal string TaskCreationCandidatePath(Guid batchId, bool mapped = false) =>
            stem + "." + batchId.ToString("N") + (mapped ? ".mapped.mpp" : ".new.mpp");

        public ProjectJournalConnection Load()
        {
            var clear = ProtectedData.Unprotect(File.ReadAllBytes(ConnectionPath), pathBinding, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<ProjectJournalConnection>(clear); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        public void Save(ProjectJournalConnection connection, bool replace)
        {
            var clear = JsonSerializer.SerializeToUtf8Bytes(connection);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(clear, pathBinding, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(clear, 0, clear.Length); }
            Directory.CreateDirectory(Path.GetDirectoryName(stem));
            var temporary = stem + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                if (replace)
                    File.Replace(temporary, ConnectionPath, null);
                else
                    File.Move(temporary, ConnectionPath);
            }
            finally { File.Delete(temporary); }
        }
    }
}
