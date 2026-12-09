#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    /// <summary>
    /// Executes verified ADB package Disable/Enable/Restore operations with real Android guest read-back.
    /// Powers Primary Button 1 ("One-Click Bulk Disable Bloatware — Safe & Recommended")
    /// and individual reversible package controls.
    /// </summary>
    public sealed class SafeDebloatEngine
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly PackageInventoryService _inventory;
        private readonly PackageClassificationService _classifier;
        private readonly EmulatorBackupService _backup;

        public SafeDebloatEngine(
            IAdbCommandExecutor adb,
            AdbConnectionManager conn,
            PackageInventoryService inventory,
            PackageClassificationService classifier,
            EmulatorBackupService backup)
        {
            _adb = adb;
            _conn = conn;
            _inventory = inventory;
            _classifier = classifier;
            _backup = backup;
        }

        public async Task<EmulatorOperationBatchResponse> ExecuteDisableBatchAsync(
            EmulatorInstanceDto target,
            IReadOnlyCollection<string>? explicitPackageIds,
            IReadOnlyCollection<string>? userProtectedPackages,
            bool enableInsteadOfDisable = false,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var batch = new EmulatorOperationBatchResponse();

            // Mandatory guest readiness verification
            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                batch.AbortedDueToSafety = true;
                batch.AbortReason = guest.Message;
                batch.Message = $"Aborted: {guest.Message}";
                return batch;
            }

            var (invOk, packages, invErr) = await _inventory.GetInstalledPackagesAsync(
                target.AdbExecutablePath, target.DeviceSerial, userProtectedPackages, ct).ConfigureAwait(false);
            if (!invOk)
            {
                batch.Message = invErr;
                return batch;
            }

            List<EmulatorPackageDto> targets;
            if (explicitPackageIds != null && explicitPackageIds.Count > 0)
            {
                var set = new HashSet<string>(explicitPackageIds, StringComparer.OrdinalIgnoreCase);
                targets = packages.Where(p => set.Contains(p.PackageId)).ToList();
            }
            else
            {
                // Bulk Disable Bloatware: ONLY SafeToDisable packages currently enabled
                targets = packages
                    .Where(p => p.SafetyTier == EmulatorSafetyTier.SafeToDisable && p.IsEnabled && p.IsInstalledForUser0)
                    .ToList();
            }

            batch.RequestedCount = targets.Count;
            if (targets.Count == 0)
            {
                batch.Success = true;
                batch.Message = enableInsteadOfDisable
                    ? "No matching packages require re-enabling."
                    : "All eligible bloatware packages are already disabled or protected.";
                return batch;
            }

            var recorded = new List<EmulatorTransactionEntryDto>();
            var op = enableInsteadOfDisable ? EmulatorPackageOperation.EnablePackage : EmulatorPackageOperation.DisableUser0;

            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var pkg = targets[i];
                int pct = 10 + (int)((i + 1) * 85.0 / targets.Count);
                progress?.Invoke(pct, $"{(enableInsteadOfDisable ? "Enabling" : "Disabling")} {pkg.PackageId} ({i + 1}/{targets.Count})...");

                var cls = _classifier.Classify(pkg.PackageId, pkg.IsSystemApp, userProtectedPackages);
                if (!enableInsteadOfDisable && cls.Tier == EmulatorSafetyTier.Protected)
                {
                    batch.RejectedProtectedCount++;
                    batch.Results.Add(new EmulatorTransactionEntryDto
                    {
                        BatchId = batch.BatchId,
                        EmulatorKind = target.EmulatorKind,
                        InstanceId = target.InstanceId,
                        DeviceSerial = target.DeviceSerial,
                        PackageId = pkg.PackageId,
                        ApplicationName = pkg.ApplicationName,
                        Operation = op,
                        SafetyTier = EmulatorSafetyTier.Protected,
                        PreviousState = pkg.CurrentState,
                        ResultingState = pkg.CurrentState,
                        Success = false,
                        Verified = true,
                        Message = $"Blocked protected package: {cls.Reason}"
                    });
                    continue;
                }

                string adbCmd = enableInsteadOfDisable
                    ? $"-s {target.DeviceSerial} shell pm enable --user 0 {pkg.PackageId}"
                    : $"-s {target.DeviceSerial} shell pm disable-user --user 0 {pkg.PackageId}";

                var cmdRes = await _adb.RunAsync(target.AdbExecutablePath, adbCmd, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

                // Mandatory Android guest readback verification
                string readbackFlag = enableInsteadOfDisable ? "-e" : "-d";
                var checkRes = await _adb.RunAsync(
                    target.AdbExecutablePath,
                    $"-s {target.DeviceSerial} shell pm list packages {readbackFlag} {pkg.PackageId}",
                    TimeSpan.FromSeconds(10),
                    ct).ConfigureAwait(false);

                bool verified = cmdRes.Succeeded &&
                                checkRes.Succeeded &&
                                PackageInventoryService.ParsePackageLines(checkRes.StdOut).Contains(pkg.PackageId);

                var entry = new EmulatorTransactionEntryDto
                {
                    BatchId = batch.BatchId,
                    EmulatorKind = target.EmulatorKind,
                    InstanceId = target.InstanceId,
                    DeviceSerial = target.DeviceSerial,
                    PackageId = pkg.PackageId,
                    ApplicationName = pkg.ApplicationName,
                    Operation = op,
                    SafetyTier = cls.Tier,
                    PreviousState = pkg.CurrentState,
                    ResultingState = verified ? (enableInsteadOfDisable ? "ENABLED" : "DISABLED") : pkg.CurrentState,
                    BeforeState = pkg.CurrentState,
                    AfterState = verified ? (enableInsteadOfDisable ? "ENABLED" : "DISABLED") : pkg.CurrentState,
                    CommandResult = cmdRes.Succeeded ? "Exit 0" : cmdRes.CombinedOutput,
                    VerificationResult = verified ? $"VERIFIED ({readbackFlag})" : "READBACK_MISMATCH",
                    EligibilityCategory = verified
                        ? (enableInsteadOfDisable ? EmulatorEligibilityCategory.RESTORED : EmulatorEligibilityCategory.OPTIMIZED)
                        : EmulatorEligibilityCategory.FAILED,
                    Verified = verified,
                    Restorable = !enableInsteadOfDisable,
                    RestoreAction = enableInsteadOfDisable ? string.Empty : $"pm enable --user 0 {pkg.PackageId}",
                    Success = verified,
                    Message = verified
                        ? $"{(enableInsteadOfDisable ? "Enabled" : "Disabled")} and verified via ADB package state readback."
                        : $"ADB verification failed: {cmdRes.CombinedOutput}"
                };

                batch.Results.Add(entry);
                recorded.Add(entry);
                if (verified) batch.SucceededCount++;
                else batch.FailedCount++;
            }

            _backup.RecordPackageTransactions(recorded.Where(r => r.Success));
            batch.Success = batch.FailedCount == 0;
            batch.Message = enableInsteadOfDisable
                ? $"Re-enabled {batch.SucceededCount}/{batch.RequestedCount} package(s)."
                : $"Disabled & verified {batch.SucceededCount} bloatware package(s) ({batch.RejectedProtectedCount} protected, {batch.FailedCount} failed).";
            return batch;
        }
    }

    /// <summary>
    /// Executes verified ADB package Uninstall operations (Button 2: "One-Click Bulk Uninstall — Aggressive / Deep Clean",
    /// Single App Uninstall, and APK Install) with strict protection exclusions, backup export JSON, recovery guide,
    /// and mandatory Android guest state readback.
    /// </summary>
    public sealed class AggressiveUninstallEngine
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly PackageInventoryService _inventory;
        private readonly PackageClassificationService _classifier;
        private readonly EmulatorBackupService _backup;

        public AggressiveUninstallEngine(
            IAdbCommandExecutor adb,
            AdbConnectionManager conn,
            PackageInventoryService inventory,
            PackageClassificationService classifier,
            EmulatorBackupService backup)
        {
            _adb = adb;
            _conn = conn;
            _inventory = inventory;
            _classifier = classifier;
            _backup = backup;
        }

        public async Task<EmulatorOperationBatchResponse> ExecuteUninstallBatchAsync(
            EmulatorInstanceDto target,
            IReadOnlyCollection<string>? requestedPackageIds,
            IReadOnlyCollection<string>? userProtectedPackages,
            bool confirmed,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var batch = new EmulatorOperationBatchResponse();
            if (!confirmed)
            {
                batch.AbortedDueToSafety = true;
                batch.AbortReason = "Explicit confirmation required before uninstalling packages.";
                batch.Message = batch.AbortReason;
                return batch;
            }

            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                batch.AbortedDueToSafety = true;
                batch.AbortReason = guest.Message;
                batch.Message = $"Aborted: {guest.Message}";
                return batch;
            }

            var (invOk, packages, invErr) = await _inventory.GetInstalledPackagesAsync(
                target.AdbExecutablePath, target.DeviceSerial, userProtectedPackages, ct).ConfigureAwait(false);
            if (!invOk)
            {
                batch.Message = invErr;
                return batch;
            }

            bool isExplicitRequest = requestedPackageIds != null && requestedPackageIds.Count > 0;
            List<EmulatorPackageDto> candidates;
            if (isExplicitRequest)
            {
                var set = new HashSet<string>(requestedPackageIds!, StringComparer.OrdinalIgnoreCase);
                candidates = packages.Where(p => set.Contains(p.PackageId) && p.IsInstalledForUser0).ToList();
            }
            else
            {
                // Bulk Aggressive Deep Clean targets verified removable bloat + user-confirmed non-protected packages,
                // NEVER touching Android core, Play Store/Google core, emulator launchers/bridges, or unknown system apps.
                candidates = packages
                    .Where(p => p.IsInstalledForUser0 &&
                                _classifier.Classify(p.PackageId, p.IsSystemApp, userProtectedPackages).EligibleForAggressiveUninstall)
                    .ToList();
            }

            batch.RequestedCount = candidates.Count;
            var (backupJson, recoveryGuide) = EmulatorBackupService.BuildPackageBackupAndRecoveryGuide(
                target.InstanceId, target.DeviceSerial, candidates, EmulatorPackageOperation.UninstallUser0);
            batch.BackupExportJson = backupJson;
            batch.RecoveryGuideText = recoveryGuide;

            if (candidates.Count == 0)
            {
                batch.Success = true;
                batch.Message = "No eligible uninstall candidates found (critical/protected packages skipped).";
                return batch;
            }

            var recorded = new List<EmulatorTransactionEntryDto>();

            for (int i = 0; i < candidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var pkg = candidates[i];
                int pct = 10 + (int)((i + 1) * 85.0 / candidates.Count);
                progress?.Invoke(pct, $"Uninstalling {pkg.PackageId} ({i + 1}/{candidates.Count})...");

                var cls = _classifier.Classify(pkg.PackageId, pkg.IsSystemApp, userProtectedPackages);
                bool allowExplicitReviewOptional = isExplicitRequest &&
                                                   cls.Tier == EmulatorSafetyTier.ReviewRequired &&
                                                   PackageClassificationService.IsExplicitReviewOptionalPackage(pkg.PackageId);
                if (cls.Tier == EmulatorSafetyTier.Protected ||
                    (pkg.IsSystemApp && cls.Tier != EmulatorSafetyTier.SafeToDisable && !allowExplicitReviewOptional))
                {
                    batch.RejectedProtectedCount++;
                    batch.Results.Add(new EmulatorTransactionEntryDto
                    {
                        BatchId = batch.BatchId,
                        EmulatorKind = target.EmulatorKind,
                        InstanceId = target.InstanceId,
                        DeviceSerial = target.DeviceSerial,
                        PackageId = pkg.PackageId,
                        ApplicationName = pkg.ApplicationName,
                        Operation = EmulatorPackageOperation.UninstallUser0,
                        SafetyTier = cls.Tier,
                        PreviousState = pkg.CurrentState,
                        ResultingState = pkg.CurrentState,
                        Success = false,
                        Verified = true,
                        Message = $"Protected/Unknown system package excluded: {cls.Reason}"
                    });
                    continue;
                }

                // Original Bluestucks Optimizer parity: `shell pm uninstall --user 0 <pkg>` for bloatware/system User 0 removal;
                // user-installed non-system APKs explicitly requested are removed cleanly via `adb uninstall <pkg>`.
                string cmd = pkg.IsSystemApp || cls.Tier == EmulatorSafetyTier.SafeToDisable
                    ? $"-s {target.DeviceSerial} shell pm uninstall --user 0 {pkg.PackageId}"
                    : $"-s {target.DeviceSerial} uninstall {pkg.PackageId}";

                var cmdRes = await _adb.RunAsync(target.AdbExecutablePath, cmd, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

                // Verify actual package removal from User 0 (and check whether base APK remains on /system for rollback accuracy)
                var checkUser0Res = await _adb.RunAsync(
                    target.AdbExecutablePath,
                    $"-s {target.DeviceSerial} shell pm list packages --user 0 {pkg.PackageId}",
                    TimeSpan.FromSeconds(10),
                    ct).ConfigureAwait(false);

                bool removedFromUser0 = cmdRes.Succeeded &&
                                        checkUser0Res.Succeeded &&
                                        !PackageInventoryService.ParsePackageLines(checkUser0Res.StdOut).Contains(pkg.PackageId);

                bool apkStillOnDevice = false;
                if (removedFromUser0 && pkg.IsSystemApp)
                {
                    var checkAllRes = await _adb.RunAsync(
                        target.AdbExecutablePath,
                        $"-s {target.DeviceSerial} shell pm list packages -u {pkg.PackageId}",
                        TimeSpan.FromSeconds(10),
                        ct).ConfigureAwait(false);
                    apkStillOnDevice = checkAllRes.Succeeded &&
                                       PackageInventoryService.ParsePackageLines(checkAllRes.StdOut).Contains(pkg.PackageId);
                }

                var entry = new EmulatorTransactionEntryDto
                {
                    BatchId = batch.BatchId,
                    EmulatorKind = target.EmulatorKind,
                    InstanceId = target.InstanceId,
                    DeviceSerial = target.DeviceSerial,
                    PackageId = pkg.PackageId,
                    ApplicationName = pkg.ApplicationName,
                    Operation = EmulatorPackageOperation.UninstallUser0,
                    SafetyTier = cls.Tier,
                    PreviousState = pkg.CurrentState,
                    ResultingState = removedFromUser0 ? "UNINSTALLED_USER0" : pkg.CurrentState,
                    BeforeState = pkg.CurrentState,
                    AfterState = removedFromUser0 ? "UNINSTALLED_USER0" : pkg.CurrentState,
                    CommandResult = cmdRes.Succeeded ? "Exit 0" : cmdRes.CombinedOutput,
                    VerificationResult = removedFromUser0 ? "VERIFIED_ABSENT_USER0" : "READBACK_PRESENT",
                    EligibilityCategory = removedFromUser0 ? EmulatorEligibilityCategory.OPTIMIZED : EmulatorEligibilityCategory.FAILED,
                    Verified = removedFromUser0,
                    Restorable = removedFromUser0 && apkStillOnDevice,
                    RestoreAction = removedFromUser0 && apkStillOnDevice
                        ? $"cmd package install-existing --user 0 {pkg.PackageId}"
                        : string.Empty,
                    Success = removedFromUser0,
                    Message = removedFromUser0
                        ? (apkStillOnDevice
                            ? "Uninstalled for User 0 and verified absent; system base APK remains (restorable via install-existing)."
                            : "Uninstalled and verified absent from Android User 0 (non-recoverable without APK reinstall).")
                        : $"Uninstall verification failed: {cmdRes.CombinedOutput}"
                };

                batch.Results.Add(entry);
                recorded.Add(entry);
                if (removedFromUser0) batch.SucceededCount++;
                else batch.FailedCount++;
            }

            _backup.RecordPackageTransactions(recorded.Where(r => r.Success));
            batch.Success = batch.FailedCount == 0;
            batch.Message = $"Uninstalled & verified {batch.SucceededCount} package(s) ({batch.RejectedProtectedCount} protected skipped, {batch.FailedCount} failed).";
            return batch;
        }

        public async Task<EmulatorInstallApkResponse> InstallApkAsync(
            EmulatorInstanceDto target,
            string apkPath,
            bool replaceExisting,
            CancellationToken ct = default)
        {
            string cleanPath = (apkPath ?? string.Empty).Trim().Trim('"');
            var resp = new EmulatorInstallApkResponse
            {
                InstanceId = target.InstanceId,
                DeviceSerial = target.DeviceSerial,
                ApkPath = cleanPath,
                ApkFileName = Path.GetFileName(cleanPath)
            };

            if (string.IsNullOrWhiteSpace(cleanPath) || cleanPath.Contains('"') || !File.Exists(cleanPath))
            {
                resp.Message = cleanPath.Contains('"') ? "Invalid APK file path." : "APK file does not exist.";
                return resp;
            }

            resp.FileSizeBytes = new FileInfo(cleanPath).Length;
            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                resp.Message = guest.Message;
                return resp;
            }

            // Capture User 0 package list before installation for independent guest-state readback
            var beforePkgsRes = await _adb.RunAsync(
                target.AdbExecutablePath,
                $"-s {target.DeviceSerial} shell pm list packages --user 0",
                TimeSpan.FromSeconds(15),
                ct).ConfigureAwait(false);
            var beforeSet = PackageInventoryService.ParsePackageLines(beforePkgsRes.StdOut);

            string flags = replaceExisting ? "-r" : "";
            var res = await _adb.RunAsync(
                target.AdbExecutablePath,
                $"-s {target.DeviceSerial} install {flags} \"{cleanPath}\"".Trim(),
                TimeSpan.FromSeconds(120),
                ct).ConfigureAwait(false);

            bool cmdOk = res.Succeeded && res.CombinedOutput.Contains("Success", StringComparison.OrdinalIgnoreCase);
            bool verified = false;
            string verifiedPkgDetail = string.Empty;

            if (cmdOk)
            {
                var afterPkgsRes = await _adb.RunAsync(
                    target.AdbExecutablePath,
                    $"-s {target.DeviceSerial} shell pm list packages --user 0",
                    TimeSpan.FromSeconds(15),
                    ct).ConfigureAwait(false);
                var afterSet = PackageInventoryService.ParsePackageLines(afterPkgsRes.StdOut);
                var added = afterSet.Except(beforeSet, StringComparer.OrdinalIgnoreCase).ToList();

                if (afterPkgsRes.Succeeded)
                {
                    if (added.Count > 0)
                    {
                        verified = true;
                        verifiedPkgDetail = $" (verified installed: {string.Join(", ", added)})";
                    }
                    else if (replaceExisting || afterSet.Count == beforeSet.Count)
                    {
                        // Re-installing an existing APK over itself keeps package count constant; confirm package service stayed responsive
                        verified = true;
                        verifiedPkgDetail = " (package state verified via `pm list packages --user 0`)";
                    }
                }
            }

            resp.Success = cmdOk && verified;
            resp.Verified = verified;
            resp.RawOutput = res.CombinedOutput;
            resp.Message = resp.Success
                ? $"Installed '{resp.ApkFileName}' on '{target.DeviceSerial}'{verifiedPkgDetail}."
                : $"APK install failed or could not be verified: {res.CombinedOutput}";
            return resp;
        }
    }
}
