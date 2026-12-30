#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates
{
    public sealed class PersistedUpdateState
    {
        [JsonPropertyName("lastCheckUtc")]
        public DateTimeOffset? LastCheckUtc { get; set; }

        [JsonPropertyName("skippedVersion")]
        public string? SkippedVersion { get; set; }

        [JsonPropertyName("pendingVerificationVersion")]
        public string? PendingVerificationVersion { get; set; }

        [JsonPropertyName("verifiedVersion")]
        public string? VerifiedVersion { get; set; }

        [JsonPropertyName("rollbackOccurred")]
        public bool RollbackOccurred { get; set; }

        [JsonPropertyName("lastUpdateError")]
        public string? LastUpdateError { get; set; }

        [JsonPropertyName("selectedChannel")]
        public string? SelectedChannel { get; set; }
    }

    public sealed class UpdateApplyRequest
    {
        public int ParentPid { get; init; }
        public UpdateDistributionKind DistributionKind { get; init; }
        public string TargetExePath { get; init; } = string.Empty;
        public string TargetInstallDir { get; init; } = string.Empty;
        public string PackagePath { get; init; } = string.Empty;
        public string BackupDir { get; init; } = string.Empty;
        public string ExpectedVersion { get; init; } = string.Empty;
        public string StateFilePath { get; init; } = string.Empty;
        public bool RequireRsaIntegrity { get; init; }
    }

    public sealed class UpdateApplyOutcome
    {
        public bool Succeeded { get; init; }
        public bool RolledBack { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// Isolated external updater runner executed outside the running app binary so running files are
    /// backed up prior to swap, replaced with byte-for-byte + version verification, validated after
    /// restart, and cleanly rolled back (removing partial new files too) on any failure.
    /// </summary>
    public static class UpdateInstallerRunner
    {
        internal const string ApplyMutexName = @"Local\ErrorOptimizerV4_UpdateApply_v1";
        private const string ExitEventName = @"Local\ErrorOptimizerV4_Exit_v1";

        public static bool IsUpdateApplyInProgress()
        {
            try
            {
                using var existing = Mutex.OpenExisting(ApplyMutexName);
                bool acquired = false;
                try
                {
                    acquired = existing.WaitOne(0);
                    return !acquired;
                }
                finally
                {
                    if (acquired) existing.ReleaseMutex();
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryReadExecutableVersion(string exePath, out Version? parsedVersion, out string rawVersion)
        {
            parsedVersion = null;
            rawVersion = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return false;

                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                string? candidate = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                    ? fvi.ProductVersion
                    : fvi.FileVersion;
                if (string.IsNullOrWhiteSpace(candidate))
                    return false;

                string trimmed = candidate.Trim();
                int plusIdx = trimmed.IndexOf('+');
                string clean = plusIdx > 0 ? trimmed[..plusIdx].Trim() : trimmed;
                if (!UpdateVersionHelper.TryParseSemVer(clean, out var semVer, out string? preRelease))
                {
                    if (string.IsNullOrWhiteSpace(fvi.FileVersion) ||
                        !UpdateVersionHelper.TryParseSemVer(fvi.FileVersion.Trim(), out semVer, out preRelease))
                    {
                        return false;
                    }
                    clean = fvi.FileVersion.Trim();
                }

                // Strip packaging suffixes like -standalone-20261125.1730 so version checks compare clean SemVer
                rawVersion = (!string.IsNullOrWhiteSpace(preRelease) &&
                              preRelease.StartsWith("standalone", StringComparison.OrdinalIgnoreCase))
                    ? semVer.ToString(3)
                    : clean;
                parsedVersion = semVer;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static PersistedUpdateState LoadState(string stateFilePath)
        {
            try
            {
                if (!File.Exists(stateFilePath))
                    return new PersistedUpdateState();
                string json = File.ReadAllText(stateFilePath);
                return JsonSerializer.Deserialize<PersistedUpdateState>(json) ?? new PersistedUpdateState();
            }
            catch
            {
                return new PersistedUpdateState();
            }
        }

        public static void SaveState(string stateFilePath, PersistedUpdateState state)
        {
            string? dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            string tmp = stateFilePath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(stateFilePath))
                File.Replace(tmp, stateFilePath, null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, stateFilePath, overwrite: true);
        }

        public static void MarkCurrentProcessVerified(string stateFilePath, string currentVersion)
        {
            var st = LoadState(stateFilePath);
            st.VerifiedVersion = currentVersion;
            st.PendingVerificationVersion = null;
            st.RollbackOccurred = false;
            st.LastUpdateError = null;
            if (!string.IsNullOrWhiteSpace(st.SkippedVersion) &&
                UpdateVersionHelper.CompareVersions(currentVersion, st.SkippedVersion) >= 0)
            {
                st.SkippedVersion = null;
            }
            SaveState(stateFilePath, st);
        }

        public static UpdateApplyOutcome ExecuteApplyAndVerify(
            UpdateApplyRequest req,
            Func<string, bool>? installExecutorOverride = null,
            Func<string, string, bool>? startupVerifierOverride = null,
            IReleaseIntegrityVerifier? integrityVerifier = null,
            Func<string, string, bool>? deployedVersionVerifierOverride = null)
        {
            Mutex? applyMutex = null;
            bool ownsMutex = false;
            try
            {
                applyMutex = new Mutex(initiallyOwned: false, ApplyMutexName);
                try
                {
                    ownsMutex = applyMutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }

                if (!ownsMutex)
                {
                    return new UpdateApplyOutcome
                    {
                        Succeeded = false,
                        RolledBack = false,
                        Message = "Another update installation is already in progress."
                    };
                }

                return ExecuteApplyAndVerifyCore(
                    req,
                    installExecutorOverride,
                    startupVerifierOverride,
                    integrityVerifier,
                    deployedVersionVerifierOverride);
            }
            finally
            {
                if (applyMutex != null)
                {
                    if (ownsMutex)
                    {
                        try { applyMutex.ReleaseMutex(); } catch { }
                    }
                    applyMutex.Dispose();
                }
            }
        }

        private static UpdateApplyOutcome ExecuteApplyAndVerifyCore(
            UpdateApplyRequest req,
            Func<string, bool>? installExecutorOverride,
            Func<string, string, bool>? startupVerifierOverride,
            IReleaseIntegrityVerifier? integrityVerifier,
            Func<string, string, bool>? deployedVersionVerifierOverride)
        {
            bool packageIsDirectory = !string.IsNullOrWhiteSpace(req.PackagePath) && Directory.Exists(req.PackagePath);
            bool packageIsFile = !packageIsDirectory && !string.IsNullOrWhiteSpace(req.PackagePath) && File.Exists(req.PackagePath);

            if (!packageIsDirectory && !packageIsFile)
            {
                return new UpdateApplyOutcome { Succeeded = false, Message = "Staged update package does not exist." };
            }
            if (string.IsNullOrWhiteSpace(req.TargetExePath))
            {
                return new UpdateApplyOutcome { Succeeded = false, Message = "Target executable path is missing." };
            }
            if (string.IsNullOrWhiteSpace(req.ExpectedVersion))
            {
                return new UpdateApplyOutcome { Succeeded = false, Message = "Expected target update version is missing." };
            }

            string normalizedExeDir = Path.GetFullPath(Path.GetDirectoryName(req.TargetExePath) ?? string.Empty)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedInstallDir = string.IsNullOrWhiteSpace(req.TargetInstallDir)
                ? normalizedExeDir
                : Path.GetFullPath(req.TargetInstallDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.IsNullOrWhiteSpace(normalizedInstallDir) ||
                (!string.IsNullOrWhiteSpace(req.TargetInstallDir) &&
                 !string.Equals(normalizedExeDir, normalizedInstallDir, StringComparison.OrdinalIgnoreCase)))
            {
                return new UpdateApplyOutcome
                {
                    Succeeded = false,
                    Message = $"Target executable directory '{normalizedExeDir}' does not match installation directory '{normalizedInstallDir}'."
                };
            }

            if (packageIsDirectory && req.RequireRsaIntegrity && installExecutorOverride == null)
            {
                if (integrityVerifier == null)
                {
                    return new UpdateApplyOutcome
                    {
                        Succeeded = false,
                        RolledBack = false,
                        Message = "RSA-SHA256 release integrity verifier is unavailable; refusing unverified staged package."
                    };
                }
                ReleaseIntegrityCheckOutcome report = integrityVerifier.VerifyReleaseDirectory(req.PackagePath);
                if (!report.IsVerified)
                {
                    return new UpdateApplyOutcome
                    {
                        Succeeded = false,
                        RolledBack = false,
                        Message = $"Staged update failed RSA-SHA256 release integrity verification: {report.DiagnosticSummary}"
                    };
                }
            }

            // 1. Wait cleanly for running host process and any sibling instances in target install dir to exit
            if (req.ParentPid > 0)
            {
                try
                {
                    using var parent = Process.GetProcessById(req.ParentPid);
                    parent.WaitForExit(30_000);
                    if (!parent.HasExited)
                    {
                        return new UpdateApplyOutcome { Succeeded = false, Message = "Timed out waiting for running host to exit." };
                    }
                }
                catch (ArgumentException)
                {
                    // Already exited
                }
                catch { }
            }

            if (installExecutorOverride == null && startupVerifierOverride == null)
            {
                EnsureTargetDirectoryProcessesClosed(normalizedInstallDir, req.TargetExePath);
            }

            // 2. Capture complete backup prior to mutation (never touches %ProgramData% settings or DPAPI licensing)
            List<string> trackedRelativeFiles = new();
            List<string> newlyIntroducedRelativeFiles = new();
            List<string> obsoleteFrontendAssetsToRemove = new();

            try
            {
                if (Directory.Exists(req.BackupDir))
                    Directory.Delete(req.BackupDir, recursive: true);
                Directory.CreateDirectory(req.BackupDir);

                if (packageIsDirectory)
                {
                    var stagedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string stagedFile in Directory.GetFiles(req.PackagePath, "*", SearchOption.AllDirectories))
                    {
                        string rel = Path.GetRelativePath(req.PackagePath, stagedFile);
                        trackedRelativeFiles.Add(rel);
                        stagedSet.Add(rel);

                        string existingDest = Path.Combine(normalizedInstallDir, rel);
                        if (File.Exists(existingDest))
                        {
                            string backupDest = Path.Combine(req.BackupDir, rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(backupDest)!);
                            File.Copy(existingDest, backupDest, overwrite: true);
                        }
                        else
                        {
                            newlyIntroducedRelativeFiles.Add(rel);
                        }
                    }

                    // Back up obsolete hashed frontend assets before pruning them after replacement
                    string existingAssetsDir = Path.Combine(normalizedInstallDir, "frontend", "assets");
                    bool packageHasFrontendAssets = stagedSet.Contains(Path.Combine("frontend", "index.html")) ||
                                                    Directory.Exists(Path.Combine(req.PackagePath, "frontend", "assets"));
                    if (packageHasFrontendAssets && Directory.Exists(existingAssetsDir))
                    {
                        foreach (string oldAsset in Directory.GetFiles(existingAssetsDir, "*", SearchOption.AllDirectories))
                        {
                            string relAsset = Path.GetRelativePath(normalizedInstallDir, oldAsset);
                            if (!stagedSet.Contains(relAsset))
                            {
                                string backupDest = Path.Combine(req.BackupDir, relAsset);
                                Directory.CreateDirectory(Path.GetDirectoryName(backupDest)!);
                                File.Copy(oldAsset, backupDest, overwrite: true);
                                obsoleteFrontendAssetsToRemove.Add(oldAsset);
                            }
                        }
                    }

                    string targetExeName = Path.GetFileName(req.TargetExePath);
                    if (!string.IsNullOrWhiteSpace(targetExeName) && File.Exists(req.TargetExePath))
                    {
                        string exeBackup = Path.Combine(req.BackupDir, targetExeName);
                        if (!File.Exists(exeBackup))
                            File.Copy(req.TargetExePath, exeBackup, overwrite: true);
                    }
                }
                else if (req.DistributionKind == UpdateDistributionKind.Standalone)
                {
                    if (File.Exists(req.TargetExePath))
                    {
                        File.Copy(req.TargetExePath, Path.Combine(req.BackupDir, Path.GetFileName(req.TargetExePath)), overwrite: true);
                    }
                }
                else if (Directory.Exists(normalizedInstallDir))
                {
                    CopyDirectoryRecursive(normalizedInstallDir, req.BackupDir);
                }
            }
            catch (Exception ex)
            {
                return new UpdateApplyOutcome { Succeeded = false, Message = $"Pre-update backup failed: {ex.Message}" };
            }

            // 3. Apply update + record pending startup verification marker
            var state = LoadState(req.StateFilePath);
            state.PendingVerificationVersion = req.ExpectedVersion;
            state.VerifiedVersion = null;
            state.RollbackOccurred = false;
            state.LastUpdateError = null;
            SaveState(req.StateFilePath, state);

            bool installedOk;
            string failureReason = string.Empty;
            try
            {
                if (installExecutorOverride != null)
                {
                    installedOk = installExecutorOverride(req.PackagePath);
                    if (!installedOk) failureReason = "Installer returned failure.";
                }
                else if (packageIsDirectory)
                {
                    Directory.CreateDirectory(normalizedInstallDir);

                    foreach (string rel in trackedRelativeFiles)
                    {
                        string srcFile = Path.Combine(req.PackagePath, rel);
                        string destFile = Path.Combine(normalizedInstallDir, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                        CopyFileWithRetry(srcFile, destFile);
                    }

                    foreach (string oldAsset in obsoleteFrontendAssetsToRemove)
                    {
                        try { if (File.Exists(oldAsset)) File.Delete(oldAsset); } catch { }
                    }

                    string? stagedExe = ResolveStagedExecutable(req.PackagePath, req.DistributionKind);
                    if (!string.IsNullOrWhiteSpace(stagedExe))
                    {
                        string stagedCopiedInRoot = Path.GetFullPath(Path.Combine(normalizedInstallDir, Path.GetFileName(stagedExe)));
                        if (!string.Equals(stagedCopiedInRoot, Path.GetFullPath(req.TargetExePath), StringComparison.OrdinalIgnoreCase))
                        {
                            CopyFileWithRetry(stagedExe, req.TargetExePath);
                        }
                    }

                    installedOk = VerifyDeployedDirectoryContents(req.PackagePath, normalizedInstallDir, trackedRelativeFiles, stagedExe, req.TargetExePath, out failureReason);
                }
                else if (req.DistributionKind == UpdateDistributionKind.Standalone)
                {
                    string? targetDir = Path.GetDirectoryName(req.TargetExePath);
                    if (!string.IsNullOrWhiteSpace(targetDir))
                        Directory.CreateDirectory(targetDir);
                    string stageTmp = req.TargetExePath + ".updating.tmp";
                    CopyFileWithRetry(req.PackagePath, stageTmp);
                    File.Move(stageTmp, req.TargetExePath, overwrite: true);
                    installedOk = File.Exists(req.TargetExePath);
                }
                else
                {
                    string quotedDir = normalizedInstallDir.Replace("\"", "\\\"");
                    using var setupProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = req.PackagePath,
                        Arguments = $"/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /DIR=\"{quotedDir}\"",
                        UseShellExecute = true
                    });
                    if (setupProc == null)
                    {
                        installedOk = false;
                        failureReason = "Failed to launch Setup installer.";
                    }
                    else
                    {
                        setupProc.WaitForExit();
                        installedOk = setupProc.ExitCode == 0;
                        if (!installedOk)
                            failureReason = $"Setup installer exited with code {setupProc.ExitCode}.";
                    }
                }

                // 3b. Verify exact deployed executable version before relaunch
                if (installedOk)
                {
                    if (deployedVersionVerifierOverride != null)
                    {
                        installedOk = deployedVersionVerifierOverride(req.TargetExePath, req.ExpectedVersion);
                        if (!installedOk)
                            failureReason = $"Deployed build version verification failed for '{req.TargetExePath}' (expected v{req.ExpectedVersion}).";
                    }
                    else if (installExecutorOverride == null && startupVerifierOverride == null)
                    {
                        if (!File.Exists(req.TargetExePath))
                        {
                            installedOk = false;
                            failureReason = $"Updated executable not found at '{req.TargetExePath}'.";
                        }
                        else if (!TryReadExecutableVersion(req.TargetExePath, out _, out string deployedVersion))
                        {
                            installedOk = false;
                            failureReason = $"Unable to read deployed version metadata from '{req.TargetExePath}'.";
                        }
                        else if (UpdateVersionHelper.CompareVersions(deployedVersion, req.ExpectedVersion) != 0)
                        {
                            installedOk = false;
                            failureReason = $"Deployed executable version ({deployedVersion}) at '{req.TargetExePath}' does not match expected target version ({req.ExpectedVersion}).";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                installedOk = false;
                failureReason = ex.Message;
            }

            // 4. Verify startup + integrity of updated executable via child process before declaring success
            bool startupOk = false;
            if (installedOk)
            {
                try
                {
                    if (startupVerifierOverride != null)
                    {
                        startupOk = startupVerifierOverride(req.TargetExePath, req.ExpectedVersion);
                        if (!startupOk) failureReason = "Updated application failed startup verification.";
                    }
                    else
                    {
                        startupOk = LaunchAndVerifyUpdatedProcess(req.TargetExePath, req.StateFilePath, req.ExpectedVersion);
                        if (!startupOk)
                        {
                            var afterVerify = LoadState(req.StateFilePath);
                            failureReason = !string.IsNullOrWhiteSpace(afterVerify.LastUpdateError)
                                ? afterVerify.LastUpdateError!
                                : $"Updated application failed post-install startup verification for v{req.ExpectedVersion}.";
                        }
                    }
                }
                catch (Exception ex)
                {
                    startupOk = false;
                    failureReason = ex.Message;
                }
            }

            if (installedOk && startupOk)
            {
                if (installExecutorOverride == null && startupVerifierOverride == null)
                {
                    CleanupAfterSuccessfulUpdate(req);
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = req.TargetExePath,
                            WorkingDirectory = normalizedInstallDir,
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }

                return new UpdateApplyOutcome
                {
                    Succeeded = true,
                    RolledBack = false,
                    Message = $"Updated cleanly to {req.ExpectedVersion} and verified startup."
                };
            }

            // 5. Rollback cleanly from backup if replacement, version check, or startup check failed
            bool rolledBack = TryRestoreBackup(req, normalizedInstallDir, newlyIntroducedRelativeFiles);
            var rollbackState = LoadState(req.StateFilePath);
            rollbackState.PendingVerificationVersion = null;
            rollbackState.VerifiedVersion = null;
            rollbackState.RollbackOccurred = rolledBack;
            rollbackState.LastUpdateError = failureReason;
            SaveState(req.StateFilePath, rollbackState);

            if (rolledBack && installExecutorOverride == null && startupVerifierOverride == null && File.Exists(req.TargetExePath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = req.TargetExePath,
                        WorkingDirectory = normalizedInstallDir,
                        UseShellExecute = true
                    });
                }
                catch { }
            }

            return new UpdateApplyOutcome
            {
                Succeeded = false,
                RolledBack = rolledBack,
                Message = rolledBack
                    ? $"Update failed ({failureReason}); rolled back cleanly to previous version."
                    : $"Update failed ({failureReason}) and rollback encountered errors."
            };
        }

        private static string? ResolveStagedExecutable(string packageDir, UpdateDistributionKind distKind)
        {
            string primary = distKind == UpdateDistributionKind.Standalone
                ? Path.Combine(packageDir, "ERROR OPTIMIZER V4 Standalone.exe")
                : Path.Combine(packageDir, "ERROR OPTIMIZER V4.exe");
            if (File.Exists(primary)) return primary;

            string fallback = Path.Combine(packageDir, "ERROR OPTIMIZER V4.exe");
            if (File.Exists(fallback)) return fallback;

            string altFallback = Path.Combine(packageDir, "ERROR OPTIMIZER V4 Standalone.exe");
            return File.Exists(altFallback) ? altFallback : null;
        }

        private static bool VerifyDeployedDirectoryContents(
            string stagedDir,
            string installDir,
            List<string> trackedRelativeFiles,
            string? stagedExe,
            string targetExePath,
            out string failureReason)
        {
            failureReason = string.Empty;
            foreach (string rel in trackedRelativeFiles)
            {
                string src = Path.Combine(stagedDir, rel);
                string dst = Path.Combine(installDir, rel);
                if (!File.Exists(dst))
                {
                    failureReason = $"Deployed update file '{rel}' is missing after replacement.";
                    return false;
                }
                if (!FilesMatchSha256(src, dst))
                {
                    failureReason = $"Deployed update file '{rel}' checksum mismatch after replacement.";
                    return false;
                }
            }

            if (!File.Exists(targetExePath))
            {
                failureReason = "Updated executable missing after staged package apply.";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(stagedExe) && File.Exists(stagedExe) && !FilesMatchSha256(stagedExe, targetExePath))
            {
                failureReason = $"Target executable '{targetExePath}' content mismatch after replacement.";
                return false;
            }

            return true;
        }

        private static bool FilesMatchSha256(string leftPath, string rightPath)
        {
            try
            {
                var li = new FileInfo(leftPath);
                var ri = new FileInfo(rightPath);
                if (li.Length != ri.Length) return false;
                using var sha = SHA256.Create();
                using var fs1 = File.OpenRead(leftPath);
                using var fs2 = File.OpenRead(rightPath);
                byte[] h1 = sha.ComputeHash(fs1);
                byte[] h2 = sha.ComputeHash(fs2);
                return CryptographicOperations.FixedTimeEquals(h1, h2);
            }
            catch
            {
                return false;
            }
        }

        private static bool LaunchAndVerifyUpdatedProcess(string targetExePath, string stateFilePath, string expectedVersion)
        {
            if (!File.Exists(targetExePath))
                return false;

            var psi = new ProcessStartInfo
            {
                FileName = targetExePath,
                WorkingDirectory = Path.GetDirectoryName(targetExePath) ?? string.Empty,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("--eo-verify-update");
            if (!string.IsNullOrWhiteSpace(stateFilePath))
                psi.ArgumentList.Add(stateFilePath);

            using var child = Process.Start(psi);
            if (child == null)
                return false;

            if (!child.WaitForExit(20_000))
            {
                try { child.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            if (child.ExitCode != 0)
                return false;

            var st = LoadState(stateFilePath);
            return !string.IsNullOrWhiteSpace(st.VerifiedVersion) &&
                   UpdateVersionHelper.CompareVersions(st.VerifiedVersion, expectedVersion) == 0;
        }

        private static void EnsureTargetDirectoryProcessesClosed(string installDir, string targetExePath)
        {
            try
            {
                using var exitEv = EventWaitHandle.OpenExisting(ExitEventName);
                exitEv.Set();
            }
            catch { }

            string fullTargetExe = Path.GetFullPath(targetExePath);
            string fullInstallPrefix = installDir.EndsWith(Path.DirectorySeparatorChar)
                ? installDir
                : installDir + Path.DirectorySeparatorChar;
            int selfPid = Environment.ProcessId;

            DateTime deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                var running = FindSiblingProcessesInTarget(selfPid, fullTargetExe, fullInstallPrefix);
                if (running.Count == 0)
                    return;
                foreach (var p in running) p.Dispose();
                Thread.Sleep(250);
            }

            foreach (var p in FindSiblingProcessesInTarget(selfPid, fullTargetExe, fullInstallPrefix))
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        private static List<Process> FindSiblingProcessesInTarget(int selfPid, string fullTargetExe, string fullInstallPrefix)
        {
            var list = new List<Process>();
            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    if (proc.Id == selfPid)
                    {
                        proc.Dispose();
                        continue;
                    }

                    bool matched = false;
                    try
                    {
                        string? exePath = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(exePath))
                        {
                            string fullExe = Path.GetFullPath(exePath);
                            if (string.Equals(fullExe, fullTargetExe, StringComparison.OrdinalIgnoreCase) ||
                                fullExe.StartsWith(fullInstallPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                matched = true;
                            }
                        }
                    }
                    catch { }

                    if (matched)
                        list.Add(proc);
                    else
                        proc.Dispose();
                }
            }
            catch { }
            return list;
        }

        private static void CopyFileWithRetry(string sourcePath, string destinationPath)
        {
            const int maxAttempts = 8;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Copy(sourcePath, destinationPath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(250 * attempt);
                }
                catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(250 * attempt);
                }
            }
        }

        private static void CleanupAfterSuccessfulUpdate(UpdateApplyRequest req)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(req.PackagePath) &&
                    req.PackagePath.Contains($"{Path.DirectorySeparatorChar}staging{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(req.PackagePath))
                        Directory.Delete(req.PackagePath, recursive: true);
                    else if (File.Exists(req.PackagePath))
                        File.Delete(req.PackagePath);
                }
            }
            catch { }

            try
            {
                if (!string.IsNullOrWhiteSpace(req.BackupDir) && Directory.Exists(req.BackupDir))
                    Directory.Delete(req.BackupDir, recursive: true);
            }
            catch { }
        }

        private static bool TryRestoreBackup(
            UpdateApplyRequest req,
            string installRoot,
            List<string> newlyIntroducedRelativeFiles)
        {
            try
            {
                if (!Directory.Exists(req.BackupDir))
                    return false;

                if (Directory.Exists(req.PackagePath))
                {
                    // Remove partial newly introduced files that did not exist prior to failed update
                    foreach (string rel in newlyIntroducedRelativeFiles)
                    {
                        try
                        {
                            string candidate = Path.Combine(installRoot, rel);
                            if (File.Exists(candidate))
                                File.Delete(candidate);
                        }
                        catch { }
                    }

                    CopyDirectoryRecursiveWithRetry(req.BackupDir, installRoot);
                    return File.Exists(req.TargetExePath);
                }

                if (req.DistributionKind == UpdateDistributionKind.Standalone)
                {
                    string bakExe = Path.Combine(req.BackupDir, Path.GetFileName(req.TargetExePath));
                    if (!File.Exists(bakExe))
                        return false;
                    string? targetDir = Path.GetDirectoryName(req.TargetExePath);
                    if (!string.IsNullOrWhiteSpace(targetDir))
                        Directory.CreateDirectory(targetDir);
                    CopyFileWithRetry(bakExe, req.TargetExePath);
                    return File.Exists(req.TargetExePath);
                }

                if (Directory.Exists(req.TargetInstallDir))
                {
                    CopyDirectoryRecursiveWithRetry(req.BackupDir, req.TargetInstallDir);
                    return File.Exists(req.TargetExePath);
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string destSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, destSub);
            }
        }

        private static void CopyDirectoryRecursiveWithRetry(string sourceDir, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
                CopyFileWithRetry(file, destFile);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string destSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
                CopyDirectoryRecursiveWithRetry(subDir, destSub);
            }
        }
    }
}
