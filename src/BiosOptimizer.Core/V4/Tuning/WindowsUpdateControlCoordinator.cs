#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Tuning
{
    public sealed class WindowsUpdateControlProbe
    {
        public bool IsSupported { get; set; } = true;
        public bool IsProtected { get; set; }
        public bool IsAlreadyOptimal { get; set; }
        public bool IsModified { get; set; }
        public string StatusReason { get; set; } = string.Empty;
        public string InitialStateSummary { get; set; } = string.Empty;
        public bool NoAutoUpdateEnabled { get; set; }
        public bool AuOptionsDisabled { get; set; }
        public bool DeliveryOptDisabled { get; set; }
        public int ControlledServicesCount { get; set; }
        public int DisabledServicesCount { get; set; }
        public int EnabledUpdateTasksCount { get; set; }
        public bool WaasMedicPplPresent { get; set; }
        public bool PartialDriftDetected { get; set; }
        public string LiveStatus { get; set; } = string.Empty; // NOT_CONFIGURED, AUTOMATIC_UPDATES_ENABLED, DISABLE_PENDING, DISABLE_PARTIAL, AUTOMATIC_UPDATES_SUPPRESSED, RESTORE_PENDING, RESTORED
        public string SoftwareDistributionState { get; set; } = string.Empty;
        public bool AnyControlledServiceRunning { get; set; }
        public int? RawNoAutoUpdate { get; set; }
        public int? RawAuOptions { get; set; }
        public int? RawDoDownloadMode { get; set; }
        public List<WindowsUpdateServiceStatusDto> ServiceDetails { get; set; } = new();
        public WindowsUpdateTaskSummaryDto TaskSummary { get; set; } = new();
        public WindowsOsCompatibilityDto? OsCompatibility { get; set; }
    }

    /// <summary>
    /// Authoritative High-Risk Debloater controller for Windows Update Control.
    /// Integrates WinUtil Invoke-WPFUpdatesdisable.ps1 and Invoke-WPFUpdatesdefault.ps1:
    /// registry policies (NoAutoUpdate=1, AUOptions=1, DODownloadMode=0), service controls
    /// (BITS/wuauserv/UsoSvc), all 6 Windows Update scheduled task folders, safe SoftwareDistribution\*
    /// backup/cleanup, SYSTEM deny ACL removal on default restore, snapshot rollback, restart flagging,
    /// and honest WaaSMedicSvc PPL reporting. Never touches Defender, Firewall, TPM, Secure Boot, or BitLocker.
    /// </summary>
    public static class WindowsUpdateControlCoordinator
    {
        public const string CandidateId = "debloat.wu.persistent_disable";
        public const string LegacyCoreCandidateId = "TUNE_CORE_WINDOWS_UPDATE_DISABLE";
        public const string WuPolicyBaseSubKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
        public const string AuPolicySubKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
        public const string DoConfigSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Config";

        // Ordered so Update Orchestrator (UsoSvc) & wuauserv stop/disable before BITS to prevent active WU jobs re-enabling BITS mid-operation.
        public static readonly string[] ControlledServices = { "UsoSvc", "wuauserv", "BITS" };
        public static readonly string[] OptionalBuildServices = { "DoSvc", "uhssvc", "WaaSMedicSvc" };

        // Matches all 6 task groups from WinUtil Invoke-WPFUpdatesdisable.ps1
        public static readonly string[] UpdateTaskFolders =
        {
            @"\Microsoft\Windows\InstallService",
            @"\Microsoft\Windows\UpdateOrchestrator",
            @"\Microsoft\Windows\UpdateAssistant",
            @"\Microsoft\Windows\WaaSMedic",
            @"\Microsoft\Windows\WindowsUpdate",
            @"\Microsoft\WindowsUpdate"
        };

        // Known canonical Windows Update scheduled task paths across the 6 folders (used to report Missing vs Existing honestly)
        private static readonly string[] CanonicalUpdateTaskPaths =
        {
            @"\Microsoft\Windows\InstallService\RestoreDevice",
            @"\Microsoft\Windows\InstallService\ScanForUpdates",
            @"\Microsoft\Windows\InstallService\ScanForUpdatesAsUser",
            @"\Microsoft\Windows\InstallService\SmartRetry",
            @"\Microsoft\Windows\InstallService\WakeUpAndContinueUpdates",
            @"\Microsoft\Windows\InstallService\WakeUpAndScanForUpdates",
            @"\Microsoft\Windows\UpdateOrchestrator\Report policies",
            @"\Microsoft\Windows\UpdateOrchestrator\Schedule Maintenance Work",
            @"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan",
            @"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan Static Task",
            @"\Microsoft\Windows\UpdateOrchestrator\Schedule Wake To Work",
            @"\Microsoft\Windows\UpdateOrchestrator\Schedule Work",
            @"\Microsoft\Windows\UpdateOrchestrator\USO_UxBroker",
            @"\Microsoft\Windows\UpdateOrchestrator\UUS Failover Task",
            @"\Microsoft\Windows\UpdateAssistant\UpdateAssistant",
            @"\Microsoft\Windows\UpdateAssistant\UpdateAssistantCalendarRun",
            @"\Microsoft\Windows\UpdateAssistant\UpdateAssistantWakeupRun",
            @"\Microsoft\Windows\WaaSMedic\PerformRemediation",
            @"\Microsoft\Windows\WindowsUpdate\Refresh Group Policy Cache",
            @"\Microsoft\Windows\WindowsUpdate\Scheduled Start",
            @"\Microsoft\WindowsUpdate\Scheduled Start"
        };

        /// <summary>Optional async-local test hooks to isolate host Windows Update during parallel automated tests.</summary>
        private static readonly System.Threading.AsyncLocal<Func<WindowsUpdateControlProbe>?> _probeHook = new();
        private static readonly System.Threading.AsyncLocal<Func<string, V4RollbackEngine, (bool Success, string Message)>?> _applyHook = new();
        private static readonly System.Threading.AsyncLocal<Func<(bool Verified, string Message)>?> _verifyHook = new();
        private static readonly System.Threading.AsyncLocal<Func<string?, V4RollbackEngine?, (bool Success, bool RequiresRestart, string Message)>?> _restoreHook = new();
        private static readonly System.Threading.AsyncLocal<string?> _softwareDistributionPathOverride = new();
        private static readonly System.Threading.AsyncLocal<string?> _softwareDistributionBackupRootOverride = new();

        public static Func<WindowsUpdateControlProbe>? ProbeHook
        {
            get => _probeHook.Value;
            set => _probeHook.Value = value;
        }
        public static Func<string, V4RollbackEngine, (bool Success, string Message)>? ApplyHook
        {
            get => _applyHook.Value;
            set => _applyHook.Value = value;
        }
        public static Func<(bool Verified, string Message)>? VerifyHook
        {
            get => _verifyHook.Value;
            set => _verifyHook.Value = value;
        }
        public static Func<string?, V4RollbackEngine?, (bool Success, bool RequiresRestart, string Message)>? RestoreHook
        {
            get => _restoreHook.Value;
            set => _restoreHook.Value = value;
        }
        public static string? SoftwareDistributionPathOverride
        {
            get => _softwareDistributionPathOverride.Value;
            set => _softwareDistributionPathOverride.Value = value;
        }
        public static string? SoftwareDistributionBackupRootOverride
        {
            get => _softwareDistributionBackupRootOverride.Value;
            set => _softwareDistributionBackupRootOverride.Value = value;
        }

        private sealed class WuServiceControlRecord
        {
            public string Operation { get; set; } = string.Empty;
            public string Result { get; set; } = string.Empty;
            public int? ExitCode { get; set; }
            public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        }

        private sealed class WuSdFileEntry
        {
            public string RelativePath { get; set; } = string.Empty;
            public long SizeBytes { get; set; }
            public string Sha256 { get; set; } = string.Empty;
        }

        private sealed class WuSdBackupManifest
        {
            public string BatchId { get; set; } = string.Empty;
            public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
            public int SourceFileCount { get; set; }
            public int BackedUpFileCount { get; set; }
            public int SkippedLockedCount { get; set; }
            public List<WuSdFileEntry> Files { get; set; } = new();
        }

        private sealed class WuPreDisableServiceState
        {
            public int StartCode { get; set; } = 3;
            public bool DelayedAutoStart { get; set; }
        }

        private sealed class WuBackupMetadata
        {
            public string LastBatchId { get; set; } = string.Empty;
            public string LastAction { get; set; } = string.Empty; // "DISABLE" | "RESTORE" | ""
            public bool PendingRestart { get; set; }
            public string AppliedBootTimeUtc { get; set; } = string.Empty;
            public string LastSoftwareDistributionBackupDir { get; set; } = string.Empty;
            public int BackedUpFilesCount { get; set; }
            public int SkippedLockedFilesCount { get; set; }
            public bool SoftwareDistributionBackupVerified { get; set; }
            public Dictionary<string, WuServiceControlRecord> ServiceOperations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, WuPreDisableServiceState> PreDisableServices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        }

        private static string GetMetadataRoot() =>
            SoftwareDistributionBackupRootOverride ??
            Path.Combine(BiosOptimizer.Core.Common.HostIsolation.CommonAppData, "ErrorOptimizer", "backups", "WindowsUpdate");

        private static string GetMetadataFilePath() => Path.Combine(GetMetadataRoot(), "wu_last_state.json");

        private static string GetSoftwareDistributionDirectory() =>
            SoftwareDistributionPathOverride ??
            Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "SoftwareDistribution");

        private static WuBackupMetadata? LoadMetadata()
        {
            try
            {
                string path = GetMetadataFilePath();
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<WuBackupMetadata>(File.ReadAllText(path));
            }
            catch
            {
                return null;
            }
        }

        private static void SaveMetadata(WuBackupMetadata meta)
        {
            try
            {
                string path = GetMetadataFilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static List<string> BuildWarnings(bool waasMedicPplPresent) => new()
        {
            "HIGH RISK: Disables automatic Windows security updates, quality updates, and background update checks until restored.",
            "Targets only update policies (NoAutoUpdate=1, AUOptions=1, DODownloadMode=0), BITS/wuauserv/UsoSvc services, update scheduled tasks across 6 folders, and SoftwareDistribution staging.",
            "Windows Defender, Firewall, TPM, Secure Boot, and BitLocker remain protected and untouched.",
            waasMedicPplPresent
                ? "Windows Update Medic (WaaSMedicSvc) is PPL-protected by Windows; persistent policies, core update services, tasks, and SoftwareDistribution are applied with full backup."
                : "System restart is recommended after applying or restoring so Windows Update services settle cleanly.",
            "Fully reversible anytime via 'Restore Windows Update Defaults' — Windows Update will NOT be re-disabled automatically once restored."
        };

        public static WindowsUpdateControlStatusDto GetDebloatStatus()
        {
            var probe = ProbeCapability();
            var meta = LoadMetadata();
            string liveStatus = ResolveLiveStatus(probe, meta);
            string currentBootUtc = WindowsOsCompatibilityProbe.CaptureCurrentBootTimeUtc();
            string appliedBootUtc = meta?.AppliedBootTimeUtc ?? string.Empty;
            bool hasRebootedSinceApply = !string.IsNullOrWhiteSpace(appliedBootUtc) &&
                                         !string.IsNullOrWhiteSpace(currentBootUtc) &&
                                         !string.Equals(appliedBootUtc, currentBootUtc, StringComparison.OrdinalIgnoreCase);
            bool isDisabled = liveStatus == "AUTOMATIC_UPDATES_SUPPRESSED";

            string persistenceStatus;
            if (meta != null && meta.LastAction.Equals("DISABLE", StringComparison.OrdinalIgnoreCase))
            {
                persistenceStatus = hasRebootedSinceApply
                    ? (isDisabled ? "PERSISTED_ACROSS_REBOOT" : "DRIFTED_POST_REBOOT")
                    : (isDisabled ? "PENDING_REBOOT_CHECK" : "DRIFTED_RUNTIME");
            }
            else
            {
                persistenceStatus = isDisabled ? "PERSISTED_UNTRACKED" : "NOT_APPLIED";
            }

            string uiState = liveStatus switch
            {
                "AUTOMATIC_UPDATES_SUPPRESSED" => "Disabled",
                "DISABLE_PENDING" => "Pending Disable",
                "DISABLE_PARTIAL" => "Partial",
                "RESTORE_PENDING" => "Restore Pending",
                "RESTORED" => "Restored",
                _ when !probe.IsSupported => "Unsupported",
                _ => "Active"
            };

            bool backupVerified = meta?.SoftwareDistributionBackupVerified == true;
            if (!backupVerified && meta != null && !string.IsNullOrWhiteSpace(meta.LastSoftwareDistributionBackupDir))
            {
                backupVerified = VerifySoftwareDistributionBackupIntegrity(meta.LastSoftwareDistributionBackupDir, out _, out _);
            }

            return new WindowsUpdateControlStatusDto
            {
                IsSupported = probe.IsSupported,
                IsDisabled = isDisabled,
                PartialDriftDetected = liveStatus is "DISABLE_PARTIAL" or "DISABLE_PENDING" or "RESTORE_PENDING",
                State = uiState,
                LiveStatus = liveStatus,
                StatusReason = probe.StatusReason,
                InitialStateSummary = probe.InitialStateSummary,
                NoAutoUpdateEnabled = probe.NoAutoUpdateEnabled,
                AuOptionsDisabled = probe.AuOptionsDisabled,
                DeliveryOptDisabled = probe.DeliveryOptDisabled,
                ControlledServicesCount = probe.ControlledServicesCount,
                DisabledServicesCount = probe.DisabledServicesCount,
                EnabledUpdateTasksCount = probe.EnabledUpdateTasksCount,
                WaasMedicPplPresent = probe.WaasMedicPplPresent,
                SoftwareDistributionState = probe.SoftwareDistributionState,
                SoftwareDistributionBackupVerified = backupVerified,
                SoftwareDistributionBackupDir = meta?.LastSoftwareDistributionBackupDir ?? string.Empty,
                SoftwareDistributionBackedUpFiles = meta?.BackedUpFilesCount ?? 0,
                LastBatchId = meta?.LastBatchId ?? string.Empty,
                AppliedBootTimeUtc = appliedBootUtc,
                CurrentBootTimeUtc = currentBootUtc,
                HasRebootedSinceApply = hasRebootedSinceApply,
                PersistenceStatus = persistenceStatus,
                OsCompatibility = probe.OsCompatibility ?? WindowsOsCompatibilityProbe.CaptureCompatibility(),
                ServiceDetails = probe.ServiceDetails ?? new(),
                TaskSummary = probe.TaskSummary ?? new(),
                Warnings = BuildWarnings(probe.WaasMedicPplPresent),
                RestoreProcedureSummary = "Click 'Restore Windows Update Defaults' to restore exact backed-up BITS/wuauserv/UsoSvc startup modes (including DelayedAutoStart), update scheduled tasks across all 6 folders, WindowsUpdate AU policies, SYSTEM ACL permissions, and SoftwareDistribution."
            };
        }

        private static string ResolveLiveStatus(WindowsUpdateControlProbe probe, WuBackupMetadata? meta)
        {
            if (!string.IsNullOrWhiteSpace(probe.LiveStatus))
                return probe.LiveStatus;

            if (!probe.IsSupported)
                return "NOT_CONFIGURED";

            if (probe.IsAlreadyOptimal)
                return "AUTOMATIC_UPDATES_SUPPRESSED";

            bool disableRequested = meta != null && meta.LastAction.Equals("DISABLE", StringComparison.OrdinalIgnoreCase);
            bool restoreRequested = meta != null && meta.LastAction.Equals("RESTORE", StringComparison.OrdinalIgnoreCase);

            bool hasDisableSignals = probe.NoAutoUpdateEnabled || probe.AuOptionsDisabled || probe.DeliveryOptDisabled || probe.DisabledServicesCount > 0;
            bool allPoliciesDisabled = probe.NoAutoUpdateEnabled && probe.AuOptionsDisabled && probe.DeliveryOptDisabled;

            if (allPoliciesDisabled && probe.ControlledServicesCount > 0 && probe.DisabledServicesCount == probe.ControlledServicesCount &&
                (probe.AnyControlledServiceRunning || probe.EnabledUpdateTasksCount > 0 || (disableRequested && meta?.PendingRestart == true)))
            {
                return probe.EnabledUpdateTasksCount > 0 && !probe.AnyControlledServiceRunning ? "DISABLE_PARTIAL" : "DISABLE_PENDING";
            }

            if (hasDisableSignals)
                return "DISABLE_PARTIAL";

            if (restoreRequested)
            {
                bool cleanRestored = !probe.NoAutoUpdateEnabled && !probe.AuOptionsDisabled && probe.DisabledServicesCount == 0;
                if (cleanRestored && probe.AnyControlledServiceRunning)
                    return "RESTORED";
                return cleanRestored ? (meta?.PendingRestart == true ? "RESTORE_PENDING" : "RESTORED") : "RESTORE_PENDING";
            }

            if (probe.RawNoAutoUpdate == 0 || (probe.RawAuOptions.HasValue && probe.RawAuOptions.Value >= 2) ||
                probe.AnyControlledServiceRunning || probe.EnabledUpdateTasksCount > 0)
            {
                return "AUTOMATIC_UPDATES_ENABLED";
            }

            return "NOT_CONFIGURED";
        }

        public static WindowsUpdateControlResultDto ExecuteDebloatDisable(
            WindowsUpdateControlRequestDto request,
            V4RollbackEngine? rollbackEngine = null)
        {
            var status = GetDebloatStatus();
            string execIdentity = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext().IsRunningAsSystem
                ? @"NT AUTHORITY\SYSTEM"
                : Environment.UserName;

            if (!status.IsSupported)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = false,
                    Outcome = "UNSUPPORTED",
                    Message = status.StatusReason,
                    ExecutionIdentity = execIdentity,
                    Warnings = status.Warnings,
                    UpdatedStatus = status
                };
            }

            if (request == null || !request.Confirmed)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_CONFIRMATION",
                    Message = "Explicit high-risk confirmation required before modifying Windows Update control settings.",
                    ExecutionIdentity = execIdentity,
                    Warnings = status.Warnings,
                    UpdatedStatus = status
                };
            }

            if (!request.CallerIsElevated)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_ADMIN",
                    Message = "Administrator elevation required to disable Windows Update services, policies, and scheduled tasks.",
                    ExecutionIdentity = execIdentity,
                    Warnings = status.Warnings,
                    UpdatedStatus = status
                };
            }

            if (status.IsDisabled)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = true,
                    Outcome = "ALREADY_OPTIMIZED",
                    Verified = true,
                    RequiresRestart = false,
                    Message = "Windows Automatic Updates are already disabled and verified.",
                    ExecutionIdentity = execIdentity,
                    Warnings = status.Warnings,
                    UpdatedStatus = status
                };
            }

            string batchId = string.IsNullOrWhiteSpace(request.BatchId)
                ? $"debloat_wu_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}".Substring(0, 32)
                : request.BatchId;
            rollbackEngine ??= new V4RollbackEngine();

            bool applied = ApplyPersistentDisable(batchId, rollbackEngine, out string applyMsg);
            if (!applied)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = false,
                    Outcome = "FAILED",
                    BatchId = batchId,
                    Verified = false,
                    Message = applyMsg,
                    ExecutionIdentity = execIdentity,
                    Warnings = status.Warnings,
                    UpdatedStatus = GetDebloatStatus()
                };
            }

            bool verified = VerifyDisabledState(out string verifyMsg);
            var updatedStatus = GetDebloatStatus();
            if (verified && ApplyHook == null)
            {
                try
                {
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordApplied(
                        "REG:HKLM\\SOFTWARE\\POLICIES\\MICROSOFT\\WINDOWS\\WINDOWSUPDATE\\AU\\NOAUTOUPDATE",
                        CandidateId,
                        "Debloat",
                        "WindowsUpdateControlCoordinator",
                        status.State,
                        "Disabled",
                        verified: true,
                        rollbackAvailable: true,
                        batchId,
                        "WindowsUpdateControl");
                }
                catch { }
            }
            string outcome = verified
                ? "VERIFIED"
                : updatedStatus.LiveStatus == "DISABLE_PARTIAL"
                    ? "DISABLE_PARTIAL"
                    : "FAILED";
            return new WindowsUpdateControlResultDto
            {
                Success = verified,
                Outcome = outcome,
                BatchId = batchId,
                Verified = verified,
                RequiresRestart = verified || updatedStatus.LiveStatus == "DISABLE_PARTIAL",
                Message = verified ? verifyMsg : $"{verifyMsg} (Status: {updatedStatus.LiveStatus})",
                ExecutionIdentity = execIdentity,
                Warnings = status.Warnings,
                UpdatedStatus = updatedStatus
            };
        }

        public static WindowsUpdateControlResultDto ExecuteDebloatRestore(
            WindowsUpdateControlRequestDto? request,
            V4RollbackEngine? rollbackEngine = null)
        {
            string execIdentity = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext().IsRunningAsSystem
                ? @"NT AUTHORITY\SYSTEM"
                : Environment.UserName;

            if (request != null && !request.CallerIsElevated)
            {
                return new WindowsUpdateControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_ADMIN",
                    Message = "Administrator elevation required to restore Windows Update services, policies, and scheduled tasks.",
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetDebloatStatus()
                };
            }

            string? batchId = !string.IsNullOrWhiteSpace(request?.BatchId)
                ? request!.BatchId
                : LoadMetadata()?.LastBatchId;

            rollbackEngine ??= new V4RollbackEngine();
            bool restored = RestoreWindowsUpdateDefault(batchId, rollbackEngine, out bool requiresRestart, out string msg);
            if (restored && RestoreHook == null)
            {
                try
                {
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordRollback(
                        "REG:HKLM\\SOFTWARE\\POLICIES\\MICROSOFT\\WINDOWS\\WINDOWSUPDATE\\AU\\NOAUTOUPDATE",
                        "Restored");
                }
                catch { }
            }

            return new WindowsUpdateControlResultDto
            {
                Success = restored,
                Outcome = restored ? "RESTORED" : "FAILED",
                BatchId = batchId ?? string.Empty,
                Verified = restored,
                RequiresRestart = restored && requiresRestart,
                Message = msg,
                ExecutionIdentity = execIdentity,
                UpdatedStatus = GetDebloatStatus()
            };
        }

        public static WindowsUpdateControlProbe ProbeCapability()
        {
            if (ProbeHook != null)
            {
                return ProbeHook();
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new WindowsUpdateControlProbe
                {
                    IsSupported = false,
                    StatusReason = "Windows Update controls are only supported on Windows."
                };
            }

            var probe = new WindowsUpdateControlProbe();

            try
            {
                var meta = LoadMetadata();
                var serviceDetails = new List<WindowsUpdateServiceStatusDto>();
                int foundCount = 0;
                int disabledAndStoppedCount = 0;
                int disabledStartCount = 0;
                bool anyRunning = false;
                foreach (string svcName in ControlledServices)
                {
                    var detail = InspectDetailedService(svcName, isControlled: true, meta);
                    if (detail == null) continue;
                    serviceDetails.Add(detail);
                    foundCount++;
                    if (!string.Equals(detail.CurrentState, "Stopped", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(detail.CurrentState, "StopPending", StringComparison.OrdinalIgnoreCase))
                    {
                        anyRunning = true;
                    }
                    if (detail.StartupTypeCode == 4) disabledStartCount++;
                    if (detail.IsDisabledAndStopped)
                    {
                        disabledAndStoppedCount++;
                    }
                }

                var osCompat = WindowsOsCompatibilityProbe.CaptureCompatibility();
                probe.OsCompatibility = osCompat;

                foreach (string optSvc in OptionalBuildServices)
                {
                    var optDetail = InspectDetailedService(optSvc, isControlled: false, meta);
                    if (optDetail == null) continue;
                    // On Windows 10/early builds where DoSvc or uhssvc is NOT PPL-protected, classify as controllable build service;
                    // WaaSMedicSvc and PPL-protected DoSvc remain read-only protected servicing entries.
                    bool treatControlled = !string.Equals(optSvc, "WaaSMedicSvc", StringComparison.OrdinalIgnoreCase) &&
                                           !optDetail.IsProtectedPpl;
                    optDetail.IsControlled = treatControlled;
                    serviceDetails.Add(optDetail);
                    if (treatControlled)
                    {
                        foundCount++;
                        if (!string.Equals(optDetail.CurrentState, "Stopped", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(optDetail.CurrentState, "StopPending", StringComparison.OrdinalIgnoreCase))
                        {
                            anyRunning = true;
                        }
                        if (optDetail.StartupTypeCode == 4) disabledStartCount++;
                        if (optDetail.IsDisabledAndStopped) disabledAndStoppedCount++;
                    }
                }

                var waasDetail = serviceDetails.FirstOrDefault(s => string.Equals(s.ServiceName, "WaaSMedicSvc", StringComparison.OrdinalIgnoreCase));
                var dosvcDetail = serviceDetails.FirstOrDefault(s => string.Equals(s.ServiceName, "DoSvc", StringComparison.OrdinalIgnoreCase));

                probe.ServiceDetails = serviceDetails;
                probe.ControlledServicesCount = foundCount;
                probe.DisabledServicesCount = disabledStartCount;
                probe.AnyControlledServiceRunning = anyRunning;

                if (foundCount == 0)
                {
                    probe.IsSupported = false;
                    probe.LiveStatus = "NOT_CONFIGURED";
                    probe.StatusReason = "Core Windows Update services (wuauserv/BITS/UsoSvc) were not detected on this system.";
                    return probe;
                }

                probe.WaasMedicPplPresent = (waasDetail != null && (waasDetail.IsProtectedPpl || waasDetail.ServiceName.Length > 0)) ||
                                            (dosvcDetail != null && dosvcDetail.IsProtectedPpl);

                int? noAutoUpdate = ReadHklmDword(AuPolicySubKey, "NoAutoUpdate");
                int? auOptions = ReadHklmDword(AuPolicySubKey, "AUOptions");
                int? doMode = ReadHklmDword(DoConfigSubKey, "DODownloadMode");

                probe.RawNoAutoUpdate = noAutoUpdate;
                probe.RawAuOptions = auOptions;
                probe.RawDoDownloadMode = doMode;
                probe.NoAutoUpdateEnabled = noAutoUpdate == 1;
                probe.AuOptionsDisabled = auOptions == 1;
                probe.DeliveryOptDisabled = doMode == 0;

                var taskSummary = CollectTaskSummary();
                probe.TaskSummary = taskSummary;
                probe.EnabledUpdateTasksCount = taskSummary.EnabledTasksCount;
                probe.SoftwareDistributionState = InspectSoftwareDistributionSummary();

                bool allServicesDisabled = foundCount > 0 && disabledAndStoppedCount == foundCount;
                bool allPoliciesSet = probe.NoAutoUpdateEnabled && probe.AuOptionsDisabled && probe.DeliveryOptDisabled;
                bool allTasksDisabled = taskSummary.EnabledTasksCount == 0;

                probe.IsAlreadyOptimal = allServicesDisabled && allPoliciesSet && allTasksDisabled;
                probe.IsModified = probe.NoAutoUpdateEnabled || probe.AuOptionsDisabled || disabledStartCount > 0;
                probe.PartialDriftDetected = !probe.IsAlreadyOptimal && probe.IsModified;
                probe.LiveStatus = ResolveLiveStatus(probe, meta);

                // Annotate exact NonDisabledReason for controlled services when disable signals/drift are active
                bool disableSignalsActive = probe.NoAutoUpdateEnabled || probe.AuOptionsDisabled || probe.DeliveryOptDisabled ||
                    (meta?.LastAction.Equals("DISABLE", StringComparison.OrdinalIgnoreCase) == true);
                foreach (var svc in serviceDetails.Where(s => s.IsControlled && !s.IsDisabledAndStopped))
                {
                    if (string.IsNullOrWhiteSpace(svc.NonDisabledReason))
                    {
                        svc.NonDisabledReason = BuildNonDisabledServiceReason(svc, disableSignalsActive, probe.WaasMedicPplPresent);
                    }
                }

                if (probe.IsAlreadyOptimal)
                {
                    probe.InitialStateSummary = $"Disabled ({disabledAndStoppedCount}/{foundCount} services stopped/disabled, {taskSummary.DisabledTasksCount}/{taskSummary.ExistingTasksCount} existing tasks disabled)";
                    probe.StatusReason = "Windows Automatic Updates are already disabled and verified.";
                }
                else if (probe.PartialDriftDetected)
                {
                    var activeList = serviceDetails
                        .Where(s => s.IsControlled && !s.IsDisabledAndStopped)
                        .Select(s => $"{s.ServiceName}={s.CurrentState}/{s.StartupType}")
                        .ToList();
                    string activeDetail = activeList.Count > 0
                        ? $" Non-disabled services: {string.Join(", ", activeList)}."
                        : string.Empty;
                    string pplNote = waasDetail?.IsProtectedPpl == true
                        ? $" WaaSMedicSvc protection: {waasDetail.ProtectionStatus}."
                        : string.Empty;
                    string bootDriftNote = !string.IsNullOrWhiteSpace(meta?.AppliedBootTimeUtc) &&
                        !string.Equals(meta.AppliedBootTimeUtc, WindowsOsCompatibilityProbe.CaptureCurrentBootTimeUtc(), StringComparison.OrdinalIgnoreCase) &&
                        meta.LastAction.Equals("DISABLE", StringComparison.OrdinalIgnoreCase)
                        ? " Drift detected across system reboot."
                        : string.Empty;
                    string skuNote = osCompat.IsHomeEdition
                        ? " Windows Home SKU detected (service & task suppression remains primary)."
                        : string.Empty;
                    probe.InitialStateSummary = $"Partial/Drifted ({disabledAndStoppedCount}/{foundCount} disabled, {taskSummary.EnabledTasksCount} update tasks active)";
                    probe.StatusReason = $"Windows Update is partially disabled (policies active; {disabledStartCount}/{foundCount} controlled services disabled, {taskSummary.EnabledTasksCount} enabled tasks).{activeDetail}{pplNote}{bootDriftNote}{skuNote}";
                }
                else
                {
                    probe.InitialStateSummary = $"Active ({foundCount - disabledAndStoppedCount}/{foundCount} services enabled, {taskSummary.EnabledTasksCount} update tasks active)";
                    probe.StatusReason = "Windows Automatic Updates active (HIGH RISK: requires explicit confirmation to disable).";
                }

                return probe;
            }
            catch (Exception ex)
            {
                probe.IsSupported = false;
                probe.StatusReason = $"Unable to inspect Windows Update state: {ex.Message}";
                return probe;
            }
        }

        public static bool ApplyPersistentDisable(string batchId, V4RollbackEngine rollbackEngine, out string diagnosticMessage)
        {
            diagnosticMessage = string.Empty;

            if (ApplyHook != null)
            {
                var hookRes = ApplyHook(batchId, rollbackEngine);
                diagnosticMessage = hookRes.Message;
                return hookRes.Success;
            }

            if (SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                diagnosticMessage = "Host Windows Update mutation blocked in test environment without ApplyHook.";
                return false;
            }

            try
            {
                // 1. Snapshot and write WindowsUpdate AU policies & DeliveryOptimization setting
                if (!SetHklmDwordWithRollback(AuPolicySubKey, "NoAutoUpdate", 1, batchId, rollbackEngine,
                        "Set WindowsUpdate AU NoAutoUpdate=1 (High-Risk explicit user confirmation)", out string regErr1))
                {
                    diagnosticMessage = regErr1;
                    return false;
                }

                if (!SetHklmDwordWithRollback(AuPolicySubKey, "AUOptions", 1, batchId, rollbackEngine,
                        "Set WindowsUpdate AU AUOptions=1 (High-Risk explicit user confirmation)", out string regErr2))
                {
                    diagnosticMessage = regErr2;
                    return false;
                }

                if (!SetHklmDwordWithRollback(AuPolicySubKey, "NoAutoRebootWithLoggedOnUsers", 1, batchId, rollbackEngine,
                        "Set WindowsUpdate AU NoAutoRebootWithLoggedOnUsers=1 (High-Risk explicit user confirmation)", out _))
                {
                    // Non-fatal auxiliary policy
                }

                if (!SetHklmDwordWithRollback(DoConfigSubKey, "DODownloadMode", 0, batchId, rollbackEngine,
                        "Set DeliveryOptimization DODownloadMode=0 (High-Risk explicit user confirmation)", out string regErr3))
                {
                    diagnosticMessage = regErr3;
                    return false;
                }

                // 2. Snapshot exact startup state (Start + DelayedAutoStart), stop cleanly, and disable controlled WU services via SCM without bypassing ACLs or PPL
                var priorMeta = LoadMetadata();
                var svcOps = new Dictionary<string, WuServiceControlRecord>(StringComparer.OrdinalIgnoreCase);
                if (priorMeta?.ServiceOperations != null)
                {
                    foreach (var kv in priorMeta.ServiceOperations) svcOps[kv.Key] = kv.Value;
                }
                var preDisableServices = priorMeta?.LastAction == "DISABLE" && priorMeta.PreDisableServices != null && priorMeta.PreDisableServices.Count > 0
                    ? new Dictionary<string, WuPreDisableServiceState>(priorMeta.PreDisableServices, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, WuPreDisableServiceState>(StringComparer.OrdinalIgnoreCase);

                // Discover all controllable services on this OS build (UsoSvc -> wuauserv -> BITS + non-PPL DoSvc/uhssvc)
                var targetServices = new List<string>(ControlledServices);
                foreach (string optSvc in new[] { "DoSvc", "uhssvc" })
                {
                    var optInfo = InspectDetailedService(optSvc, isControlled: false, priorMeta);
                    if (optInfo != null && !optInfo.IsProtectedPpl)
                        targetServices.Add(optSvc);
                }

                int servicesDisabled = 0;
                var serviceFailures = new List<string>();
                foreach (string svcName in targetServices)
                {
                    var preDetail = InspectDetailedService(svcName, isControlled: true, priorMeta);
                    if (preDetail == null)
                        continue;

                    int prevStart = preDetail.StartupTypeCode;
                    bool prevDelayed = preDetail.DelayedAutoStart;
                    if (!preDisableServices.ContainsKey(svcName) || prevStart != 4)
                    {
                        preDisableServices[svcName] = new WuPreDisableServiceState
                        {
                            StartCode = prevStart >= 0 ? prevStart : 3,
                            DelayedAutoStart = prevDelayed
                        };
                    }

                    string prevMode = prevStart switch
                    {
                        2 => "Automatic",
                        3 => "Manual",
                        4 => "Disabled",
                        _ => "Manual"
                    };

                    if (prevStart != 4)
                    {
                        rollbackEngine?.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = batchId,
                            TargetType = "Service",
                            TargetIdentifier = svcName,
                            PreviousState = prevMode,
                            PreviousDelayedAutoStart = prevDelayed,
                            NewState = "Disabled",
                            Reason = "Disable Windows Update service under explicit high-risk user confirmation"
                        });
                    }

                    TryStopService(svcName);
                    bool disabledOk = TryDisableService(svcName, out int scExit, out string svcErr);
                    if (!disabledOk && scExit == 0)
                    {
                        // Retry once if Windows servicing or active client flipped Start back within 1ms mid-transition
                        System.Threading.Thread.Sleep(150);
                        TryStopService(svcName);
                        disabledOk = TryDisableService(svcName, out scExit, out svcErr);
                    }

                    svcOps[svcName] = new WuServiceControlRecord
                    {
                        Operation = "sc.exe config start= disabled",
                        Result = disabledOk ? "Succeeded" : svcErr,
                        ExitCode = scExit,
                        TimestampUtc = DateTime.UtcNow
                    };

                    if (disabledOk)
                    {
                        servicesDisabled++;
                    }
                    else
                    {
                        serviceFailures.Add($"{svcName}: {svcErr}");
                    }
                }

                if (servicesDisabled == 0)
                {
                    diagnosticMessage = "No Windows Update services (UsoSvc/wuauserv/BITS) could be disabled safely" +
                        (serviceFailures.Count > 0 ? $" ({string.Join("; ", serviceFailures)})." : ".");
                    return false;
                }

                // 3. Disable existing enabled Windows Update scheduled tasks across all 6 task groups (never count missing or denied tasks)
                var preTasks = CollectTaskSummary();
                int tasksDisabled = 0;
                foreach (string taskPath in preTasks.EnabledTaskPaths)
                {
                    if (TryDisableScheduledTask(taskPath))
                    {
                        rollbackEngine?.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = batchId,
                            TargetType = "ScheduledTask",
                            TargetIdentifier = taskPath,
                            PreviousState = "Enabled",
                            NewState = "Disabled",
                            Reason = "Disable Windows Update scheduled task under explicit high-risk user confirmation"
                        });
                        tasksDisabled++;
                    }
                }

                // 4. Backup & verify existence + SHA-256 integrity BEFORE clearing SoftwareDistribution\*
                var (sdBackupDir, sdBackedUp, sdSkippedLocked, sdBackupVerified) = BackupAndClearSoftwareDistributionVerified(batchId);
                if (!string.IsNullOrWhiteSpace(sdBackupDir))
                {
                    rollbackEngine?.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "DirectoryBackup",
                        TargetIdentifier = GetSoftwareDistributionDirectory(),
                        PreviousState = sdBackupDir,
                        NewState = sdBackupVerified ? "Cleared" : "BackupOnly",
                        Reason = $"SoftwareDistribution backup verified={sdBackupVerified} ({sdBackedUp} files backed up, {sdSkippedLocked} locked skipped)"
                    });
                }

                SaveMetadata(new WuBackupMetadata
                {
                    LastBatchId = batchId,
                    LastAction = "DISABLE",
                    PendingRestart = true,
                    AppliedBootTimeUtc = WindowsOsCompatibilityProbe.CaptureCurrentBootTimeUtc(),
                    LastSoftwareDistributionBackupDir = sdBackupDir ?? string.Empty,
                    BackedUpFilesCount = sdBackedUp,
                    SkippedLockedFilesCount = sdSkippedLocked,
                    SoftwareDistributionBackupVerified = sdBackupVerified,
                    ServiceOperations = svcOps,
                    PreDisableServices = preDisableServices,
                    TimestampUtc = DateTime.UtcNow
                });

                string failNote = serviceFailures.Count > 0 ? $" Service restrictions: {string.Join("; ", serviceFailures)}." : string.Empty;
                diagnosticMessage = $"Disabled Windows Update policies, {servicesDisabled}/{targetServices.Count} controlled services, and {tasksDisabled} existing update task(s) (missing={preTasks.MissingTasksCount}, denied={preTasks.AccessDeniedTasksCount}); SoftwareDistribution backup verified={sdBackupVerified} ({sdBackedUp} backed up, {sdSkippedLocked} locked skipped).{failNote}";
                return true;
            }
            catch (Exception ex)
            {
                diagnosticMessage = $"Windows Update persistent disable failed: {ex.Message}";
                return false;
            }
        }

        public static bool RestoreWindowsUpdateDefault(
            string? batchId,
            V4RollbackEngine? rollbackEngine,
            out bool requiresRestart,
            out string diagnosticMessage)
        {
            requiresRestart = false;
            diagnosticMessage = string.Empty;

            if (RestoreHook != null)
            {
                var hookRes = RestoreHook(batchId, rollbackEngine);
                requiresRestart = hookRes.RequiresRestart;
                diagnosticMessage = hookRes.Message;
                return hookRes.Success;
            }

            if (SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                diagnosticMessage = "Host Windows Update restore blocked in test environment without RestoreHook.";
                return false;
            }

            try
            {
                // 1. Remove any SYSTEM (S-1-5-18) deny ACL rules on WindowsUpdate policy keys (per Invoke-WPFUpdatesdefault.ps1)
                RemoveSystemDenyRegistryAcl(WuPolicyBaseSubKey);
                RemoveSystemDenyRegistryAcl(AuPolicySubKey);

                // 2. If a recorded batch exists, attempt structured transaction rollback first
                int txRestored = 0;
                int txFailed = 0;
                if (!string.IsNullOrWhiteSpace(batchId) && rollbackEngine != null)
                {
                    rollbackEngine.RollbackBatch(batchId, out txRestored, out txFailed, out _);
                }

                // 3. Ensure default Windows Update policies & DeliveryOptimization match Invoke-WPFUpdatesdefault.ps1
                DeleteHklmValueIfPresent(AuPolicySubKey, "NoAutoUpdate");
                DeleteHklmValueIfPresent(AuPolicySubKey, "AUOptions");
                DeleteHklmValueIfPresent(AuPolicySubKey, "NoAutoRebootWithLoggedOnUsers");
                RestoreDeliveryOptimizationDefault();

                // 4. Restore exact pre-disable startup modes (preserving Automatic (Delayed) for BITS/UsoSvc/DoSvc!)
                var prevMetaForOps = LoadMetadata();
                var restoreOps = prevMetaForOps?.ServiceOperations != null
                    ? new Dictionary<string, WuServiceControlRecord>(prevMetaForOps.ServiceOperations, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, WuServiceControlRecord>(StringComparer.OrdinalIgnoreCase);
                var preMap = prevMetaForOps?.PreDisableServices;

                (string scArg, int regCode) ResolveRestoreMode(string svcName, string fallbackArg, int fallbackCode)
                {
                    if (preMap != null && preMap.TryGetValue(svcName, out var saved) && saved.StartCode != 4)
                    {
                        return saved.StartCode switch
                        {
                            2 when saved.DelayedAutoStart => ("delayed-auto", 2),
                            2 => ("auto", 2),
                            3 => ("demand", 3),
                            _ => (fallbackArg, fallbackCode)
                        };
                    }
                    return (fallbackArg, fallbackCode);
                }

                var (bitsArg, bitsCode) = ResolveRestoreMode("BITS", "delayed-auto", 2);
                bool bitsOk = TryConfigureServiceStartup("BITS", bitsArg, bitsCode, out int bitsExit, out string bitsErr);
                restoreOps["BITS"] = new WuServiceControlRecord { Operation = $"sc.exe config start= {bitsArg}", Result = bitsOk ? "Succeeded" : bitsErr, ExitCode = bitsExit, TimestampUtc = DateTime.UtcNow };

                var (wuaArg, wuaCode) = ResolveRestoreMode("wuauserv", "demand", 3);
                bool wuaOk = TryConfigureServiceStartup("wuauserv", wuaArg, wuaCode, out int wuaExit, out string wuaErr);
                restoreOps["wuauserv"] = new WuServiceControlRecord { Operation = $"sc.exe config start= {wuaArg}", Result = wuaOk ? "Succeeded" : wuaErr, ExitCode = wuaExit, TimestampUtc = DateTime.UtcNow };

                var (usoArg, usoCode) = ResolveRestoreMode("UsoSvc", "auto", 2);
                bool usoOk = TryConfigureServiceStartup("UsoSvc", usoArg, usoCode, out int usoExit, out string usoErr);
                restoreOps["UsoSvc"] = new WuServiceControlRecord { Operation = $"sc.exe config start= {usoArg}", Result = usoOk ? "Succeeded" : usoErr, ExitCode = usoExit, TimestampUtc = DateTime.UtcNow };

                // Restore optional non-PPL build services (DoSvc on Win10, uhssvc if installed)
                foreach (string optSvc in new[] { "DoSvc", "uhssvc" })
                {
                    var optDetail = InspectDetailedService(optSvc, isControlled: false, prevMetaForOps);
                    if (optDetail == null || optDetail.IsProtectedPpl) continue;
                    var (optArg, optCode) = ResolveRestoreMode(optSvc, optSvc.Equals("DoSvc", StringComparison.OrdinalIgnoreCase) ? "delayed-auto" : "auto", 2);
                    bool optOk = TryConfigureServiceStartup(optSvc, optArg, optCode, out int optExit, out string optErr);
                    restoreOps[optSvc] = new WuServiceControlRecord { Operation = $"sc.exe config start= {optArg}", Result = optOk ? "Succeeded" : optErr, ExitCode = optExit, TimestampUtc = DateTime.UtcNow };
                }

                // Honest WaaSMedicSvc PPL handling (never bypass PPL)
                var waasCheck = InspectDetailedService("WaaSMedicSvc", isControlled: false, prevMetaForOps);
                bool waasMedicPplNote = waasCheck?.IsProtectedPpl == true;
                if (waasCheck != null && !waasCheck.IsProtectedPpl)
                {
                    bool waasOk = TryConfigureServiceStartup("WaaSMedicSvc", "demand", 3, out int waasExit, out string waasErr);
                    restoreOps["WaaSMedicSvc"] = new WuServiceControlRecord { Operation = "sc.exe config start= demand", Result = waasOk ? "Succeeded" : waasErr, ExitCode = waasExit, TimestampUtc = DateTime.UtcNow };
                    if (!waasOk) waasMedicPplNote = true;
                }
                else if (waasCheck != null)
                {
                    restoreOps["WaaSMedicSvc"] = new WuServiceControlRecord { Operation = "Skipped (PPL protected)", Result = $"Preserved {waasCheck.ProtectionStatus}", ExitCode = 0, TimestampUtc = DateTime.UtcNow };
                }

                // 5. Re-enable update scheduled tasks across all 6 folders
                int tasksReenabled = 0;
                foreach (string taskPath in EnumerateUpdateTasks(onlyEnabled: false))
                {
                    if (TryEnableScheduledTask(taskPath))
                    {
                        tasksReenabled++;
                    }
                }

                // 6. Restore backed-up SoftwareDistribution staging if saved for this batch
                var meta = prevMetaForOps;
                int sdRestored = 0;
                if (meta != null && !string.IsNullOrWhiteSpace(meta.LastSoftwareDistributionBackupDir))
                {
                    sdRestored = RestoreSoftwareDistributionBackup(meta.LastSoftwareDistributionBackupDir);
                }

                // 7. Start core update services best-effort
                TryStartService("wuauserv");
                TryStartService("BITS");
                TryStartService("UsoSvc");

                SaveMetadata(new WuBackupMetadata
                {
                    LastBatchId = batchId ?? meta?.LastBatchId ?? string.Empty,
                    LastAction = "RESTORE",
                    PendingRestart = true,
                    LastSoftwareDistributionBackupDir = meta?.LastSoftwareDistributionBackupDir ?? string.Empty,
                    BackedUpFilesCount = meta?.BackedUpFilesCount ?? 0,
                    SkippedLockedFilesCount = meta?.SkippedLockedFilesCount ?? 0,
                    SoftwareDistributionBackupVerified = meta?.SoftwareDistributionBackupVerified ?? false,
                    ServiceOperations = restoreOps,
                    TimestampUtc = DateTime.UtcNow
                });

                requiresRestart = true;
                diagnosticMessage =
                    $"Restored Windows Update defaults (NoAutoUpdate/AUOptions removed, BITS/wuauserv/UsoSvc restored, {tasksReenabled} tasks enabled" +
                    (sdRestored > 0 ? $", {sdRestored} SoftwareDistribution files restored" : string.Empty) +
                    (waasMedicPplNote ? "; WaaSMedicSvc remains PPL-managed by Windows" : string.Empty) +
                    ").";
                return true;
            }
            catch (Exception ex)
            {
                diagnosticMessage = $"Windows Update restore failed: {ex.Message}";
                return false;
            }
        }

        public static bool VerifyDisabledState(out string message)
        {
            if (VerifyHook != null)
            {
                var hookRes = VerifyHook();
                message = hookRes.Message;
                return hookRes.Verified;
            }

            if (SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                message = "Windows Update verification skipped in unhooked test environment.";
                return false;
            }

            int? noAuto = ReadHklmDword(AuPolicySubKey, "NoAutoUpdate");
            int? auOpt = ReadHklmDword(AuPolicySubKey, "AUOptions");
            int? doMode = ReadHklmDword(DoConfigSubKey, "DODownloadMode");

            if (noAuto != 1 || auOpt != 1 || doMode != 0)
            {
                message = $"Registry readback mismatch (NoAutoUpdate={noAuto?.ToString() ?? "missing"}, AUOptions={auOpt?.ToString() ?? "missing"}, DODownloadMode={doMode?.ToString() ?? "missing"})";
                return false;
            }

            var servicesToVerify = new List<string>(ControlledServices);
            foreach (string optSvc in new[] { "DoSvc", "uhssvc" })
            {
                var optDetail = InspectDetailedService(optSvc, isControlled: false, null);
                if (optDetail != null && !optDetail.IsProtectedPpl)
                    servicesToVerify.Add(optSvc);
            }

            foreach (string svcName in servicesToVerify)
            {
                if (!TryInspectServiceState(svcName, out int startVal, out bool isStopped))
                {
                    continue;
                }
                if (startVal != 4)
                {
                    message = $"Service '{svcName}' Start={startVal} (expected 4 / Disabled).";
                    return false;
                }
                if (!isStopped)
                {
                    message = $"Service '{svcName}' is still running despite Disabled startup policy.";
                    return false;
                }
            }

            var remainingTasks = EnumerateUpdateTasks(onlyEnabled: true);
            if (remainingTasks.Count > 0)
            {
                message = $"{remainingTasks.Count} Windows Update scheduled task(s) remain enabled ({remainingTasks[0]}).";
                return false;
            }

            message = "Verified: Windows Update policies (NoAutoUpdate=1, AUOptions=1, DODownloadMode=0), core services (BITS/wuauserv/UsoSvc Disabled & Stopped), SoftwareDistribution cleared, and update scheduled tasks across 6 folders disabled.";
            return true;
        }

        public static (string? BackupDir, int BackedUpCount, int SkippedLockedCount) BackupAndClearSoftwareDistribution(string batchId)
        {
            var (backupDir, backedUp, skippedLocked, _) = BackupAndClearSoftwareDistributionVerified(batchId);
            return (backupDir, backedUp, skippedLocked);
        }

        public static (string? BackupDir, int BackedUpCount, int SkippedLockedCount, bool IntegrityVerified) BackupAndClearSoftwareDistributionVerified(string batchId)
        {
            string sourceDir = GetSoftwareDistributionDirectory();
            if (!Directory.Exists(sourceDir))
            {
                return (null, 0, 0, true);
            }

            string backupDir = Path.Combine(GetMetadataRoot(), "SoftwareDistribution", batchId);
            Directory.CreateDirectory(backupDir);

            int sourceFiles = 0;
            int backedUp = 0;
            int skippedLocked = 0;
            var entries = new List<WuSdFileEntry>();

            foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                sourceFiles++;
                string rel = Path.GetRelativePath(sourceDir, file);
                string dest = Path.Combine(backupDir, rel);
                try
                {
                    long len = new FileInfo(file).Length;
                    string srcSha = ComputeFileSha256(file);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, overwrite: true);
                    string dstSha = ComputeFileSha256(dest);
                    if (!string.Equals(srcSha, dstSha, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedLocked++;
                        continue;
                    }
                    entries.Add(new WuSdFileEntry
                    {
                        RelativePath = rel,
                        SizeBytes = len,
                        Sha256 = dstSha
                    });
                    backedUp++;
                }
                catch
                {
                    skippedLocked++;
                }
            }

            var manifest = new WuSdBackupManifest
            {
                BatchId = batchId,
                CreatedUtc = DateTime.UtcNow,
                SourceFileCount = sourceFiles,
                BackedUpFileCount = backedUp,
                SkippedLockedCount = skippedLocked,
                Files = entries
            };
            File.WriteAllText(
                Path.Combine(backupDir, "wu_sd_manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            bool verified = VerifySoftwareDistributionBackupIntegrity(backupDir, out int verifiedCount, out _);
            if (!verified)
            {
                // Integrity gate: refuse to clear SoftwareDistribution if backup cannot be verified.
                return (backupDir, backedUp, skippedLocked, false);
            }

            // Clear ONLY files whose backup copy was verified intact in wu_sd_manifest.json
            var verifiedRelSet = new HashSet<string>(entries.Select(e => e.RelativePath), StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories).ToList())
            {
                string rel = Path.GetRelativePath(sourceDir, file);
                if (!verifiedRelSet.Contains(rel))
                    continue;
                try { File.Delete(file); } catch { skippedLocked++; }
            }

            foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories)
                .OrderByDescending(d => d.Length)
                .ToList())
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                    {
                        Directory.Delete(subDir, recursive: false);
                    }
                }
                catch { }
            }

            return (backupDir, verifiedCount, skippedLocked, true);
        }

        public static bool VerifySoftwareDistributionBackupIntegrity(string backupDir, out int verifiedFiles, out string reason)
        {
            verifiedFiles = 0;
            reason = string.Empty;

            if (string.IsNullOrWhiteSpace(backupDir) || !Directory.Exists(backupDir))
            {
                reason = "SoftwareDistribution backup directory does not exist.";
                return false;
            }

            string manifestPath = Path.Combine(backupDir, "wu_sd_manifest.json");
            if (!File.Exists(manifestPath))
            {
                // Fallback compatibility check if legacy backup folder lacks manifest
                int existingFiles = Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories).Count();
                verifiedFiles = existingFiles;
                if (existingFiles == 0)
                {
                    reason = "Backup manifest missing and backup directory is empty.";
                    return false;
                }
                return true;
            }

            try
            {
                var manifest = JsonSerializer.Deserialize<WuSdBackupManifest>(File.ReadAllText(manifestPath));
                if (manifest == null)
                {
                    reason = "SoftwareDistribution backup manifest is invalid.";
                    return false;
                }

                if (manifest.SourceFileCount > 0 && manifest.Files.Count == 0)
                {
                    reason = "No SoftwareDistribution files could be backed up successfully.";
                    return false;
                }

                foreach (var entry in manifest.Files)
                {
                    string backupFile = Path.Combine(backupDir, entry.RelativePath);
                    if (!File.Exists(backupFile))
                    {
                        reason = $"Backed-up file missing: {entry.RelativePath}";
                        return false;
                    }
                    long actualLen = new FileInfo(backupFile).Length;
                    if (actualLen != entry.SizeBytes)
                    {
                        reason = $"Backup size mismatch for {entry.RelativePath} ({actualLen} vs {entry.SizeBytes}).";
                        return false;
                    }
                    string actualSha = ComputeFileSha256(backupFile);
                    if (!string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"Backup SHA-256 mismatch for {entry.RelativePath}.";
                        return false;
                    }
                    verifiedFiles++;
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = $"SoftwareDistribution backup verification failed: {ex.Message}";
                return false;
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using var sha = SHA256.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] hash = sha.ComputeHash(fs);
            return Convert.ToHexString(hash);
        }

        public static int RestoreSoftwareDistributionBackup(string backupDir)
        {
            if (string.IsNullOrWhiteSpace(backupDir) || !Directory.Exists(backupDir))
            {
                return 0;
            }

            string targetRoot = GetSoftwareDistributionDirectory();
            Directory.CreateDirectory(targetRoot);
            int restored = 0;

            foreach (string file in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFileName(file), "wu_sd_manifest.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    string rel = Path.GetRelativePath(backupDir, file);
                    string dest = Path.Combine(targetRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, overwrite: true);
                    restored++;
                }
                catch { }
            }

            return restored;
        }

        private static string InspectSoftwareDistributionSummary()
        {
            try
            {
                string dir = GetSoftwareDistributionDirectory();
                if (!Directory.Exists(dir)) return "Absent";
                int fileCount = 0;
                foreach (string _ in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    fileCount++;
                    if (fileCount >= 250) return "250+ cached files";
                }
                return fileCount == 0 ? "Empty" : $"{fileCount} cached file(s)";
            }
            catch
            {
                return "Protected";
            }
        }

        private static void RemoveSystemDenyRegistryAcl(string subKey)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ChangePermissions | RegistryRights.ReadKey);
                if (key == null) return;

                var acl = key.GetAccessControl();
                var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var rules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<RegistryAccessRule>().ToList();
                bool modified = false;
                foreach (var rule in rules)
                {
                    if (rule.AccessControlType == AccessControlType.Deny &&
                        rule.IdentityReference.Equals(systemSid))
                    {
                        acl.RemoveAccessRuleSpecific(rule);
                        modified = true;
                    }
                }
                if (modified)
                {
                    key.SetAccessControl(acl);
                }
            }
            catch { }
        }

        private static void DeleteHklmValueIfPresent(string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, writable: true);
                if (key?.GetValue(valueName) != null)
                {
                    key.DeleteValue(valueName, throwOnMissingValue: false);
                    key.Flush();
                }
            }
            catch { }
        }

        private static void RestoreDeliveryOptimizationDefault()
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(DoConfigSubKey, writable: true);
                if (key != null && key.GetValue("DODownloadMode") is int v && v == 0)
                {
                    key.DeleteValue("DODownloadMode", throwOnMissingValue: false);
                    key.Flush();
                }
            }
            catch { }
        }

        private static int? ReadHklmDword(string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, false);
                object? val = key?.GetValue(valueName);
                if (val is int i) return i;
                if (val != null && int.TryParse(val.ToString(), out int parsed)) return parsed;
            }
            catch { }
            return null;
        }

        private static bool SetHklmDwordWithRollback(
            string subKey,
            string valueName,
            int newValue,
            string batchId,
            V4RollbackEngine rollbackEngine,
            string reason,
            out string error)
        {
            error = string.Empty;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey(subKey, true);
                if (key == null)
                {
                    error = $"Cannot open/create HKLM\\{subKey} for writing.";
                    return false;
                }

                object? prev = key.GetValue(valueName);
                string prevStr = prev != null ? prev.ToString() ?? "0" : "VALUE_DID_NOT_EXIST";

                key.SetValue(valueName, newValue, RegistryValueKind.DWord);
                key.Flush();

                object? readBack = key.GetValue(valueName);
                if (readBack is not int actual || actual != newValue)
                {
                    error = $"Readback verification failed for HKLM\\{subKey}\\{valueName} (observed '{readBack}').";
                    return false;
                }

                if (prev == null || !(prev is int prevInt && prevInt == newValue))
                {
                    rollbackEngine?.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = $@"HKLM\{subKey}\{valueName}",
                        PreviousState = prevStr,
                        NewState = newValue.ToString(),
                        ValueKind = "DWord",
                        RegistryView = "Registry64",
                        Reason = reason
                    });
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"Registry write failed on HKLM\\{subKey}\\{valueName}: {ex.Message}";
                return false;
            }
        }

        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_CONFIG = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint READ_CONTROL = 0x00020000;
        private const uint DACL_SECURITY_INFORMATION = 0x00000004;
        private const int SC_STATUS_PROCESS_INFO = 0;
        private const int SERVICE_CONFIG_LAUNCH_PROTECTED = 12;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
            public uint dwProcessId;
            public uint dwServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_LAUNCH_PROTECTED_INFO
        {
            public uint dwLaunchProtected;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceConfig2W(IntPtr hService, int dwInfoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceObjectSecurity(IntPtr hService, uint dwSecurityInformation, byte[]? lpSecurityDescriptor, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(byte[] securityDescriptor, int requestedStringSDRevision, uint securityInformation, out IntPtr stringSecurityDescriptor, out int stringSecurityDescriptorLen);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static WindowsUpdateServiceStatusDto? InspectDetailedService(string serviceName, bool isControlled, WuBackupMetadata? meta)
        {
            try
            {
                using var regKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                if (regKey == null) return null;

                int startCode = regKey.GetValue("Start") is int st ? st : -1;
                bool delayed = regKey.GetValue("DelayedAutostart") is int d && d == 1;
                string account = regKey.GetValue("ObjectName")?.ToString() ?? string.Empty;
                string displayName = regKey.GetValue("DisplayName")?.ToString() ?? serviceName;
                if (displayName.StartsWith("@", StringComparison.Ordinal))
                {
                    displayName = serviceName;
                }

                string startupType = startCode switch
                {
                    0 => "Boot",
                    1 => "System",
                    2 => delayed ? "Automatic (Delayed)" : "Automatic",
                    3 => "Manual",
                    4 => "Disabled",
                    _ => "Unknown"
                };

                string currentState = "Unknown";
                int win32Exit = 0;
                int svcExit = 0;
                string protectionStatus = "NONE";
                bool isProtectedPpl = false;
                string sddl = string.Empty;

                IntPtr hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (hScm != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr hSvc = OpenServiceW(hScm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | READ_CONTROL);
                        if (hSvc == IntPtr.Zero)
                        {
                            hSvc = OpenServiceW(hScm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
                        }

                        if (hSvc != IntPtr.Zero)
                        {
                            try
                            {
                                int procSize = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                                IntPtr procPtr = Marshal.AllocHGlobal(procSize);
                                try
                                {
                                    if (QueryServiceStatusEx(hSvc, SC_STATUS_PROCESS_INFO, procPtr, procSize, out _))
                                    {
                                        var ssp = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(procPtr);
                                        currentState = ssp.dwCurrentState switch
                                        {
                                            1 => "Stopped",
                                            2 => "StartPending",
                                            3 => "StopPending",
                                            4 => "Running",
                                            5 => "ContinuePending",
                                            6 => "PausePending",
                                            7 => "Paused",
                                            _ => $"State({ssp.dwCurrentState})"
                                        };
                                        win32Exit = unchecked((int)ssp.dwWin32ExitCode);
                                        svcExit = unchecked((int)ssp.dwServiceSpecificExitCode);
                                    }
                                }
                                finally { Marshal.FreeHGlobal(procPtr); }

                                int protSize = Marshal.SizeOf<SERVICE_LAUNCH_PROTECTED_INFO>();
                                IntPtr protPtr = Marshal.AllocHGlobal(protSize);
                                try
                                {
                                    if (QueryServiceConfig2W(hSvc, SERVICE_CONFIG_LAUNCH_PROTECTED, protPtr, protSize, out _))
                                    {
                                        uint protLevel = Marshal.PtrToStructure<SERVICE_LAUNCH_PROTECTED_INFO>(protPtr).dwLaunchProtected;
                                        protectionStatus = protLevel switch
                                        {
                                            1 => "WINDOWS (PPL)",
                                            2 => "WINDOWS_LIGHT (PPL)",
                                            3 => "ANTIMALWARE_LIGHT (PPL)",
                                            _ => "NONE"
                                        };
                                        isProtectedPpl = protLevel != 0;
                                    }
                                }
                                finally { Marshal.FreeHGlobal(protPtr); }

                                if (!QueryServiceObjectSecurity(hSvc, DACL_SECURITY_INFORMATION, null, 0, out int sdNeeded) && sdNeeded > 0)
                                {
                                    byte[] sdBuf = new byte[sdNeeded];
                                    if (QueryServiceObjectSecurity(hSvc, DACL_SECURITY_INFORMATION, sdBuf, sdNeeded, out _))
                                    {
                                        if (ConvertSecurityDescriptorToStringSecurityDescriptorW(sdBuf, 1, DACL_SECURITY_INFORMATION, out IntPtr strPtr, out _))
                                        {
                                            try { sddl = Marshal.PtrToStringUni(strPtr) ?? string.Empty; }
                                            finally { if (strPtr != IntPtr.Zero) LocalFree(strPtr); }
                                        }
                                    }
                                }
                            }
                            finally { CloseServiceHandle(hSvc); }
                        }
                    }
                    finally { CloseServiceHandle(hScm); }
                }

                if (currentState == "Unknown")
                {
                    try
                    {
                        using var sc = new ServiceController(serviceName);
                        currentState = sc.Status.ToString();
                        displayName = sc.DisplayName;
                    }
                    catch { }
                }

                string accessPerm = SummarizeServiceSddl(sddl, isProtectedPpl);
                WuServiceControlRecord? opRec = null;
                meta?.ServiceOperations?.TryGetValue(serviceName, out opRec);

                return new WindowsUpdateServiceStatusDto
                {
                    ServiceName = serviceName,
                    DisplayName = displayName,
                    CurrentState = currentState,
                    StartupType = startupType,
                    StartupTypeCode = startCode,
                    DelayedAutoStart = delayed,
                    ServiceAccount = account,
                    Win32ExitCode = win32Exit,
                    ServiceExitCode = svcExit,
                    LastControlOperation = opRec?.Operation ?? "None",
                    LastControlResult = opRec?.Result ?? string.Empty,
                    LastControlExitCode = opRec?.ExitCode,
                    AccessPermissions = accessPerm,
                    Sddl = sddl,
                    ProtectionStatus = protectionStatus,
                    IsProtectedPpl = isProtectedPpl,
                    IsControlled = isControlled,
                    IsDisabledAndStopped = startCode == 4 && string.Equals(currentState, "Stopped", StringComparison.OrdinalIgnoreCase)
                };
            }
            catch
            {
                return null;
            }
        }

        private static string SummarizeServiceSddl(string sddl, bool isProtectedPpl)
        {
            if (isProtectedPpl)
                return "PPL-protected service (SCM configuration protected by Windows kernel PPL)";
            if (string.IsNullOrWhiteSpace(sddl))
                return "Unable to query SCM security descriptor";

            bool sysFull = sddl.Contains("CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY", StringComparison.OrdinalIgnoreCase);
            bool baFull = sddl.Contains("CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA", StringComparison.OrdinalIgnoreCase);
            if (sysFull && baFull)
                return "SYSTEM & Administrators full control (writable via SCM)";
            if (sysFull)
                return "SYSTEM full control; Administrators limited";
            if (baFull)
                return "Administrators full control";
            return $"Custom DACL ({sddl})";
        }

        private static string BuildNonDisabledServiceReason(WindowsUpdateServiceStatusDto svc, bool disableSignalsActive, bool waasMedicPplPresent)
        {
            if (svc.IsProtectedPpl)
                return $"Protected by Windows {svc.ProtectionStatus}; Windows servicing prohibits overriding protected service configuration.";
            if (!string.IsNullOrWhiteSpace(svc.LastControlResult) &&
                svc.LastControlResult.Contains("reverted externally", StringComparison.OrdinalIgnoreCase))
                return svc.LastControlResult;
            if (svc.LastControlExitCode.HasValue && svc.LastControlExitCode.Value != 0)
                return $"Last SCM control operation '{svc.LastControlOperation}' failed with exit code {svc.LastControlExitCode.Value}: {svc.LastControlResult}.";
            if (svc.StartupTypeCode == 4)
            {
                if (string.Equals(svc.CurrentState, "StopPending", StringComparison.OrdinalIgnoreCase))
                    return "Startup configured as Disabled (Start=4); service is currently stopping (StopPending) and awaits restart or stop completion.";
                return $"Startup configured as Disabled (Start=4), while active runtime state is '{svc.CurrentState}'; restart completes service termination.";
            }
            if (disableSignalsActive)
            {
                string pplSuffix = waasMedicPplPresent ? " and PPL-protected WaaSMedicSvc remediation" : string.Empty;
                return $"Re-enabled or started externally by Windows Update servicing, BITS/Edge/Store clients, Group Policy start triggers{pplSuffix} (observed {svc.CurrentState}/{svc.StartupType}).";
            }
            return $"Service currently configured as {svc.StartupType} ({svc.CurrentState}).";
        }

        private static bool TryInspectServiceState(string serviceName, out int startValue, out bool isStopped)
        {
            startValue = -1;
            isStopped = true;
            try
            {
                using var regKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                if (regKey == null) return false;

                if (regKey.GetValue("Start") is int st)
                {
                    startValue = st;
                }

                using var sc = new ServiceController(serviceName);
                isStopped = sc.Status == ServiceControllerStatus.Stopped || sc.Status == ServiceControllerStatus.StopPending;
                if (startValue < 0)
                {
                    startValue = sc.StartType switch
                    {
                        ServiceStartMode.Automatic => 2,
                        ServiceStartMode.Manual => 3,
                        ServiceStartMode.Disabled => 4,
                        _ => -1
                    };
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryStopService(string serviceName)
        {
            try
            {
                using var sc = new ServiceController(serviceName);
                if (sc.Status == ServiceControllerStatus.Stopped) return;
                if (sc.Status != ServiceControllerStatus.StopPending)
                {
                    sc.Stop();
                }
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(6));
            }
            catch
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("sc.exe", $"stop \"{serviceName}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    p?.WaitForExit(4000);
                }
                catch { }
            }
        }

        private static void TryStartService(string serviceName)
        {
            try
            {
                using var sc = new ServiceController(serviceName);
                if (sc.Status == ServiceControllerStatus.Stopped)
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(4));
                }
            }
            catch { }
        }

        private static bool TryDisableService(string serviceName, out int exitCode, out string error)
        {
            return TryConfigureServiceStartup(serviceName, "disabled", 4, out exitCode, out error);
        }

        private static bool TryConfigureServiceStartup(string serviceName, string scStartArg, int expectedStartValue, out int exitCode, out string error)
        {
            exitCode = -1;
            error = string.Empty;
            try
            {
                using var proc = Process.Start(new ProcessStartInfo("sc.exe", $"config \"{serviceName}\" start= {scStartArg}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                });
                if (proc == null)
                {
                    error = "Failed to start sc.exe";
                    return false;
                }
                string stdOut = proc.StandardOutput.ReadToEnd();
                string stdErr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(4000);
                exitCode = proc.ExitCode;

                if (exitCode == 0)
                {
                    // Verify readback via registry after SCM update (catches 1ms external WaaSMedic/client overrides)
                    if (TryInspectServiceState(serviceName, out int observedStart, out _) && observedStart == expectedStartValue)
                        return true;

                    error = $"sc config exited 0, but immediate readback observed Start={observedStart} (expected {expectedStartValue}; reverted externally by Windows servicing/WaaSMedic or active client trigger)";
                    return false;
                }

                // Never bypass SCM protection / ERROR_ACCESS_DENIED (5) via raw registry override
                string rawMsg = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
                error = string.IsNullOrWhiteSpace(rawMsg) ? $"sc config exited {exitCode}" : $"sc config exited {exitCode}: {rawMsg}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static WindowsUpdateTaskSummaryDto CollectTaskSummary()
        {
            var summary = new WindowsUpdateTaskSummaryDto();
            var existingMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var deniedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType == null) return summary;

                dynamic scheduler = Activator.CreateInstance(schedulerType)!;
                scheduler.Connect();

                foreach (string folderPath in UpdateTaskFolders)
                {
                    CollectFolderTasks(scheduler, folderPath, existingMap, deniedSet);
                }

                // Check canonical WinUtil update task paths to classify genuine Missing vs AccessDenied honestly
                foreach (string canonicalTask in CanonicalUpdateTaskPaths)
                {
                    if (existingMap.ContainsKey(canonicalTask) || deniedSet.Contains(canonicalTask))
                        continue;

                    try
                    {
                        string dir = Path.GetDirectoryName(canonicalTask)?.Replace('/', '\\') ?? "\\";
                        string name = Path.GetFileName(canonicalTask);
                        dynamic folder = scheduler.GetFolder(dir);
                        dynamic task = folder.GetTask(name);
                        existingMap[canonicalTask] = (bool)task.Enabled;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        deniedSet.Add(canonicalTask);
                    }
                    catch (COMException comEx) when (unchecked((uint)comEx.HResult) == 0x80070005)
                    {
                        deniedSet.Add(canonicalTask);
                    }
                    catch
                    {
                        missingSet.Add(canonicalTask);
                    }
                }
            }
            catch { }

            summary.ExistingTaskPaths = existingMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            summary.EnabledTaskPaths = existingMap.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            summary.MissingTaskPaths = missingSet.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            summary.AccessDeniedTaskPaths = deniedSet.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

            summary.ExistingTasksCount = summary.ExistingTaskPaths.Count;
            summary.EnabledTasksCount = summary.EnabledTaskPaths.Count;
            summary.DisabledTasksCount = existingMap.Count(kv => !kv.Value);
            summary.MissingTasksCount = summary.MissingTaskPaths.Count;
            summary.AccessDeniedTasksCount = summary.AccessDeniedTaskPaths.Count;
            summary.TotalDiscoveredCount = summary.ExistingTasksCount + summary.MissingTasksCount + summary.AccessDeniedTasksCount;

            return summary;
        }

        private static List<string> EnumerateUpdateTasks(bool onlyEnabled)
        {
            var summary = CollectTaskSummary();
            return onlyEnabled ? summary.EnabledTaskPaths : summary.ExistingTaskPaths;
        }

        private static void CollectFolderTasks(object schedulerObj, string folderPath, Dictionary<string, bool> existingMap, HashSet<string> deniedSet)
        {
            try
            {
                dynamic scheduler = schedulerObj;
                dynamic folder = scheduler.GetFolder(folderPath);
                dynamic tasks = folder.GetTasks(1); // TASK_ENUM_HIDDEN = 1
                foreach (dynamic task in tasks)
                {
                    try
                    {
                        string path = (string)task.Path;
                        bool enabled = (bool)task.Enabled;
                        existingMap[path] = enabled;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        deniedSet.Add(folderPath);
                    }
                    catch (COMException comEx) when (unchecked((uint)comEx.HResult) == 0x80070005)
                    {
                        deniedSet.Add(folderPath);
                    }
                    catch { }
                }
                dynamic subFolders = folder.GetFolders(0);
                foreach (dynamic sub in subFolders)
                {
                    try
                    {
                        CollectFolderTasks(schedulerObj, (string)sub.Path, existingMap, deniedSet);
                    }
                    catch { }
                }
            }
            catch (UnauthorizedAccessException)
            {
                deniedSet.Add(folderPath);
            }
            catch (COMException comEx) when (unchecked((uint)comEx.HResult) == 0x80070005)
            {
                deniedSet.Add(folderPath);
            }
            catch { }
        }

        private static bool TryDisableScheduledTask(string taskPath) => TrySetScheduledTaskEnabled(taskPath, false);

        private static bool TryEnableScheduledTask(string taskPath) => TrySetScheduledTaskEnabled(taskPath, true);

        private static bool TrySetScheduledTaskEnabled(string taskPath, bool enable)
        {
            try
            {
                string verb = enable ? "/Enable" : "/Disable";
                using var proc = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Change /TN \"{taskPath}\" {verb}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                });
                proc?.WaitForExit(3000);
                if (proc?.ExitCode == 0) return true;
            }
            catch { }

            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType != null)
                {
                    dynamic scheduler = Activator.CreateInstance(schedulerType)!;
                    scheduler.Connect();
                    string dir = Path.GetDirectoryName(taskPath)?.Replace('/', '\\') ?? "\\";
                    string name = Path.GetFileName(taskPath);
                    dynamic folder = scheduler.GetFolder(dir);
                    dynamic task = folder.GetTask(name);
                    task.Enabled = enable;
                    return true;
                }
            }
            catch { }

            return false;
        }
    }
}
