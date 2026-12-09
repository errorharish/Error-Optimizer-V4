using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BiosOptimizer.Safety
{
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public enum ReleaseIntegrityStatus
    {
        Verified = 0,
        SkippedNotEnforced = 1,
        ManifestMissing = 2,
        ManifestInvalidFormat = 3,
        ManifestSignatureInvalid = 4,
        FileMissing = 5,
        FileHashMismatch = 6,
        ForbiddenArtifactPresent = 7,
        Error = 8
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public enum AuthenticodeStatus
    {
        Trusted = 0,
        Unsigned = 1,
        UntrustedOrInvalid = 2,
        NotFound = 3,
        Error = 4
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class ReleaseIntegrityEntry
    {
        public string RelativePath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long Size { get; set; }
        public bool Required { get; set; } = true;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class ReleaseIntegrityManifest
    {
        public string Product { get; set; } = "ERROR OPTIMIZER V4";
        public string Version { get; set; } = string.Empty;
        public string GeneratedUtc { get; set; } = string.Empty;
        public string RootRole { get; set; } = string.Empty;
        public List<ReleaseIntegrityEntry> Files { get; set; } = new();
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class IntegrityVerificationReport
    {
        public bool IsIntegrityVerified { get; set; }
        public bool IsCryptographicallyVerified { get; set; }
        public bool IsEnforced { get; set; }
        public ReleaseIntegrityStatus Status { get; set; }
        public string RootDirectory { get; set; } = string.Empty;
        public int VerifiedFileCount { get; set; }
        public List<string> Violations { get; } = new();
        public AuthenticodeStatus AuthenticodeHostStatus { get; set; } = AuthenticodeStatus.NotFound;
        public AuthenticodeStatus AuthenticodeServiceStatus { get; set; } = AuthenticodeStatus.NotFound;
        public string AuthenticodeSummary { get; set; } = string.Empty;
        public string DiagnosticSummary { get; set; } = string.Empty;
    }

    /// <summary>
    /// Verifies RSA-SHA256 signed release integrity manifests, forbidden debug artifacts,
    /// and Windows Authenticode trust status without modifying or deleting user data.
    /// Contains ONLY the RSA-2048 public verification key.
    /// </summary>
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public static class ApplicationIntegrityGuard
    {
        public const string DefaultManifestFileName = "release_integrity.json";
        public const string DefaultSignatureFileName = "release_integrity.sig";
        public const string EnforcementMetadataKey = "EO_ReleaseIntegrityEnforced";

        public const string PublicManifestKeyXml =
            "<RSAKeyValue><Modulus>2ft0nuuBuNjRfYhyH/GNKvArN0Hg4utbznCr7dpQ4WuPhDjJDsrk0CJVjFAFvgEd4edUe37khReL+62o2l8jrER3tKX3vny05NMUl3kIcQSeWrBy9nQZ9EWUqP4oaph1eQnf9Cf8YyjaxEVLuz9EiDxjtIAnfHOzJh2JRZ2AgMyU+BKtLoCMXqsK+j924Lxfo9eqt0EuBfXzzzrtvWTSR5YttSVm2kcnwEL1NB9JQRDhZKoKWJ5/9lZdv+loTaEiugrF6f/tD14GCbKPxvaJniR5L9q+kHzMdiDaCtY+7eWT340xtc5zvuqHznHEQE4YZKkJTD58KzubS2XbP7SWsQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        private static readonly JsonSerializerOptions SafeManifestJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            MaxDepth = 32,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        };

        private static readonly object CacheLock = new();
        private static IntegrityVerificationReport? _cachedProcessReport;

        public static bool IsReleaseIntegrityEnforced(Assembly? targetAssembly = null)
        {
            var assemblies = new List<Assembly>();
            if (targetAssembly != null)
            {
                assemblies.Add(targetAssembly);
            }
            else
            {
                var entry = Assembly.GetEntryAssembly();
                if (entry != null) assemblies.Add(entry);
                assemblies.Add(typeof(ApplicationIntegrityGuard).Assembly);
            }

            foreach (var asm in assemblies)
            {
                foreach (var attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
                {
                    if (string.Equals(attr.Key, EnforcementMetadataKey, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(attr.Value, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public static IntegrityVerificationReport VerifyCurrentProcessReleaseIntegrity(bool forceRefresh = false)
        {
            if (!forceRefresh)
            {
                lock (CacheLock)
                {
                    if (_cachedProcessReport != null)
                    {
                        return _cachedProcessReport;
                    }
                }
            }

            string baseDir = ResolveCurrentExecutableDirectory();
            bool enforced = IsReleaseIntegrityEnforced();
            var report = VerifyInstallationIntegrity(baseDir, enforced);

            lock (CacheLock)
            {
                _cachedProcessReport = report;
            }

            return report;
        }

        public static void ClearProcessCache()
        {
            lock (CacheLock)
            {
                _cachedProcessReport = null;
            }
        }

        public static string ResolveCurrentExecutableDirectory()
        {
            try
            {
                string? processPath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(processPath))
                {
                    string? dir = Path.GetDirectoryName(processPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        return dir;
                    }
                }
            }
            catch
            {
                // Fall back to AppContext.BaseDirectory
            }

            return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static IntegrityVerificationReport VerifyInstallationIntegrity(
            string rootDirectory,
            bool? enforceManifestOverride = null,
            string? manifestFileName = null,
            string? signatureFileName = null,
            string? publicKeyXml = null)
        {
            bool enforced = enforceManifestOverride ?? IsReleaseIntegrityEnforced();
            string resolvedRoot = string.IsNullOrWhiteSpace(rootDirectory)
                ? ResolveCurrentExecutableDirectory()
                : Path.GetFullPath(rootDirectory);

            var report = new IntegrityVerificationReport
            {
                IsEnforced = enforced,
                RootDirectory = resolvedRoot
            };

            PopulateAuthenticodeSummary(resolvedRoot, report);

            string manifestName = string.IsNullOrWhiteSpace(manifestFileName) ? DefaultManifestFileName : manifestFileName;
            string sigName = string.IsNullOrWhiteSpace(signatureFileName) ? DefaultSignatureFileName : signatureFileName;
            string manifestPath = Path.Combine(resolvedRoot, manifestName);
            string sigPath = Path.Combine(resolvedRoot, sigName);

            bool manifestExists = File.Exists(manifestPath);
            bool sigExists = File.Exists(sigPath);

            if (!manifestExists && !sigExists)
            {
                if (!enforced)
                {
                    report.IsIntegrityVerified = true;
                    report.IsCryptographicallyVerified = false;
                    report.Status = ReleaseIntegrityStatus.SkippedNotEnforced;
                    report.DiagnosticSummary = $"Integrity manifest check skipped in non-enforced build ({resolvedRoot}). {report.AuthenticodeSummary}";
                    return report;
                }

                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.ManifestMissing;
                report.Violations.Add($"Missing required signed release manifest '{manifestName}' and signature '{sigName}'.");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {report.Violations[0]}";
                return report;
            }

            if (!manifestExists || !sigExists)
            {
                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.ManifestMissing;
                if (!manifestExists) report.Violations.Add($"Missing release integrity manifest '{manifestName}'.");
                if (!sigExists) report.Violations.Add($"Missing release integrity signature '{sigName}'.");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {string.Join(" ", report.Violations)}";
                return report;
            }

            byte[] manifestBytes;
            byte[] sigBytes;
            try
            {
                manifestBytes = File.ReadAllBytes(manifestPath);
                sigBytes = File.ReadAllBytes(sigPath);
            }
            catch (Exception ex)
            {
                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.Error;
                report.Violations.Add($"Failed to read release integrity files: {ex.Message}");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {report.Violations[0]}";
                return report;
            }

            if (!VerifyManifestSignature(manifestBytes, sigBytes, publicKeyXml))
            {
                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.ManifestSignatureInvalid;
                report.Violations.Add("Release integrity manifest RSA-SHA256 signature verification failed.");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {report.Violations[0]}";
                return report;
            }

            ReleaseIntegrityManifest? manifest;
            try
            {
                string json = Encoding.UTF8.GetString(manifestBytes);
                manifest = JsonSerializer.Deserialize<ReleaseIntegrityManifest>(json, SafeManifestJsonOptions);
            }
            catch (Exception ex)
            {
                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.ManifestInvalidFormat;
                report.Violations.Add($"Signed release manifest could not be parsed: {ex.Message}");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {report.Violations[0]}";
                return report;
            }

            if (manifest == null || manifest.Files == null || manifest.Files.Count == 0)
            {
                report.IsIntegrityVerified = false;
                report.Status = ReleaseIntegrityStatus.ManifestInvalidFormat;
                report.Violations.Add("Release integrity manifest contains no protected file entries.");
                report.DiagnosticSummary = $"INTEGRITY_VIOLATION: {report.Violations[0]}";
                return report;
            }

            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                + Path.DirectorySeparatorChar;

            int verifiedCount = 0;
            bool missingSeen = false;
            bool mismatchSeen = false;

            foreach (var entry in manifest.Files)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.RelativePath) || string.IsNullOrWhiteSpace(entry.Sha256))
                {
                    report.Violations.Add("Manifest contains malformed file entry.");
                    mismatchSeen = true;
                    continue;
                }

                string normalizedRel = entry.RelativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart();
                if (Path.IsPathRooted(normalizedRel) || normalizedRel.Contains("..", StringComparison.Ordinal))
                {
                    report.Violations.Add($"Unsafe manifest path rejected: '{entry.RelativePath}'.");
                    mismatchSeen = true;
                    continue;
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(Path.Combine(resolvedRoot, normalizedRel));
                }
                catch
                {
                    report.Violations.Add($"Invalid manifest path: '{entry.RelativePath}'.");
                    mismatchSeen = true;
                    continue;
                }

                if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    report.Violations.Add($"Path traversal outside installation root rejected: '{entry.RelativePath}'.");
                    mismatchSeen = true;
                    continue;
                }

                if (!File.Exists(fullPath))
                {
                    if (entry.Required)
                    {
                        report.Violations.Add($"Protected file missing: '{entry.RelativePath}'.");
                        missingSeen = true;
                    }
                    continue;
                }

                try
                {
                    var fi = new FileInfo(fullPath);
                    if (entry.Size >= 0 && fi.Length != entry.Size)
                    {
                        report.Violations.Add($"Protected file size mismatch for '{entry.RelativePath}' (expected {entry.Size}, actual {fi.Length}).");
                        mismatchSeen = true;
                        continue;
                    }

                    string actualHash = ComputeSha256Hex(fullPath);
                    if (!string.Equals(actualHash, entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        report.Violations.Add($"Protected file SHA-256 mismatch for '{entry.RelativePath}'.");
                        mismatchSeen = true;
                        continue;
                    }

                    verifiedCount++;
                }
                catch (Exception ex)
                {
                    report.Violations.Add($"Failed hashing protected file '{entry.RelativePath}': {ex.Message}");
                    mismatchSeen = true;
                }
            }

            if (enforced)
            {
                CheckForbiddenDebugArtifacts(resolvedRoot, report.Violations);
            }

            report.VerifiedFileCount = verifiedCount;

            if (report.Violations.Count > 0)
            {
                report.IsIntegrityVerified = false;
                report.IsCryptographicallyVerified = false;
                if (mismatchSeen) report.Status = ReleaseIntegrityStatus.FileHashMismatch;
                else if (missingSeen) report.Status = ReleaseIntegrityStatus.FileMissing;
                else report.Status = ReleaseIntegrityStatus.ForbiddenArtifactPresent;

                report.DiagnosticSummary = $"INTEGRITY_VIOLATION ({report.Status}): {string.Join(" | ", report.Violations)}";
                return report;
            }

            report.IsIntegrityVerified = true;
            report.IsCryptographicallyVerified = true;
            report.Status = ReleaseIntegrityStatus.Verified;
            report.DiagnosticSummary = $"Verified {verifiedCount} protected release artifacts in '{resolvedRoot}'. {report.AuthenticodeSummary}";
            return report;
        }

        public static bool VerifyManifestSignature(byte[] manifestUtf8Bytes, byte[] signatureBytes, string? publicKeyXml = null)
        {
            if (manifestUtf8Bytes == null || manifestUtf8Bytes.Length == 0 || signatureBytes == null || signatureBytes.Length == 0)
            {
                return false;
            }

            try
            {
                using var rsa = RSA.Create();
                rsa.FromXmlString(string.IsNullOrWhiteSpace(publicKeyXml) ? PublicManifestKeyXml : publicKeyXml);
                return rsa.VerifyData(manifestUtf8Bytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch
            {
                return false;
            }
        }

        public static string ComputeSha256Hex(string filePath)
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static void CheckForbiddenDebugArtifacts(string resolvedRoot, List<string> violations)
        {
            try
            {
                string[] forbiddenSubDirs = { resolvedRoot, Path.Combine(resolvedRoot, "core") };
                foreach (string dir in forbiddenSubDirs)
                {
                    if (!Directory.Exists(dir)) continue;

                    string devAppSettings = Path.Combine(dir, "appsettings.Development.json");
                    if (File.Exists(devAppSettings))
                    {
                        violations.Add($"Forbidden development config present in release directory: '{devAppSettings}'.");
                    }

                    foreach (string pdb in Directory.EnumerateFiles(dir, "*.pdb", SearchOption.TopDirectoryOnly))
                    {
                        string fileName = Path.GetFileName(pdb);
                        if (fileName.StartsWith("BiosOptimizer", StringComparison.OrdinalIgnoreCase) ||
                            fileName.StartsWith("ERROR OPTIMIZER", StringComparison.OrdinalIgnoreCase) ||
                            fileName.StartsWith("PrototypeHost", StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"Forbidden debug symbol file present in release directory: '{fileName}'.");
                        }
                    }
                }
            }
            catch
            {
                // Ignore enumeration error on optional forbidden-artifact check
            }
        }

        private static void PopulateAuthenticodeSummary(string resolvedRoot, IntegrityVerificationReport report)
        {
            string? hostExe = FindFirstExisting(
                Path.Combine(resolvedRoot, "ERROR OPTIMIZER V4.exe"),
                Path.Combine(resolvedRoot, "ERROR OPTIMIZER V4 Standalone.exe"),
                Path.GetFullPath(Path.Combine(resolvedRoot, "..", "ERROR OPTIMIZER V4.exe")),
                Path.GetFullPath(Path.Combine(resolvedRoot, "..", "ERROR OPTIMIZER V4 Standalone.exe")));
            string? serviceExe = FindFirstExisting(
                Path.Combine(resolvedRoot, "BiosOptimizer.Service.exe"),
                Path.Combine(resolvedRoot, "core", "BiosOptimizer.Service.exe"));

            string hostDesc = "HostEXE=NotFound";
            if (!string.IsNullOrWhiteSpace(hostExe))
            {
                report.AuthenticodeHostStatus = VerifyAuthenticodeSignature(hostExe, out _, out string d);
                hostDesc = $"HostEXE={report.AuthenticodeHostStatus} ({d})";
            }

            string serviceDesc = "ServiceEXE=NotFound";
            if (!string.IsNullOrWhiteSpace(serviceExe))
            {
                report.AuthenticodeServiceStatus = VerifyAuthenticodeSignature(serviceExe, out _, out string d);
                serviceDesc = $"ServiceEXE={report.AuthenticodeServiceStatus} ({d})";
            }

            report.AuthenticodeSummary = $"Authenticode: {hostDesc}; {serviceDesc}.";
        }

        private static string? FindFirstExisting(params string[] candidates)
        {
            foreach (string c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return c;
            }
            return null;
        }

        public static AuthenticodeStatus VerifyAuthenticodeSignature(string filePath, out int winVerifyTrustCode, out string detail)
        {
            winVerifyTrustCode = -1;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                detail = "File does not exist.";
                return AuthenticodeStatus.NotFound;
            }

            if (!OperatingSystem.IsWindows())
            {
                detail = "WinVerifyTrust only supported on Windows.";
                return AuthenticodeStatus.Error;
            }

            const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);
            const int TRUST_E_SUBJECT_FORM_UNKNOWN = unchecked((int)0x800B0003);
            const int TRUST_E_PROVIDER_UNKNOWN = unchecked((int)0x800B0001);

            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = Marshal.StringToCoTaskMemUni(filePath),
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            IntPtr pFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, pFile, false);

            var trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                pPolicyCallbackData = IntPtr.Zero,
                pSIPClientData = IntPtr.Zero,
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = pFile,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                hWVTStateData = IntPtr.Zero,
                pwszURLReference = IntPtr.Zero,
                dwProvFlags = 0x00000010 | 0x00001000, // WTD_SAFER_FLAG | WTD_CACHE_ONLY_URL_RETRIEVAL
                dwUIContext = 0
            };

            var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

            try
            {
                int result = WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);
                winVerifyTrustCode = result;

                trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(IntPtr.Zero, ref actionGuid, ref trustData);

                if (result == 0)
                {
                    detail = "Trusted CA Authenticode signature verified";
                    return AuthenticodeStatus.Trusted;
                }

                if (result == TRUST_E_NOSIGNATURE || result == TRUST_E_SUBJECT_FORM_UNKNOWN || result == TRUST_E_PROVIDER_UNKNOWN)
                {
                    detail = $"Unsigned (0x{result:X8})";
                    return AuthenticodeStatus.Unsigned;
                }

                detail = $"Untrusted or invalid Authenticode signature (0x{result:X8})";
                return AuthenticodeStatus.UntrustedOrInvalid;
            }
            catch (Exception ex)
            {
                detail = $"WinVerifyTrust error: {ex.Message}";
                return AuthenticodeStatus.Error;
            }
            finally
            {
                Marshal.FreeCoTaskMem(fileInfo.pcwszFilePath);
                Marshal.FreeCoTaskMem(pFile);
            }
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
        }
    }
}
