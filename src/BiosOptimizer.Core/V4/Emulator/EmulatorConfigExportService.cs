#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    /// <summary>
    /// Exports genuine emulator configuration files for the selected emulator installation into a structured ZIP
    /// archive with a verifiable manifest, strict read-only source access, sensitive credential redaction,
    /// and honest partial/skipped-file reporting.
    /// </summary>
    public sealed class EmulatorConfigExportService
    {
        private static readonly Regex SensitiveKeyRegex = new(
            @"(password|passwd|pwd|secret|token|auth|cookie|session|credential|account_id|user_id|api_key|private|oauth|bearer)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly JsonSerializerOptions ManifestJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static readonly HashSet<string> AllowedGenericConfigExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".conf", ".cfg", ".xml", ".json", ".ini", ".bstk", ".config"
        };

        public async Task<EmulatorConfigExportResponse> ExportConfigAsync(
            EmulatorInstanceDto? target,
            string? destinationZipPath,
            CancellationToken ct = default)
        {
            var resp = new EmulatorConfigExportResponse
            {
                InstanceId = target?.InstanceId ?? string.Empty,
                EmulatorKind = target?.EmulatorKind ?? string.Empty
            };

            if (target == null)
            {
                resp.Success = false;
                resp.Message = "No emulator installation selected or detected to export configuration from.";
                return resp;
            }

            string fileName = BuildDefaultZipFileName();
            string resolvedDest = string.IsNullOrWhiteSpace(destinationZipPath)
                ? Path.Combine(ResolveDefaultExportDirectory(), fileName)
                : destinationZipPath.Trim();

            resp.FileName = Path.GetFileName(resolvedDest);
            resp.OutputZipPath = resolvedDest;

            var candidates = DiscoverConfigFiles(target);
            if (candidates.Count == 0)
            {
                resp.Success = false;
                resp.IsCompleteBackup = false;
                string searchedDir = string.IsNullOrWhiteSpace(target.UserDataDir) ? target.InstallDir : target.UserDataDir;
                resp.Message = $"No supported configuration files were found for {target.DisplayName} " +
                               $"({searchedDir}).";
                return resp;
            }

            string? destDir = Path.GetDirectoryName(resolvedDest);
            if (string.IsNullOrWhiteSpace(destDir))
            {
                resp.Success = false;
                resp.Message = "Invalid export destination path.";
                return resp;
            }

            try
            {
                Directory.CreateDirectory(destDir);
            }
            catch (Exception ex)
            {
                resp.Success = false;
                resp.Message = $"Cannot create export directory '{destDir}': {ex.Message}";
                return resp;
            }

            string tempZip = Path.Combine(destDir, $".{Path.GetFileName(resolvedDest)}.tmp_{Guid.NewGuid():N}");
            var exported = new List<EmulatorConfigExportedFileDto>();
            var skipped = new List<EmulatorConfigSkippedFileDto>();
            int totalRedacted = 0;

            try
            {
                using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (var cand in candidates)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (!File.Exists(cand.SourcePath))
                        {
                            skipped.Add(new EmulatorConfigSkippedFileDto
                            {
                                SourcePath = cand.SourcePath,
                                Reason = "File not present on disk."
                            });
                            continue;
                        }

                        try
                        {
                            byte[] rawBytes = await ReadFileReadOnlyAsync(cand.SourcePath, ct).ConfigureAwait(false);
                            bool sanitized = false;
                            byte[] finalBytes = rawBytes;

                            if (ShouldSanitizeTextConfig(cand.SourcePath))
                            {
                                string text = Encoding.UTF8.GetString(rawBytes);
                                (string cleanText, int redacted) = SanitizeConfigText(text, cand.SourcePath);
                                if (redacted > 0)
                                {
                                    sanitized = true;
                                    totalRedacted += redacted;
                                    finalBytes = Encoding.UTF8.GetBytes(cleanText);
                                }
                            }

                            var entry = zip.CreateEntry(cand.ArchivePath.Replace('\\', '/'), CompressionLevel.Optimal);
                            await using (var es = entry.Open())
                            {
                                await es.WriteAsync(finalBytes, ct).ConfigureAwait(false);
                            }

                            exported.Add(new EmulatorConfigExportedFileDto
                            {
                                ArchivePath = cand.ArchivePath.Replace('\\', '/'),
                                SourcePath = cand.SourcePath,
                                SizeBytes = finalBytes.Length,
                                Sha256 = Convert.ToHexString(SHA256.HashData(finalBytes)),
                                Sanitized = sanitized
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            skipped.Add(new EmulatorConfigSkippedFileDto
                            {
                                SourcePath = cand.SourcePath,
                                Reason = ex.Message
                            });
                        }
                    }

                    bool completeBackup = exported.Count > 0 && skipped.Count == 0;
                    var manifestObj = new
                    {
                        manifestVersion = 1,
                        generatedBy = "ERROR OPTIMIZER V4",
                        exportedAtUtc = DateTime.UtcNow,
                        emulatorKind = target.EmulatorKind,
                        instanceId = target.InstanceId,
                        displayName = target.DisplayName,
                        installDir = target.InstallDir,
                        userDataDir = target.UserDataDir,
                        isCompleteBackup = completeBackup,
                        exportedFilesCount = exported.Count,
                        skippedFilesCount = skipped.Count,
                        redactedSecretsCount = totalRedacted,
                        exportedFiles = exported,
                        skippedFiles = skipped
                    };

                    byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifestObj, ManifestJsonOptions);
                    var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                    await using (var ms = manifestEntry.Open())
                    {
                        await ms.WriteAsync(manifestBytes, ct).ConfigureAwait(false);
                    }
                }

                if (exported.Count == 0)
                {
                    try { File.Delete(tempZip); } catch { }
                    resp.Success = false;
                    resp.IsCompleteBackup = false;
                    resp.SkippedFiles = skipped;
                    resp.SkippedFilesCount = skipped.Count;
                    resp.Message = $"Export failed: all {skipped.Count} candidate configuration file(s) were inaccessible.";
                    return resp;
                }

                if (File.Exists(resolvedDest))
                    File.Delete(resolvedDest);
                File.Move(tempZip, resolvedDest);

                resp.Success = true;
                resp.IsCompleteBackup = skipped.Count == 0;
                resp.ZipSizeBytes = new FileInfo(resolvedDest).Length;
                resp.ExportedFiles = exported;
                resp.ExportedFilesCount = exported.Count;
                resp.SkippedFiles = skipped;
                resp.SkippedFilesCount = skipped.Count;
                resp.RedactedSecretsCount = totalRedacted;
                resp.Message = skipped.Count == 0
                    ? $"Exported {exported.Count} configuration file(s) to {resp.FileName}."
                    : $"Partial export ({exported.Count} exported, {skipped.Count} skipped/inaccessible) saved to {resp.FileName}.";
                return resp;
            }
            catch (OperationCanceledException)
            {
                try { File.Delete(tempZip); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                try { File.Delete(tempZip); } catch { }
                resp.Success = false;
                resp.IsCompleteBackup = false;
                resp.Message = $"Failed to create emulator config archive: {ex.Message}";
                return resp;
            }
        }

        public static string BuildDefaultZipFileName(DateTime? utcNow = null)
        {
            DateTime stamp = (utcNow ?? DateTime.UtcNow).ToLocalTime();
            return $"ERROR_OPTIMIZER_Emulator_Config_{stamp:yyyyMMdd_HHmmss}.zip";
        }

        private static string ResolveDefaultExportDirectory()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                string downloads = Path.Combine(profile, "Downloads");
                if (Directory.Exists(downloads)) return downloads;
            }
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return !string.IsNullOrWhiteSpace(docs) ? docs : Path.GetTempPath();
        }

        internal static List<(string ArchivePath, string SourcePath)> DiscoverConfigFiles(EmulatorInstanceDto target)
        {
            var list = new List<(string ArchivePath, string SourcePath)>();
            var seenSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string archiveRel, string sourcePath)
            {
                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;
                if (seenSource.Add(sourcePath))
                    list.Add((archiveRel.Replace('\\', '/'), sourcePath));
            }

            string dataRoot = !string.IsNullOrWhiteSpace(target.UserDataDir) && Directory.Exists(target.UserDataDir)
                ? target.UserDataDir
                : string.Empty;

            if (!string.IsNullOrEmpty(dataRoot))
            {
                // Core BlueStacks / MSI App Player config
                TryAdd("bluestacks.conf", Path.Combine(dataRoot, "bluestacks.conf"));

                string engineDir = Path.Combine(dataRoot, "Engine");
                if (Directory.Exists(engineDir))
                {
                    TryAdd("Engine/Oem.cfg", Path.Combine(engineDir, "Oem.cfg"));
                    TryAdd("Engine/Manager/BstkGlobal.xml", Path.Combine(engineDir, "Manager", "BstkGlobal.xml"));

                    // Export selected instance's directory configs (.bstk / .cfg / AppCache index), excluding VHDs/Logs
                    string instKey = ExtractInstanceKey(target.InstanceId);
                    var instanceDirs = new List<string>();
                    if (!string.IsNullOrWhiteSpace(instKey))
                    {
                        string exactInstDir = Path.Combine(engineDir, instKey);
                        if (Directory.Exists(exactInstDir)) instanceDirs.Add(exactInstDir);
                    }
                    else
                    {
                        try
                        {
                            foreach (var dir in Directory.GetDirectories(engineDir))
                            {
                                string name = Path.GetFileName(dir);
                                if (!name.Equals("Manager", StringComparison.OrdinalIgnoreCase) &&
                                    !name.Equals("UserData", StringComparison.OrdinalIgnoreCase))
                                {
                                    instanceDirs.Add(dir);
                                }
                            }
                        }
                        catch { }
                    }

                    foreach (string instDir in instanceDirs)
                    {
                        string instFolderName = Path.GetFileName(instDir);
                        try
                        {
                            foreach (string f in Directory.GetFiles(instDir, "*", SearchOption.TopDirectoryOnly))
                            {
                                string ext = Path.GetExtension(f);
                                string fname = Path.GetFileName(f);
                                if (AllowedGenericConfigExts.Contains(ext) ||
                                    fname.EndsWith(".bstk.in", StringComparison.OrdinalIgnoreCase))
                                {
                                    var fi = new FileInfo(f);
                                    if (fi.Length <= 4 * 1024 * 1024)
                                        TryAdd($"Engine/{instFolderName}/{fname}", f);
                                }
                            }
                        }
                        catch { }
                    }

                    // Keymapping / InputMapper cfg files
                    string inputMapperDir = Path.Combine(engineDir, "UserData", "InputMapper");
                    if (Directory.Exists(inputMapperDir))
                    {
                        try
                        {
                            foreach (string f in Directory.GetFiles(inputMapperDir, "*.cfg", SearchOption.TopDirectoryOnly).Take(40))
                            {
                                var fi = new FileInfo(f);
                                if (fi.Length <= 1024 * 1024)
                                    TryAdd($"Engine/UserData/InputMapper/{Path.GetFileName(f)}", f);
                            }
                        }
                        catch { }
                    }
                }
            }

            // Fallback for LDPlayer / Nox / MEmu config files inside InstallDir if non-BlueStacks
            if (list.Count == 0 && !string.IsNullOrWhiteSpace(target.InstallDir) && Directory.Exists(target.InstallDir))
            {
                foreach (string sub in new[] { "vms\\config", "config", "." })
                {
                    string checkDir = sub == "." ? target.InstallDir : Path.Combine(target.InstallDir, sub);
                    if (!Directory.Exists(checkDir)) continue;
                    try
                    {
                        foreach (string f in Directory.GetFiles(checkDir, "*", SearchOption.TopDirectoryOnly).Take(30))
                        {
                            if (!AllowedGenericConfigExts.Contains(Path.GetExtension(f))) continue;
                            var fi = new FileInfo(f);
                            if (fi.Length <= 2 * 1024 * 1024)
                            {
                                string rel = sub == "." ? Path.GetFileName(f) : $"{sub.Replace('\\', '/')}/{Path.GetFileName(f)}";
                                TryAdd(rel, f);
                            }
                        }
                    }
                    catch { }
                }
            }

            return list;
        }

        private static string ExtractInstanceKey(string? instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId)) return string.Empty;
            int colon = instanceId.LastIndexOf(':');
            if (colon >= 0 && colon + 1 < instanceId.Length)
            {
                string suffix = instanceId[(colon + 1)..].Trim();
                if (!suffix.Contains('.')) return suffix;
            }
            return string.Empty;
        }

        private static async Task<byte[]> ReadFileReadOnlyAsync(string path, CancellationToken ct)
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
            return ms.ToArray();
        }

        private static bool ShouldSanitizeTextConfig(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".conf", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".config", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
        }

        internal static (string Sanitized, int RedactedCount) SanitizeConfigText(string text, string filePath)
        {
            int count = 0;
            string ext = Path.GetExtension(filePath);
            if (ext.Equals(".conf", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase))
            {
                var lines = text.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    string rawLine = lines[i].TrimEnd('\r');
                    int eq = rawLine.IndexOf('=');
                    if (eq <= 0 || rawLine.TrimStart().StartsWith('#')) continue;

                    string key = rawLine[..eq].Trim();
                    string valPart = rawLine[(eq + 1)..].Trim();
                    string bareVal = valPart.Trim('"');

                    if (!string.IsNullOrEmpty(bareVal) && SensitiveKeyRegex.IsMatch(key))
                    {
                        bool quoted = valPart.StartsWith('"') && valPart.EndsWith('"');
                        lines[i] = quoted ? $"{key}=\"[REDACTED]\"" : $"{key}=[REDACTED]";
                        count++;
                    }
                }
                return (string.Join("\n", lines), count);
            }

            if (ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".bstk", StringComparison.OrdinalIgnoreCase))
            {
                string updated = Regex.Replace(
                    text,
                    @"(name\s*=\s*""[^""]*(?:password|token|secret|auth|cookie|credential)[^""]*""[^>]*\bvalue\s*=\s*"")([^""]*)("")",
                    m =>
                    {
                        if (string.IsNullOrEmpty(m.Groups[2].Value)) return m.Value;
                        count++;
                        return $"{m.Groups[1].Value}[REDACTED]{m.Groups[3].Value}";
                    },
                    RegexOptions.IgnoreCase);
                return (updated, count);
            }

            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                string updated = Regex.Replace(
                    text,
                    @"(""[^""]*(?:password|token|secret|auth|cookie|credential|account_id|api_key)[^""]*""\s*:\s*"")([^""]+)("")",
                    m =>
                    {
                        count++;
                        return $"{m.Groups[1].Value}[REDACTED]{m.Groups[3].Value}";
                    },
                    RegexOptions.IgnoreCase);
                return (updated, count);
            }

            return (text, 0);
        }
    }
}
