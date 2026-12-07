using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Microsoft.Win32.SafeHandles;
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
        public JournalOAuthTokens OAuth { get; set; }
        public string CalendarFingerprint { get; set; }
        public Dictionary<int, string> ProtectedTaskText { get; set; }
        public string TaskLookupFingerprint { get; set; }
        public ManagedMppTaskTypes TaskTypes { get; set; }
        public Dictionary<int, string> TypedProtectedTaskText { get; set; }
        public string InitialScheduleFingerprint { get; set; }

        public PlanScope Scope() => new PlanScope(SiteId, UserId, ProjectId, PlanId.ToString("D"));

        public static ProjectJournalConnection Bind(MSP.Project project, string path, string site, string projectId,
            string profileId, string mapping, JournalOAuthTokens tokens, JournalOAuthAccount account)
        {
            RequireNewBinding(project, path);
            var taskIds = ParseMapping(mapping);
            var local = ManagedMppDocument.CaptureDraft(project, taskIds, protectSchedule: true);
            var connection = new ProjectJournalConnection
            {
                Site = new Uri(site).AbsoluteUri, ProjectId = projectId, TaskIds = taskIds,
                SiteId = account.SiteId, UserId = account.UserId, OAuth = tokens,
            };
            using var server = new ProjectJournalServer(connection);
            var current = server.Run(() => server.Client.GetSnapshotAsync(projectId));
            ProjectJournalHost.VerifyTitles(local, current);
            var profile = server.Run(() => server.Client.GetEffectiveProfileAsync(projectId, "managed-plan", profileId));
            var plan = server.Run(() => server.Client.BindPlanAsync(projectId));
            connection.ProfileId = profile.ProfileId;
            connection.PlanId = plan.PlanId;
            var authorization = server.GetSnapshot(connection);
            connection.PinNewDocument(project, authorization);
            return connection;
        }

        internal void RequireAccount(JournalOAuthAccount account)
        {
            if (account.SiteId != SiteId || account.UserId != UserId)
                throw new InvalidDataException("Войдите в Dinext на том же сайте под учётной записью владельца журнала.");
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
        private readonly ProjectJournalConnection connection;
        private readonly ProjectJournalFiles files;
        private readonly Func<bool> probeBlocksTransport;
        public ExchangeClient Client { get; }

        public ProjectJournalServer(ProjectJournalConnection connection, ProjectJournalFiles files = null,
            TimeSpan? timeout = null, Func<bool> probeBlocksTransport = null)
        {
            this.connection = connection;
            this.files = files;
            this.probeBlocksTransport = probeBlocksTransport;
            var origin = new Uri(connection.Site, UriKind.Absolute);
            var local = origin == new Uri("http://localhost:8000/");
            http = CreateHttp(origin, timeout);
            if (local)
                http.DefaultRequestHeaders.Host = "localhost:8000";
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

        internal static HttpClient CreateHttp(Uri site, TimeSpan? timeout = null) =>
            new HttpClient(new HttpClientHandler
                { AllowAutoRedirect = false, UseCookies = false, UseProxy = !site.IsLoopback })
            { Timeout = timeout ?? TimeSpan.FromSeconds(12) };

        // Complete HTTP off the Project STA. Callers read and update the native MPP on the STA.
        public T Run<T>(Func<Task<T>> request)
        {
            if (probeBlocksTransport?.Invoke() == true)
                throw new HttpRequestException("The acceptance probe has no network access.");
            return Task.Run(async () =>
            {
                await AuthorizeAsync().ConfigureAwait(false);
                return await request().ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }

        private async Task AuthorizeAsync()
        {
            var current = connection.OAuth;
            if (current == null || string.IsNullOrWhiteSpace(current.AccessToken))
                throw new ExchangeException(401, "journal_oauth_required");

            if (current.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddSeconds(30))
            {
                var origin = new Uri(connection.Site);
                using var oauthHttp = CreateHttp(origin);
                var oauth = new JournalOAuthClient(oauthHttp, origin);
                var renewed = await oauth.RefreshAsync(current.RefreshToken).ConfigureAwait(false);
                var account = await oauth.GetAccountAsync(renewed.AccessToken).ConfigureAwait(false);
                connection.RequireAccount(account);
                connection.OAuth = renewed;
                try { files?.Save(connection, replace: true); }
                catch
                {
                    connection.OAuth = current;
                    throw;
                }
                current = renewed;
            }
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        }

        public ManagedPlanSnapshot GetSnapshot(ProjectJournalConnection connection, bool includeAssignmentOptions = false)
        {
            var snapshot = Run(() => Client.GetManagedSnapshotAsync(connection.ProjectId, connection.PlanId,
                includeAssignmentOptions, connection.ProfileId));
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
        private readonly string bindingPath;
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
            bindingPath = PlanPath;
            using var hash = SHA256.Create();
            pathBinding = hash.ComputeHash(Encoding.UTF8.GetBytes(bindingPath.ToUpperInvariant()));
            stem = JournalStem(pathBinding);

            // Keep the existing entropy and location for every previously bound path.
            if (!HasConnection)
            {
                bindingPath = ResolvePlanPath(PlanPath);
                if (!string.Equals(bindingPath, PlanPath, StringComparison.OrdinalIgnoreCase))
                {
                    pathBinding = hash.ComputeHash(Encoding.UTF8.GetBytes(bindingPath.ToUpperInvariant()));
                    stem = JournalStem(pathBinding);
                }
            }
        }

        public bool HasConnection => File.Exists(ConnectionPath);

        internal void RequireOriginalPath()
        {
            if (!string.Equals(bindingPath, PlanPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Для работы с журналом откройте исходный MPP по пути {bindingPath}.");
        }

        private static string JournalStem(byte[] key) =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Dinext", "Project", "Journal", BitConverter.ToString(key).Replace("-", ""));

        internal static string ResolvePlanPath(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buffer = new StringBuilder(512);
                var length = GetFinalPathNameByHandle(file.SafeFileHandle, buffer, (uint)buffer.Capacity, 0);
                if (length >= buffer.Capacity && length <= 32768)
                {
                    buffer = new StringBuilder((int)length);
                    length = GetFinalPathNameByHandle(file.SafeFileHandle, buffer, (uint)buffer.Capacity, 0);
                }
                if (length == 0 || length >= buffer.Capacity)
                    return path;

                var original = buffer.ToString();
                if (original.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    original = @"\\" + original.Substring(8);
                else if (original.StartsWith(@"\\?\", StringComparison.Ordinal))
                    original = original.Substring(4);
                return IsMppPath(original) ? original : path;
            }
            catch (IOException) { return path; }
            catch (UnauthorizedAccessException) { return path; }
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        internal string TaskDeletionCandidatePath(Guid batchId) => stem + "." + batchId.ToString("N") + ".mpp";

        internal string TaskCreationCandidatePath(Guid batchId, bool mapped = false) =>
            stem + "." + batchId.ToString("N") + (mapped ? ".mapped.mpp" : ".new.mpp");

        internal string AssignmentCandidatePath(Guid batchId) => stem + "." + batchId.ToString("N") + ".assignment.mpp";

        public ProjectJournalConnection Load()
        {
            RequireOriginalPath();
            var clear = ProtectedData.Unprotect(File.ReadAllBytes(ConnectionPath), pathBinding, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<ProjectJournalConnection>(clear); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        public void Save(ProjectJournalConnection connection, bool replace)
        {
            RequireOriginalPath();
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
