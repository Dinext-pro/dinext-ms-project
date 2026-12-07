using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Microsoft.Win32.SafeHandles;
using MSP = Microsoft.Office.Interop.MSProject;

namespace Dinext.Project.AddIn
{
    internal sealed class ProjectJournalConnection
    {
        private static readonly Regex ReleaseName = new Regex(@"\Ainternal-schedule-([0-9a-f-]{36})(?: \([0-9]+\))?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
        public string InitialArtifactSha256 { get; set; }
        public string InitialContentSha256 { get; set; }
        public Guid? InitialScheduleRevisionId { get; set; }
        [JsonPropertyName("DurationScheduleRevisionId")]
        public Guid? AppliedScheduleRevisionId { get; set; }
        public bool AssignmentResourcesVerified { get; set; }

        internal Guid? CurrentScheduleRevisionId => AppliedScheduleRevisionId ?? InitialScheduleRevisionId;

        public PlanScope Scope() => new PlanScope(SiteId, UserId, ProjectId, PlanId.ToString("D"));

        internal bool OwnsSamePlan(ProjectJournalConnection other) =>
            Site == other.Site && SiteId == other.SiteId && UserId == other.UserId &&
            ProjectId == other.ProjectId && PlanId == other.PlanId;

        public static ProjectJournalConnection BindExport(MSP.Project project, string path, string site,
            JournalOAuthTokens tokens, JournalOAuthAccount account)
        {
            RequireNewBinding(project, path, requireSaved: false);
            var connection = new ProjectJournalConnection
            {
                Site = new Uri(site).AbsoluteUri,
                SiteId = account.SiteId, UserId = account.UserId, OAuth = tokens,
            };
            using var server = new ProjectJournalServer(connection);
            var observedSha256 = ManagedMppDocument.ReadArtifactSha256(path);
            var observedContentSha256 = MppCheckpointStorage.ReadOpenContentDigest(path);
            var filename = ReleaseName.Match(Path.GetFileNameWithoutExtension(path));
            var releaseId = Guid.TryParseExact(filename.Groups[1].Value, "D", out var release) ? release : (Guid?)null;
            var source = server.Run(() => server.Client.ResolveWorkingMppAsync(
                observedSha256, releaseId, contentSha256: observedContentSha256));
            var contentSha256 = source.ContentSha256 ??
                MppCheckpointStorage.ReadContentDigest(server.Run(() => server.Client.DownloadWorkingMppReferenceAsync(source.ArtifactSha256)));
            connection.BindIssuedFile(project, path, server, source, contentSha256);
            return connection;
        }

        internal (ProjectJournalConnection Binding, ManagedPlanSnapshot Snapshot) BindCurrentExport(
            MSP.Project project, string path, ProjectJournalServer server, WorkingMppSource source, string contentSha256)
        {
            RequireNewBinding(project, path, requireSaved: false);
            if (source.ProjectId != ProjectId || source.ContentSha256 != null && source.ContentSha256 != contentSha256)
                throw new ExchangeException(409, "duration_conflict_source_mismatch");
            var binding = new ProjectJournalConnection
            {
                Site = Site, SiteId = SiteId, UserId = UserId, PlanId = PlanId, ProfileId = ProfileId,
            };
            return (binding, binding.BindIssuedFile(project, path, server, source, contentSha256));
        }

        private ManagedPlanSnapshot BindIssuedFile(MSP.Project project, string path, ProjectJournalServer server,
            WorkingMppSource source, string contentSha256)
        {
            InitialArtifactSha256 = source.ArtifactSha256;
            InitialContentSha256 = contentSha256;
            RequireInitialContent(path);
            ProjectId = source.ProjectId;
            InitialScheduleRevisionId = source.ScheduleRevisionId;
            if (PlanId == Guid.Empty)
                PlanId = server.Run(() => server.Client.BindPlanAsync(source.ProjectId)).PlanId;
            var authorization = server.GetSnapshot(this);
            RequireInitialRevision(source, authorization);
            ProfileId = authorization.EffectiveProfile.ProfileId;
            var savedState = ManagedMppDocument.ReadSavedPlan(project.Application, path, saved =>
            {
                var tasks = saved.Tasks.Cast<MSP.Task>().Where(task => task != null).OrderBy(task => task.ID).ToArray();
                if (tasks.Length != source.TaskIds.Count)
                    throw new InvalidDataException("Состав задач MPP отличается от проверенной выдачи.");
                TaskIds = tasks.Select((task, row) => new { task.UniqueID, TaskId = source.TaskIds[row] })
                    .ToDictionary(pair => pair.UniqueID, pair => pair.TaskId);
                var resourceUids = saved.Resources.Cast<MSP.Resource>().Where(resource => resource != null)
                    .OrderBy(resource => resource.ID).Select(resource => resource.UniqueID);
                AssignmentResourcesVerified = resourceUids.SequenceEqual(source.ResourceUids);
                return PinNewDocument(saved, authorization, fromVerifiedExport: true);
            }, InitialContentSha256);
            var current = ManagedMppDocument.CaptureDraft(project, TaskIds, protectSchedule: true);
            ProjectJournalHost.VerifyTitles(current, authorization.Snapshot);
            ManagedMppDocument.VerifyTaskText(ProtectedTaskText, ManagedMppDocument.CaptureTaskText(project));
            if (current.Fingerprint != savedState.Fingerprint ||
                MppCalendarFingerprint.Capture(project) != CalendarFingerprint ||
                ManagedMppDocument.CaptureTaskLookup(project) != TaskLookupFingerprint)
                throw new InvalidDataException("Открытый график отличается от выданного MPP. Заново откройте скачанный файл.");
            return authorization;
        }

        internal void RequireInitialRevision(WorkingMppSource source, ManagedPlanSnapshot snapshot)
        {
            if (source.ProjectId != ProjectId || source.ScheduleRevisionId != InitialScheduleRevisionId ||
                source.SourceRevision != snapshot.Snapshot.Revision)
                throw new ExchangeException(409, "working_mpp_stale");
            if (!snapshot.CanWriteProject)
                throw new ExchangeException(403, "forbidden");
        }

        internal void RequireInitialContent(string path)
        {
            if (MppCheckpointStorage.ReadOpenContentDigest(path) != InitialContentSha256)
                throw new InvalidDataException("Сохранённый график отличается от выданного MPP. Заново скачайте файл из Dinext.");
        }

        internal void RequireAccount(JournalOAuthAccount account)
        {
            if (account.SiteId != SiteId || account.UserId != UserId)
                throw new InvalidDataException("Войдите в Dinext на том же сайте под учётной записью владельца журнала.");
        }

        internal ManagedTitleDocumentState PinNewDocument(MSP.Project project, ManagedPlanSnapshot snapshot,
            bool fromVerifiedExport = false)
        {
            if (fromVerifiedExport)
                TaskTypes = ManagedMppTaskTypes.Describe(TaskIds, snapshot);
            else
            {
                ManagedMppDocument.VerifyTaskTypeContext(project, TaskIds, snapshot);
                TaskTypes = ManagedMppTaskTypes.Bind(project, TaskIds, snapshot);
            }
            var initial = ManagedMppDocument.CaptureDraft(project, TaskIds, fromVerifiedExport ? null : TaskTypes, protectSchedule: true);
            ProjectJournalHost.VerifyTitles(initial, snapshot.Snapshot);
            CalendarFingerprint = MppCalendarFingerprint.Capture(project);
            ProtectedTaskText = ManagedMppDocument.CaptureTaskText(project);
            TypedProtectedTaskText = TaskTypes == null ? null : ManagedMppDocument.CaptureTaskText(project, TaskTypes);
            TaskLookupFingerprint = ManagedMppDocument.CaptureTaskLookup(project);
            InitialScheduleFingerprint = initial.Fingerprint;
            return initial;
        }

        internal static void RequireNewBinding(MSP.Project project, string path, bool requireSaved = true)
        {
            if (project.ReadOnly || (requireSaved && !project.Saved) ||
                !string.Equals(project.FullName, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Сохраните MPP перед привязкой и откройте его для записи.");
            if (ManagedMppDocument.HasManagedProperties(path))
                throw new InvalidOperationException("У этого MPP есть контрольная точка. Откройте исходный файл с его журналом.");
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

        internal string DurationCandidatePath(Guid batchId) => stem + "." + batchId.ToString("N") + ".duration.mpp";

        internal string TaskMoveCandidatePath(Guid batchId) => stem + "." + batchId.ToString("N") + ".move.mpp";

        internal string DurationCurrentPath(Guid resolutionId) => stem + "." + resolutionId.ToString("N") + ".current.mpp";

        internal string DurationBindingPath(Guid resolutionId) => stem + "." + resolutionId.ToString("N") + ".current.connection";

        public ProjectJournalConnection Load() => LoadBinding(ConnectionPath, pathBinding);

        internal ProjectJournalConnection LoadDurationBinding(Guid resolutionId) =>
            LoadBinding(DurationBindingPath(resolutionId), DurationBindingEntropy(resolutionId));

        internal void SaveDurationBinding(Guid resolutionId, ProjectJournalConnection current)
        {
            if (current.OAuth != null)
                throw new ArgumentException("The recovery binding must exclude OAuth tokens.", nameof(current));
            SaveBinding(current, DurationBindingPath(resolutionId), DurationBindingEntropy(resolutionId), replace: false);
        }

        private byte[] DurationBindingEntropy(Guid resolutionId) => pathBinding.Concat(resolutionId.ToByteArray()).ToArray();

        private ProjectJournalConnection LoadBinding(string path, byte[] entropy)
        {
            RequireOriginalPath();
            var clear = ProtectedData.Unprotect(File.ReadAllBytes(path), entropy, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<ProjectJournalConnection>(clear); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        internal bool MayRetryInitialBinding(ProjectJournalConnection connection) =>
            connection?.InitialArtifactSha256 != null && !ManagedMppDocument.HasManagedProperties(PlanPath);

        internal bool TryRetryInitialBinding(MSP.Project project, ProjectJournalConnection previous,
            JournalOAuthTokens tokens, JournalOAuthAccount account)
        {
            if (!MayRetryInitialBinding(previous))
                return false;
            using var lease = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var stored = Load();
            stored.RequireAccount(account);
            if (!MayRetryInitialBinding(stored))
                return false;
            if (File.Exists(DatabasePath))
            {
                VstoSqlite.Initialize();
                if (new ScopedJournal(DatabasePath, stored.Scope()).IsInitialized)
                    return false;
            }
            var rebound = ProjectJournalConnection.BindExport(project, PlanPath, stored.Site, tokens, account);
            if (rebound.PlanId != stored.PlanId || rebound.ProjectId != stored.ProjectId)
                throw new InvalidOperationException("Откройте MPP другого проекта в отдельном файле.");
            Save(rebound, replace: true);
            return true;
        }

        public void Save(ProjectJournalConnection connection, bool replace) =>
            SaveBinding(connection, ConnectionPath, pathBinding, replace);

        private void SaveBinding(ProjectJournalConnection connection, string path, byte[] entropy, bool replace)
        {
            RequireOriginalPath();
            var clear = JsonSerializer.SerializeToUtf8Bytes(connection);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(clear, entropy, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(clear, 0, clear.Length); }
            Directory.CreateDirectory(Path.GetDirectoryName(stem));
            var temporary = stem + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(encrypted, 0, encrypted.Length);
                    output.Flush(flushToDisk: true);
                }
                if (replace)
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }
    }
}
