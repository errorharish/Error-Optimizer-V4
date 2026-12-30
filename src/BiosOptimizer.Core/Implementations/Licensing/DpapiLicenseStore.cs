#nullable enable
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.Implementations.Licensing
{
    public sealed class StoredLicenseRecord
    {
        [JsonPropertyName("licenseKey")]
        public string LicenseKey { get; set; } = string.Empty;

        [JsonPropertyName("pendingRemoteLogout")]
        public bool PendingRemoteLogout { get; set; }

        [JsonPropertyName("savedAtUtc")]
        public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    public interface ILicenseKeyStore
    {
        bool TryLoad(out StoredLicenseRecord? record);
        bool Save(string licenseKey);
        void Clear();
        bool HasSavedKey();
        bool SavePendingRemoteLogout(string? licenseKeyHint = null) => false;
        bool IsPendingRemoteLogout() => TryLoad(out var rec) && rec?.PendingRemoteLogout == true;
    }

    /// <summary>
    /// Stores the customer license key using Windows DPAPI encryption under the resolved
    /// application writable data root (honoring HostIsolation during tests). Never touches
    /// settings.json or logs plaintext keys.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class DpapiLicenseStore : ILicenseKeyStore
    {
        private const byte ScopeCurrentUserMarker = 0x01;
        private const byte ScopeLocalMachineMarker = 0x02;

        private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("ERROR_OPTIMIZER_V4::PWF_DPAPI_V1");
        private readonly string _filePath;
        private readonly DataProtectionScope? _forcedScope;

        public string StorageFilePath => _filePath;

        public DpapiLicenseStore(string? storageDirectoryOverride = null, DataProtectionScope? scopeOverride = null)
        {
            string dir = !string.IsNullOrWhiteSpace(storageDirectoryOverride)
                ? storageDirectoryOverride!
                : AppEnvironment.ResolveWritableDataDirectory("licensing");
            Directory.CreateDirectory(dir);
            _filePath = Path.Combine(dir, "license.dat");
            _forcedScope = scopeOverride;
            TryApplyHardenedAcls(dir, filePath: File.Exists(_filePath) ? _filePath : null);
        }

        public bool HasSavedKey() =>
            File.Exists(_filePath) &&
            TryLoad(out var rec) &&
            rec != null &&
            !rec.PendingRemoteLogout &&
            !string.IsNullOrWhiteSpace(rec.LicenseKey);

        public bool IsPendingRemoteLogout() =>
            File.Exists(_filePath) &&
            TryLoad(out var rec) &&
            rec?.PendingRemoteLogout == true;

        public bool Save(string licenseKey)
        {
            if (string.IsNullOrWhiteSpace(licenseKey))
                return false;

            return WriteRecord(new StoredLicenseRecord
            {
                LicenseKey = licenseKey.Trim(),
                PendingRemoteLogout = false,
                SavedAtUtc = DateTimeOffset.UtcNow
            });
        }

        public bool SavePendingRemoteLogout(string? licenseKeyHint = null) =>
            WriteRecord(new StoredLicenseRecord
            {
                LicenseKey = string.IsNullOrWhiteSpace(licenseKeyHint) ? string.Empty : licenseKeyHint.Trim(),
                PendingRemoteLogout = true,
                SavedAtUtc = DateTimeOffset.UtcNow
            });

        private bool WriteRecord(StoredLicenseRecord record)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(record);
                DataProtectionScope scope = ResolveScope();
                byte[] cipher = ProtectedData.Protect(plain, AppEntropy, scope);

                byte[] framed = new byte[1 + cipher.Length];
                framed[0] = scope == DataProtectionScope.CurrentUser ? ScopeCurrentUserMarker : ScopeLocalMachineMarker;
                Buffer.BlockCopy(cipher, 0, framed, 1, cipher.Length);

                string tmp = _filePath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tmp, framed);
                if (File.Exists(_filePath))
                    File.Replace(tmp, _filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(tmp, _filePath, overwrite: true);

                TryApplyHardenedAcls(dir, _filePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool TryLoad(out StoredLicenseRecord? record)
        {
            record = null;
            try
            {
                if (!File.Exists(_filePath))
                    return false;

                byte[] framed = File.ReadAllBytes(_filePath);
                if (framed.Length <= 1)
                    return false;

                byte marker = framed[0];
                DataProtectionScope scope = marker switch
                {
                    ScopeCurrentUserMarker => DataProtectionScope.CurrentUser,
                    ScopeLocalMachineMarker => DataProtectionScope.LocalMachine,
                    _ => DataProtectionScope.LocalMachine
                };

                byte[] cipher = new byte[framed.Length - 1];
                Buffer.BlockCopy(framed, 1, cipher, 0, cipher.Length);

                byte[] plain = ProtectedData.Unprotect(cipher, AppEntropy, scope);
                record = JsonSerializer.Deserialize<StoredLicenseRecord>(plain);
                return record != null && (!string.IsNullOrWhiteSpace(record.LicenseKey) || record.PendingRemoteLogout);
            }
            catch
            {
                record = null;
                return false;
            }
        }

        public void Clear()
        {
            try
            {
                if (File.Exists(_filePath))
                    File.Delete(_filePath);
            }
            catch { }
        }

        public static string MaskKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return string.Empty;

            string t = key.Trim();
            if (t.Length <= 8)
                return new string('*', Math.Max(4, t.Length - 2)) + t[^Math.Min(2, t.Length)..];

            return $"{t[..4]}{new string('*', t.Length - 8)}{t[^4..]}";
        }

        private DataProtectionScope ResolveScope()
        {
            if (_forcedScope.HasValue)
                return _forcedScope.Value;

            // Use LocalMachine when persisting in machine-shared %ProgramData% so standard and
            // elevated runs on the same device share activation; scope to CurrentUser under LocalAppData.
            string common = HostIsolation.CommonAppData;
            if (!string.IsNullOrWhiteSpace(common) &&
                _filePath.StartsWith(common, StringComparison.OrdinalIgnoreCase))
            {
                return DataProtectionScope.LocalMachine;
            }

            return DataProtectionScope.CurrentUser;
        }

        /// <summary>
        /// Restricts ACLs on the licensing directory and DPAPI blob so other local non-admin
        /// users cannot read or replace a LocalMachine-scoped DPAPI payload, while allowing
        /// SYSTEM, Administrators, and the activating user account to operate cleanly.
        /// </summary>
        private void TryApplyHardenedAcls(string? directoryPath, string? filePath)
        {
            if (ResolveScope() != DataProtectionScope.LocalMachine)
                return;

            try
            {
                var currentUser = WindowsIdentity.GetCurrent().User;
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

                if (!string.IsNullOrWhiteSpace(directoryPath) && Directory.Exists(directoryPath))
                {
                    var dirInfo = new DirectoryInfo(directoryPath);
                    var dirSec = new DirectorySecurity();
                    dirSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    dirSec.AddAccessRule(new FileSystemAccessRule(
                        systemSid,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    dirSec.AddAccessRule(new FileSystemAccessRule(
                        adminsSid,
                        FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                    if (currentUser != null && currentUser != systemSid && currentUser != adminsSid)
                    {
                        dirSec.AddAccessRule(new FileSystemAccessRule(
                            currentUser,
                            FileSystemRights.FullControl,
                            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                            PropagationFlags.None,
                            AccessControlType.Allow));
                    }
                    dirInfo.SetAccessControl(dirSec);
                }

                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    var fileInfo = new FileInfo(filePath);
                    var fileSec = new FileSecurity();
                    fileSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    fileSec.AddAccessRule(new FileSystemAccessRule(
                        systemSid,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                    fileSec.AddAccessRule(new FileSystemAccessRule(
                        adminsSid,
                        FileSystemRights.FullControl,
                        AccessControlType.Allow));
                    if (currentUser != null && currentUser != systemSid && currentUser != adminsSid)
                    {
                        fileSec.AddAccessRule(new FileSystemAccessRule(
                            currentUser,
                            FileSystemRights.FullControl,
                            AccessControlType.Allow));
                    }
                    fileInfo.SetAccessControl(fileSec);
                }
            }
            catch
            {
                // Best-effort under restricted test sandboxes; DPAPI cryptographic protection still applies.
            }
        }
    }
}
