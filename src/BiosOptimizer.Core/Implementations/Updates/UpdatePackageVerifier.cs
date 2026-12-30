#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates
{
    /// <summary>
    /// Verifies HTTPS update endpoints, SHA-256 package digests, ZipSlip-safe bounded extraction,
    /// Universal ZIP materialization (Standalone vs InstalledSetup), and RSA-SHA256 release signatures.
    /// </summary>
    internal static class UpdatePackageVerifier
    {
        public const long MaxExtractedZipBytes = 250L * 1024L * 1024L;
        private const string ManifestFileName = "release_integrity.json";
        private const string SignatureFileName = "release_integrity.sig";

        public static bool IsAllowedEndpointUri(string rawUrl, bool allowNonHttpsInTests, out string? error)
        {
            error = null;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                error = "Update endpoint URL is malformed.";
                return false;
            }
            if (!allowNonHttpsInTests && uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "Update endpoint must use HTTPS.";
                return false;
            }
            if (allowNonHttpsInTests && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            {
                error = "Unsupported update endpoint scheme.";
                return false;
            }
            return true;
        }

        public static string ComputeSha256Hex(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }

        public static bool HasZipMagic(string filePath)
        {
            try
            {
                Span<byte> hdr = stackalloc byte[4];
                using var fs = File.OpenRead(filePath);
                return fs.Read(hdr) == 4 &&
                       hdr[0] == 0x50 && hdr[1] == 0x4B &&
                       (hdr[2] == 0x03 || hdr[2] == 0x05) &&
                       (hdr[3] == 0x04 || hdr[3] == 0x06);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryExtractAndVerifyReleaseZip(
            string zipPath,
            string stagingRoot,
            string version,
            UpdateDistributionKind distKind,
            IReleaseIntegrityVerifier? integrityVerifier,
            out string verifiedPayloadDir,
            out int verifiedFileCount,
            out string failCode,
            out string failMessage)
        {
            verifiedPayloadDir = string.Empty;
            verifiedFileCount = 0;
            failCode = "RSA_INTEGRITY_FAILED";
            failMessage = string.Empty;

            if (integrityVerifier == null)
            {
                failMessage = "RSA-SHA256 release integrity verifier is not configured; cannot trust update archive.";
                return false;
            }

            string rawExtractDir = Path.Combine(stagingRoot, $"raw_{version}_{Guid.NewGuid():N}");
            string verifiedDir = Path.Combine(stagingRoot, $"verified_{version}_{distKind}_{Guid.NewGuid():N}");

            try
            {
                Directory.CreateDirectory(rawExtractDir);
                ExtractZipSafely(zipPath, rawExtractDir, MaxExtractedZipBytes);

                string contentRoot = UnwrapSingleTopDirectory(rawExtractDir);

                bool materialized = distKind == UpdateDistributionKind.Standalone
                    ? TryMaterializeStandalonePayload(contentRoot, verifiedDir, out string matErr)
                    : TryMaterializeUnifiedInstallPayload(contentRoot, verifiedDir, out matErr);

                if (!materialized)
                {
                    TryDeleteDir(verifiedDir);
                    failMessage = matErr;
                    return false;
                }

                ReleaseIntegrityCheckOutcome report = integrityVerifier.VerifyReleaseDirectory(verifiedDir);
                if (!report.IsVerified)
                {
                    TryDeleteDir(verifiedDir);
                    failCode = report.IsSignatureInvalid ? "SIGNATURE_INVALID" : "RSA_INTEGRITY_FAILED";
                    failMessage = string.IsNullOrWhiteSpace(report.DiagnosticSummary)
                        ? "RSA-SHA256 release integrity verification failed for extracted update package."
                        : report.DiagnosticSummary;
                    return false;
                }

                verifiedPayloadDir = verifiedDir;
                verifiedFileCount = report.VerifiedFileCount;
                return true;
            }
            catch (Exception ex)
            {
                TryDeleteDir(verifiedDir);
                failCode = "INVALID_ZIP_PACKAGE";
                failMessage = $"Update archive extraction or verification failed: {ex.Message}";
                return false;
            }
            finally
            {
                TryDeleteDir(rawExtractDir);
            }
        }

        private static bool TryMaterializeStandalonePayload(string contentRoot, string destDir, out string error)
        {
            error = string.Empty;
            string rootManifest = Path.Combine(contentRoot, ManifestFileName);
            string rootSig = Path.Combine(contentRoot, SignatureFileName);
            string standaloneSubManifest = Path.Combine(contentRoot, "standalone", ManifestFileName);
            string standaloneSubSig = Path.Combine(contentRoot, "standalone", SignatureFileName);

            bool rootIsStandalone = false;
            if (File.Exists(rootManifest))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(rootManifest));
                    if (doc.RootElement.TryGetProperty("RootRole", out var roleEl) &&
                        string.Equals(roleEl.GetString(), "Standalone", StringComparison.OrdinalIgnoreCase))
                    {
                        rootIsStandalone = true;
                    }
                }
                catch { }
            }

            if (rootIsStandalone && File.Exists(rootSig))
            {
                CopyTreeExcluding(contentRoot, destDir, excludedTopDirName: null);
                return true;
            }

            if (!File.Exists(standaloneSubManifest) || !File.Exists(standaloneSubSig))
            {
                error = "Update ZIP does not contain a signed Standalone RSA release manifest (standalone/release_integrity.json + release_integrity.sig).";
                return false;
            }

            string hostExeSrc = Path.Combine(contentRoot, "ERROR OPTIMIZER V4.exe");
            string standaloneExeSrc = Path.Combine(contentRoot, "ERROR OPTIMIZER V4 Standalone.exe");
            string? srcExe = File.Exists(standaloneExeSrc) ? standaloneExeSrc : (File.Exists(hostExeSrc) ? hostExeSrc : null);
            if (srcExe == null)
            {
                error = "Update ZIP does not contain the ERROR OPTIMIZER V4 executable.";
                return false;
            }

            CopyTreeExcluding(contentRoot, destDir, excludedTopDirName: "standalone");

            string rootHostCopied = Path.Combine(destDir, "ERROR OPTIMIZER V4.exe");
            string standaloneExeDest = Path.Combine(destDir, "ERROR OPTIMIZER V4 Standalone.exe");
            if (File.Exists(rootHostCopied) && !File.Exists(standaloneExeDest))
            {
                File.Move(rootHostCopied, standaloneExeDest, overwrite: true);
            }
            else if (!File.Exists(standaloneExeDest))
            {
                File.Copy(srcExe, standaloneExeDest, overwrite: true);
            }

            File.Copy(standaloneSubManifest, Path.Combine(destDir, ManifestFileName), overwrite: true);
            File.Copy(standaloneSubSig, Path.Combine(destDir, SignatureFileName), overwrite: true);
            return true;
        }

        private static bool TryMaterializeUnifiedInstallPayload(string contentRoot, string destDir, out string error)
        {
            error = string.Empty;
            string rootManifest = Path.Combine(contentRoot, ManifestFileName);
            string rootSig = Path.Combine(contentRoot, SignatureFileName);

            if (!File.Exists(rootManifest) || !File.Exists(rootSig))
            {
                error = "Update ZIP is missing required signed release_integrity.json or release_integrity.sig.";
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(rootManifest));
                if (doc.RootElement.TryGetProperty("RootRole", out var roleEl) &&
                    string.Equals(roleEl.GetString(), "Standalone", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Standalone-only update package cannot be applied to an Installed Setup installation without a UnifiedInstall RSA manifest.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = $"Invalid release_integrity.json in update ZIP: {ex.Message}";
                return false;
            }

            CopyTreeExcluding(contentRoot, destDir, excludedTopDirName: "standalone");
            return true;
        }

        private static void CopyTreeExcluding(string sourceDir, string destinationDir, string? excludedTopDirName)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(subDir);
                if (!string.IsNullOrEmpty(excludedTopDirName) &&
                    string.Equals(name, excludedTopDirName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyTreeExcluding(subDir, Path.Combine(destinationDir, name), excludedTopDirName: null);
            }
        }

        private static string UnwrapSingleTopDirectory(string rootDir)
        {
            string[] files = Directory.GetFiles(rootDir);
            string[] dirs = Directory.GetDirectories(rootDir);
            if (files.Length == 0 && dirs.Length == 1)
            {
                string inner = dirs[0];
                if (File.Exists(Path.Combine(inner, ManifestFileName)) ||
                    File.Exists(Path.Combine(inner, "standalone", ManifestFileName)))
                {
                    return inner;
                }
            }
            return rootDir;
        }

        private static void ExtractZipSafely(string zipPath, string destinationDir, long maxExtractedBytes)
        {
            string fullDestRoot = Path.GetFullPath(destinationDir);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
                fullDestRoot += Path.DirectorySeparatorChar;

            long totalWritten = 0;
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalized = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart();
                if (string.IsNullOrWhiteSpace(normalized) ||
                    Path.IsPathRooted(normalized) ||
                    normalized.Contains("..", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Unsafe ZIP entry path rejected: '{entry.FullName}'.");
                }

                string targetPath = Path.GetFullPath(Path.Combine(fullDestRoot, normalized));
                if (!targetPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"ZipSlip traversal rejected: '{entry.FullName}'.");
                }

                if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                    entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                using Stream entryStream = entry.Open();
                using var outStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                byte[] buf = new byte[81920];
                int n;
                while ((n = entryStream.Read(buf, 0, buf.Length)) > 0)
                {
                    totalWritten += n;
                    if (totalWritten > maxExtractedBytes)
                    {
                        throw new InvalidDataException("Extracted ZIP contents exceed safety size cap.");
                    }
                    outStream.Write(buf, 0, n);
                }
            }
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }
    }
}
