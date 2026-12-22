using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Dinext.Project.Protocol;
using Dinext.Project.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Dinext.Project.AddIn
{
    internal sealed class WindowsManagedAuthority
    {
        private const string BootKeyPath = @"Software\Dinext.Project.OfflineAuthorityBoot";
        private const string BootKeyValue = "Key";
        private const int KeyLength = 32;
        private const int TagLength = 32;
        private const int CacheVersion = 1;
        private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Dinext.Project.ManagedAuthority.v1");
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        };
        private readonly string cachePath;

        internal WindowsManagedAuthority(string cachePath) => this.cachePath = Path.GetFullPath(cachePath);

        internal static VerifiedServerClock CreateClock() => new VerifiedServerClock(ReadUptime);

        internal bool Persist(ScopedJournal journal, ManagedTitleWorkflow workflow, ManagedPlanSnapshot snapshot,
            VerifiedServerClock clock)
        {
            try
            {
                if (!SameScope(ManagedTitleWorkflow.ScopeFor(snapshot), workflow.Policy.Scope) ||
                    !clock.TryGetAnchorTimestamp(snapshot.ServerTime, out var timestamp))
                    return false;
                var generation = journal.ReadManagedAuthorityGeneration(workflow.Policy, snapshot.ServerTime, clock);
                var bootKey = GetOrCreateBootKey();
                if (bootKey == null)
                    return false;
                try
                {
                    var record = new CacheRecord
                    {
                        Version = CacheVersion, Generation = generation, AnchorTicks = timestamp.Ticks, Snapshot = snapshot,
                    };
                    WriteAtomically(Protect(record, bootKey));
                    return true;
                }
                finally { Array.Clear(bootKey, 0, bootKey.Length); }
            }
            catch (Exception error) when (IsCacheFailure(error)) { return false; }
        }

        internal bool TryRestore(ScopedJournal journal, PlanScope expectedScope, out ManagedPlanSnapshot snapshot,
            out ManagedTitleWorkflow workflow, string expectedProfileId = null) =>
            TryRestore(journal, expectedScope, out snapshot, out workflow, out _, expectedProfileId);

        internal bool TryRestore(ScopedJournal journal, PlanScope expectedScope, out ManagedPlanSnapshot snapshot,
            out ManagedTitleWorkflow workflow, out string reason, string expectedProfileId = null, bool enableTaskType = false)
        {
            snapshot = null;
            workflow = null;
            reason = "offline_cache_invalid";
            try
            {
                var payload = File.ReadAllBytes(cachePath);
                var bootKey = ReadBootKey();
                if (bootKey == null)
                {
                    reason = "offline_boot_unverified";
                    return false;
                }

                CacheRecord record;
                try { record = Unprotect(payload, bootKey); }
                finally { Array.Clear(bootKey, 0, bootKey.Length); }
                if (record == null || record.Version != CacheVersion || !record.Generation.HasValue ||
                    !record.AnchorTicks.HasValue || record.Snapshot == null)
                    return false;

                var cached = record.Snapshot;
                if (!SameScope(ManagedTitleWorkflow.ScopeFor(cached), expectedScope) ||
                    (expectedProfileId != null && cached.EffectiveProfile?.ProfileId != expectedProfileId))
                {
                    reason = "offline_cache_scope_mismatch";
                    return false;
                }

                var clock = CreateClock();
                if (!clock.TryRestoreServerTime(cached.ServerTime, TimeSpan.FromTicks(record.AnchorTicks.Value)))
                {
                    reason = "clock_unverified";
                    return false;
                }

                var restored = new ManagedTitleWorkflow(journal, cached, clock, enableTaskType);
                journal.VerifyOfflineManagedAuthority(restored.Policy, cached.ServerTime, record.Generation.Value, clock);
                snapshot = cached;
                workflow = restored;
                reason = null;
                return true;
            }
            catch (FileNotFoundException) { reason = "offline_cache_missing"; return false; }
            catch (DirectoryNotFoundException) { reason = "offline_cache_missing"; return false; }
            catch (JournalException error) { reason = error.Code; return false; }
            catch (Exception error) when (IsCacheFailure(error)) { return false; }
        }

        private static byte[] Protect(CacheRecord record, byte[] bootKey)
        {
            var clear = JsonSerializer.SerializeToUtf8Bytes(record, Json);
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(clear, Purpose, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(clear, 0, clear.Length); }

            using var mac = new HMACSHA256(bootKey);
            var tag = mac.ComputeHash(encrypted);
            var payload = new byte[TagLength + encrypted.Length];
            Buffer.BlockCopy(tag, 0, payload, 0, TagLength);
            Buffer.BlockCopy(encrypted, 0, payload, TagLength, encrypted.Length);
            return payload;
        }

        private static CacheRecord Unprotect(byte[] payload, byte[] bootKey)
        {
            if (payload.Length <= TagLength)
                return null;
            using var mac = new HMACSHA256(bootKey);
            var encryptedLength = payload.Length - TagLength;
            var tag = mac.ComputeHash(payload, TagLength, encryptedLength);
            var difference = 0;
            for (var index = 0; index < TagLength; index++)
                difference |= tag[index] ^ payload[index];
            if (difference != 0)
                return null;

            var encrypted = new byte[encryptedLength];
            Buffer.BlockCopy(payload, TagLength, encrypted, 0, encryptedLength);
            var clear = ProtectedData.Unprotect(encrypted, Purpose, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<CacheRecord>(clear, Json); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        private void WriteAtomically(byte[] payload)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
            var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(payload, 0, payload.Length);
                    file.Flush(flushToDisk: true);
                }
                if (File.Exists(cachePath))
                    File.Replace(temporary, cachePath, null);
                else
                    File.Move(temporary, cachePath);
            }
            finally { File.Delete(temporary); }
        }

        private static byte[] ReadBootKey()
        {
            using var key = Registry.CurrentUser.OpenSubKey(BootKeyPath);
            return ReadBootKey(key);
        }

        private static byte[] ReadBootKey(RegistryKey key) =>
            key?.GetValue(BootKeyValue) is byte[] value && value.Length == KeyLength ? value : null;

        private static byte[] GetOrCreateBootKey()
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User == null)
                return null;
            using var mutex = new Mutex(false, @"Global\Dinext.Project.OfflineAuthority." + identity.User.Value);
            bool acquired;
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                return null;

            try
            {
                // Windows removes the key when it unloads the user hive, including at restart.
                using var key = Registry.CurrentUser.CreateSubKey(BootKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree,
                    RegistryOptions.Volatile);
                if (key == null)
                    return null;
                var existing = ReadBootKey(key);
                if (existing != null)
                    return existing;
                var secret = new byte[KeyLength];
                using (var random = RandomNumberGenerator.Create())
                    random.GetBytes(secret);
                key.SetValue(BootKeyValue, secret, RegistryValueKind.Binary);
                return secret;
            }
            finally { mutex.ReleaseMutex(); }
        }

        private static bool IsCacheFailure(Exception error) =>
            error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
            error is CryptographicException || error is JsonException || error is ArgumentException ||
            error is FormatException || error is JournalException || error is ExchangeException ||
            error is SqliteException || error is NotSupportedException || error is WaitHandleCannotBeOpenedException;

        private static bool SameScope(PlanScope first, PlanScope second) =>
            first.Site == second.Site && first.User == second.User && first.ProjectId == second.ProjectId && first.PlanId == second.PlanId;

        private static TimeSpan ReadUptime() => TimeSpan.FromTicks(checked((long)GetTickCount64() * TimeSpan.TicksPerMillisecond));

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        private sealed class CacheRecord
        {
            public CacheRecord() { }

            public int Version { get; set; }
            public Guid? Generation { get; set; }
            public long? AnchorTicks { get; set; }
            public ManagedPlanSnapshot Snapshot { get; set; }
        }
    }
}
