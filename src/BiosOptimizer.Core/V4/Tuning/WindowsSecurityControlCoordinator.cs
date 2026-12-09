#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Tuning
{
    public sealed class WindowsSecurityLiveSnapshot
    {
        public bool IsSupported { get; set; } = true;
        public string UnsupportedReason { get; set; } = string.Empty;
        public bool IsTamperProtected { get; set; }
        public string TamperProtectionSource { get; set; } = "Unknown";
        public bool SecurityHealthServiceRunning { get; set; }
        public bool SecurityCenterServiceRunning { get; set; }

        // Defender runtime & preferences
        public bool DefenderWmiAvailable { get; set; }
        public bool AntivirusEnabled { get; set; } = true;
        public bool RealTimeProtectionEnabled { get; set; } = true;
        public bool BehaviorMonitorEnabled { get; set; } = true;
        public bool IoavProtectionEnabled { get; set; } = true;
        public bool OnAccessProtectionEnabled { get; set; } = true;
        public bool DisableRealtimeMonitoring { get; set; }
        public bool DisableBehaviorMonitoring { get; set; }
        public bool DisableIoavProtection { get; set; }
        public bool DisableScriptScanning { get; set; }
        public bool DisableBlockAtFirstSeen { get; set; }
        public bool DisableCatchupFullScan { get; set; }
        public bool DisableCatchupQuickScan { get; set; }
        public int MapsReporting { get; set; } = 2;
        public int SubmitSamplesConsent { get; set; } = 1;
        public int PuaProtection { get; set; } = 1;
        public int EnableControlledFolderAccess { get; set; }
        public int EnableNetworkProtection { get; set; }
        public int ScanScheduleDay { get; set; }
        public bool ScheduledScanTaskEnabled { get; set; }
        public bool ScheduledScanTaskExists { get; set; }

        // Windows Defender Policy keys
        public int? PolicyDisableAntiSpyware { get; set; }
        public int? PolicyDisableRealtimeMonitoring { get; set; }
        public int? PolicyDisableBehaviorMonitoring { get; set; }
        public int? PolicyDisableIoavProtection { get; set; }
        public int? PolicyDisableOnAccessProtection { get; set; }
        public int? PolicySpynetReporting { get; set; }
        public int? PolicySubmitSamplesConsent { get; set; }
        public int? PolicyPuaProtection { get; set; }

        // Windows Firewall profiles (true = ON, false = OFF, null = unavailable)
        public bool? FirewallDomainEnabled { get; set; }
        public bool? FirewallPrivateEnabled { get; set; }
        public bool? FirewallPublicEnabled { get; set; }
        public bool FirewallServiceAvailable { get; set; } = true;

        // SmartScreen & Reputation keys
        public int? PolicyEnableSmartScreen { get; set; }
        public string? ExplorerSmartScreenEnabled { get; set; }
        public int? AppHostWebContentEval { get; set; }
        public int? PolicyEdgeSmartScreen { get; set; }
        public int? PolicyEdgeSmartScreenPua { get; set; }

        // Exploit protection system mitigation options present
        public bool SystemExploitMitigationsPresent { get; set; } = true;

        // Cross-device OS / Third-party AV / Enterprise GPO-MDM metadata
        public WindowsOsCompatibilityDto? OsCompatibility { get; set; }
    }

    /// <summary>
    /// Canonical Dashboard Quick Optimize coordinator for user-confirmed Permanent Windows Security Disable
    /// and its transactional restoration. Never invoked automatically or by optimization profiles.
    /// Never bypasses Tamper Protection, organizational policy, PPL boundaries, TPM, Secure Boot, BitLocker, or UAC.
    /// Reports independent component-level readback states honestly (DISABLED, ALREADY_DISABLED, BLOCKED, UNSUPPORTED, FAILED).
    /// </summary>
    public static class WindowsSecurityControlCoordinator
    {
        public const string DefenderPolicyBase = @"SOFTWARE\Policies\Microsoft\Windows Defender";
        public const string DefenderRtpPolicy = @"SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection";
        public const string DefenderSpynetPolicy = @"SOFTWARE\Policies\Microsoft\Windows Defender\Spynet";
        public const string DefenderScanPolicy = @"SOFTWARE\Policies\Microsoft\Windows Defender\Scan";
        public const string SystemPolicySubKey = @"SOFTWARE\Policies\Microsoft\Windows\System";
        public const string ExplorerSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer";
        public const string AppHostSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppHost";
        public const string EdgePolicySubKey = @"SOFTWARE\Policies\Microsoft\Edge";
        public const string ScheduledScanTaskPath = @"\Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan";

        /// <summary>Optional async-local test hooks to isolate host Defender/Firewall/Registry safely across parallel unit tests.</summary>
        private static readonly System.Threading.AsyncLocal<Func<WindowsSecurityLiveSnapshot>?> _probeHook = new();
        private static readonly System.Threading.AsyncLocal<Func<string, WindowsSecurityLiveSnapshot, (bool Success, bool Blocked, string? Message)>?> _applyComponentHook = new();
        private static readonly System.Threading.AsyncLocal<Func<string?, V4RollbackEngine?, (bool Success, bool RequiresRestart, string Message)>?> _restoreHook = new();
        private static readonly System.Threading.AsyncLocal<string?> _backupRootOverrideForTests = new();

        public static Func<WindowsSecurityLiveSnapshot>? ProbeHook
        {
            get => _probeHook.Value;
            set => _probeHook.Value = value;
        }
        public static Func<string, WindowsSecurityLiveSnapshot, (bool Success, bool Blocked, string? Message)>? ApplyComponentHook
        {
            get => _applyComponentHook.Value;
            set => _applyComponentHook.Value = value;
        }
        public static Func<string?, V4RollbackEngine?, (bool Success, bool RequiresRestart, string Message)>? RestoreHook
        {
            get => _restoreHook.Value;
            set => _restoreHook.Value = value;
        }
        public static string? BackupRootOverrideForTests
        {
            get => _backupRootOverrideForTests.Value;
            set => _backupRootOverrideForTests.Value = value;
        }

        private sealed class SecurityBackupState
        {
            public string LastBatchId { get; set; } = string.Empty;
            public List<string> PendingBatchIds { get; set; } = new();
            public string LastAction { get; set; } = string.Empty; // "DISABLE" | "RESTORE"
            public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
            public WindowsSecurityLiveSnapshot? BaselineSnapshot { get; set; }
            public Dictionary<string, string> ComponentResults { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static string GetBackupRoot() =>
            BackupRootOverrideForTests ??
            Path.Combine(BiosOptimizer.Core.Common.HostIsolation.CommonAppData, "ErrorOptimizer", "backups", "WindowsSecurity");

        private static string GetMetadataPath() => Path.Combine(GetBackupRoot(), "security_last_state.json");

        private static SecurityBackupState? LoadBackupState()
        {
            try
            {
                string path = GetMetadataPath();
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<SecurityBackupState>(File.ReadAllText(path));
            }
            catch
            {
                return null;
            }
        }

        private static void SaveBackupState(SecurityBackupState state)
        {
            try
            {
                string path = GetMetadataPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static List<string> BuildWarnings() => new()
        {
            "CRITICAL SECURITY WARNING: Disabling Windows Security protections substantially increases exposure to malware, ransomware, malicious downloads, phishing links, and network attacks.",
            "Components under Windows Defender Tamper Protection or organizational Group Policy are NEVER forcefully bypassed and will be reported as BLOCKED.",
            "Hardware & boot protections (Secure Boot, TPM 2.0, BitLocker, and UAC) remain protected and untouched.",
            "Original settings are backed up before mutation and can be restored via Backup & Restore or Dashboard recovery."
        };

        public static WindowsSecurityControlStatusDto GetStatus()
        {
            var snap = CaptureLiveSnapshot();
            var meta = LoadBackupState();
            return BuildStatusDto(snap, meta, initialBaseline: null);
        }

        public static WindowsSecurityControlResultDto ExecuteDisable(
            WindowsSecurityControlRequestDto? request,
            V4RollbackEngine? rollbackEngine = null)
        {
            var initialSnap = CaptureLiveSnapshot();
            var meta = LoadBackupState();
            var initialStatus = BuildStatusDto(initialSnap, meta, initialBaseline: null);
            string execIdentity = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext().IsRunningAsSystem
                ? @"NT AUTHORITY\SYSTEM"
                : Environment.UserName;

            if (!initialSnap.IsSupported)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "UNSUPPORTED",
                    Message = initialSnap.UnsupportedReason,
                    ExecutionIdentity = execIdentity,
                    Components = initialStatus.Components,
                    Warnings = BuildWarnings(),
                    UpdatedStatus = initialStatus
                };
            }

            if (request == null || !request.Confirmed || !request.WarningAcknowledged)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_CONFIRMATION",
                    Message = "Both security risk acknowledgment and explicit final confirmation are required before disabling Windows Security protections.",
                    ExecutionIdentity = execIdentity,
                    Components = initialStatus.Components,
                    Warnings = BuildWarnings(),
                    UpdatedStatus = initialStatus
                };
            }

            if (!request.CallerIsElevated)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_ADMIN",
                    Message = "Administrator elevation is required to configure Windows Security, Defender, Firewall, and SmartScreen policies.",
                    ExecutionIdentity = execIdentity,
                    Components = initialStatus.Components,
                    Warnings = BuildWarnings(),
                    UpdatedStatus = initialStatus
                };
            }

            // Idempotent check: if ALL supported & non-blocked components are already disabled and there are no active components, avoid redundant writes
            if (initialStatus.AllComponentsDisabled)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = true,
                    Outcome = "ALREADY_OPTIMIZED",
                    Verified = true,
                    RequiresRestart = false,
                    AlreadyDisabledCount = initialStatus.DisabledOrAlreadyCount,
                    UnsupportedCount = initialStatus.UnsupportedCount,
                    Message = "All applicable Windows Security components are already disabled and verified.",
                    ExecutionIdentity = execIdentity,
                    Components = initialStatus.Components,
                    Warnings = BuildWarnings(),
                    UpdatedStatus = initialStatus
                };
            }

            if (ApplyComponentHook == null && SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "FAILED",
                    Message = "Host Windows Security mutation blocked in test environment without ApplyComponentHook.",
                    ExecutionIdentity = execIdentity,
                    Components = initialStatus.Components,
                    Warnings = BuildWarnings(),
                    UpdatedStatus = initialStatus
                };
            }

            string batchId = string.IsNullOrWhiteSpace(request.BatchId)
                ? $"sec_disable_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..32]
                : request.BatchId;
            rollbackEngine ??= new V4RollbackEngine();

            var frozenInitialSnap = JsonSerializer.Deserialize<WindowsSecurityLiveSnapshot>(
                JsonSerializer.Serialize(initialSnap)) ?? initialSnap;

            // Capture original baseline snapshot before mutating anything
            var baselineToPersist = meta?.LastAction == "DISABLE" && meta.BaselineSnapshot != null
                ? meta.BaselineSnapshot
                : frozenInitialSnap;

            var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var blockedNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            ApplyAllSupportedComponents(frozenInitialSnap, batchId, rollbackEngine, failures, blockedNotes);

            // Allow MsMpEng.exe up to 8s to settle asynchronous policy/WMI updates before final independent readback
            var afterSnap = CaptureLiveSnapshot();
            if (ApplyComponentHook == null && !frozenInitialSnap.IsTamperProtected && frozenInitialSnap.DefenderWmiAvailable &&
                (afterSnap.RealTimeProtectionEnabled || afterSnap.BehaviorMonitorEnabled))
            {
                for (int i = 0; i < 16; i++)
                {
                    System.Threading.Thread.Sleep(500);
                    afterSnap = CaptureLiveSnapshot();
                    if (!afterSnap.RealTimeProtectionEnabled && !afterSnap.BehaviorMonitorEnabled)
                        break;
                }
            }
            var postStatus = BuildStatusDto(afterSnap, meta: null, initialBaseline: frozenInitialSnap, failures: failures, blockedNotes: blockedNotes, lastBatchId: batchId);

            int disabledNow = postStatus.Components.Count(c => c.Status == "DISABLED");
            int alreadyDisabled = postStatus.Components.Count(c => c.Status == "ALREADY_DISABLED");
            int blocked = postStatus.Components.Count(c => c.Status == "BLOCKED");
            int unsupported = postStatus.Components.Count(c => c.Status == "UNSUPPORTED");
            int failed = postStatus.Components.Count(c => c.Status == "FAILED" || c.Status == "ACTIVE");

            var pendingBatches = meta?.LastAction == "DISABLE" && meta.PendingBatchIds != null
                ? new List<string>(meta.PendingBatchIds)
                : new List<string>();
            if (!pendingBatches.Contains(batchId, StringComparer.OrdinalIgnoreCase))
                pendingBatches.Add(batchId);
            string activeLastBatch = (disabledNow > 0 || string.IsNullOrWhiteSpace(meta?.LastBatchId))
                ? batchId
                : meta!.LastBatchId;

            var stateMap = postStatus.Components.ToDictionary(c => c.Id, c => c.Status, StringComparer.OrdinalIgnoreCase);
            SaveBackupState(new SecurityBackupState
            {
                LastBatchId = activeLastBatch,
                PendingBatchIds = pendingBatches,
                LastAction = "DISABLE",
                TimestampUtc = DateTime.UtcNow,
                BaselineSnapshot = baselineToPersist,
                ComponentResults = stateMap
            });

            if (disabledNow > 0 && ApplyComponentHook == null)
            {
                try
                {
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordApplied(
                        "SECURITY:WINDOWS_SECURITY_FULL_DISABLE",
                        "quick.security.permanent_disable",
                        "Dashboard",
                        "WindowsSecurityControlCoordinator",
                        initialStatus.State,
                        postStatus.LiveStatus,
                        verified: blocked == 0 && failed == 0,
                        rollbackAvailable: true,
                        batchId,
                        "WindowsSecurityControl");
                }
                catch { }
            }

            string outcome;
            bool success;
            if (blocked == 0 && unsupported == 0 && failed == 0 && (disabledNow > 0 || alreadyDisabled > 0))
            {
                outcome = disabledNow > 0 ? "VERIFIED" : "ALREADY_OPTIMIZED";
                success = true;
            }
            else if (disabledNow > 0 || alreadyDisabled > 0)
            {
                // Partially completed must ALWAYS be reported as PARTIAL, never full SUCCESS/VERIFIED
                outcome = "PARTIAL";
                success = true;
            }
            else if (blocked > 0 && failed == 0)
            {
                outcome = "BLOCKED";
                success = false;
            }
            else
            {
                outcome = "FAILED";
                success = false;
            }

            string msg = outcome switch
            {
                "VERIFIED" => $"Verified {disabledNow} Windows Security component(s) disabled ({alreadyDisabled} already disabled). Rollback batch: {batchId}.",
                "ALREADY_OPTIMIZED" => "All applicable Windows Security components are already disabled and verified.",
                "PARTIAL" => $"Partial completion: {disabledNow} disabled, {alreadyDisabled} already disabled, {blocked} blocked, {unsupported} unsupported, {failed} failed.",
                "BLOCKED" => $"Blocked: {blocked} component(s) restricted by Windows protections ({(initialSnap.IsTamperProtected ? "Tamper Protection active" : "OS policy/PPL")}).",
                _ => $"Windows Security disable did not verify cleanly ({failed} failed, {blocked} blocked)."
            };

            return new WindowsSecurityControlResultDto
            {
                Success = success,
                Outcome = outcome,
                BatchId = batchId,
                Verified = outcome is "VERIFIED" or "ALREADY_OPTIMIZED",
                RequiresRestart = false,
                Message = msg,
                ExecutionIdentity = execIdentity,
                DisabledCount = disabledNow,
                AlreadyDisabledCount = alreadyDisabled,
                BlockedCount = blocked,
                UnsupportedCount = unsupported,
                FailedCount = failed,
                Components = postStatus.Components,
                Warnings = BuildWarnings(),
                UpdatedStatus = GetStatus()
            };
        }

        public static WindowsSecurityControlResultDto ExecuteRestore(
            WindowsSecurityControlRequestDto? request = null,
            V4RollbackEngine? rollbackEngine = null)
        {
            string execIdentity = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.CaptureDeviceContext().IsRunningAsSystem
                ? @"NT AUTHORITY\SYSTEM"
                : Environment.UserName;

            if (request != null && !request.CallerIsElevated)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "REQUIRES_ADMIN",
                    Message = "Administrator elevation required to restore Windows Security settings.",
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetStatus()
                };
            }

            var meta = LoadBackupState();
            string? batchId = !string.IsNullOrWhiteSpace(request?.BatchId)
                ? request!.BatchId
                : meta?.LastBatchId;

            rollbackEngine ??= new V4RollbackEngine();

            if (RestoreHook != null)
            {
                var hook = RestoreHook(batchId, rollbackEngine);
                return new WindowsSecurityControlResultDto
                {
                    Success = hook.Success,
                    Outcome = hook.Success ? "RESTORED" : "FAILED",
                    BatchId = batchId ?? string.Empty,
                    Verified = hook.Success,
                    RequiresRestart = hook.RequiresRestart,
                    Message = hook.Message,
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetStatus()
                };
            }

            if (SystemPerformanceOptimizer.IsTestExecutionEnvironment())
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "FAILED",
                    Message = "Host Windows Security restore blocked in test environment without RestoreHook.",
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetStatus()
                };
            }

            try
            {
                int restored = 0;
                int failed = 0;
                var batchesToRollback = new List<string>();
                if (!string.IsNullOrWhiteSpace(request?.BatchId))
                {
                    batchesToRollback.Add(request.BatchId);
                }
                else
                {
                    if (meta?.PendingBatchIds != null)
                    {
                        for (int i = meta.PendingBatchIds.Count - 1; i >= 0; i--)
                        {
                            string b = meta.PendingBatchIds[i];
                            if (!string.IsNullOrWhiteSpace(b) && !batchesToRollback.Contains(b, StringComparer.OrdinalIgnoreCase))
                                batchesToRollback.Add(b);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(batchId) && !batchesToRollback.Contains(batchId, StringComparer.OrdinalIgnoreCase))
                        batchesToRollback.Add(batchId);
                }

                foreach (string b in batchesToRollback)
                {
                    rollbackEngine.RollbackBatch(b, out int br, out int bf, out _);
                    restored += br;
                    failed += bf;
                }

                // Explicit BaselineSnapshot fallback/verification restore for Firewall, SmartScreen, ADMX policies, Scheduled Task & MpPreference
                var baseSnap = meta?.BaselineSnapshot;
                if (baseSnap != null)
                {
                    RestoreExplicitFromBaselineSnapshot(baseSnap);
                }
                else if (!CaptureLiveSnapshot().IsTamperProtected)
                {
                    // Safe minimal policy cleanup even if no BaselineSnapshot file exists
                    RestoreHklmDword(DefenderRtpPolicy, "DisableRealtimeMonitoring", null);
                    RestoreHklmDword(DefenderSpynetPolicy, "SpynetReporting", null);
                    RestoreHklmDword(DefenderSpynetPolicy, "SubmitSamplesConsent", null);
                    RestoreHklmDword(DefenderPolicyBase, "PUAProtection", null);
                    RestoreHklmDword(DefenderScanPolicy, "ScheduleDay", null);
                    RestoreHklmDword(SystemPolicySubKey, "EnableSmartScreen", null);
                    RestoreHklmString(ExplorerSubKey, "SmartScreenEnabled", null);
                    RestoreHkcuDword(AppHostSubKey, "EnableWebContentEvaluation", null);
                    RestoreHklmDword(EdgePolicySubKey, "SmartScreenEnabled", null);
                    RestoreHklmDword(EdgePolicySubKey, "SmartScreenPuaEnabled", null);
                    RunNetsh("advfirewall set allprofiles state on");
                }

                // Allow MsMpEng.exe up to 4s to re-enable RTP if baseline had it enabled
                if (baseSnap?.RealTimeProtectionEnabled == true && !CaptureLiveSnapshot().IsTamperProtected)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        if (CaptureLiveSnapshot().RealTimeProtectionEnabled) break;
                        System.Threading.Thread.Sleep(500);
                    }
                }

                SaveBackupState(new SecurityBackupState
                {
                    LastBatchId = batchId ?? string.Empty,
                    PendingBatchIds = new List<string>(),
                    LastAction = "RESTORE",
                    TimestampUtc = DateTime.UtcNow,
                    BaselineSnapshot = baseSnap
                });

                try
                {
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordRollback(
                        "SECURITY:WINDOWS_SECURITY_FULL_DISABLE",
                        "Restored");
                }
                catch { }

                bool ok = failed == 0;
                return new WindowsSecurityControlResultDto
                {
                    Success = ok,
                    Outcome = ok ? "RESTORED" : "PARTIAL",
                    BatchId = batchId ?? string.Empty,
                    Verified = ok,
                    Message = ok
                        ? $"Restored backed-up Windows Security settings ({restored} transaction(s))."
                        : $"Restored {restored} transaction(s), {failed} failed.",
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetStatus()
                };
            }
            catch (Exception ex)
            {
                return new WindowsSecurityControlResultDto
                {
                    Success = false,
                    Outcome = "FAILED",
                    BatchId = batchId ?? string.Empty,
                    Message = $"Windows Security restore failed: {ex.Message}",
                    ExecutionIdentity = execIdentity,
                    UpdatedStatus = GetStatus()
                };
            }
        }

        private static void ApplyAllSupportedComponents(
            WindowsSecurityLiveSnapshot initial,
            string batchId,
            V4RollbackEngine rollbackEngine,
            Dictionary<string, string> failures,
            Dictionary<string, string> blockedNotes)
        {
            // 1. Microsoft Defender preferences & policies (ONLY if Tamper Protection is OFF; never bypass Tamper Protection!)
            bool needsRt = initial.RealTimeProtectionEnabled || !initial.DisableRealtimeMonitoring;
            bool needsCloud = initial.MapsReporting != 0 || !initial.DisableBlockAtFirstSeen;
            bool needsSamples = initial.SubmitSamplesConsent != 2;
            bool needsBehavior = initial.BehaviorMonitorEnabled || !initial.DisableBehaviorMonitoring;
            bool needsAvConfig = initial.IoavProtectionEnabled || !initial.DisableIoavProtection || !initial.DisableScriptScanning;
            bool needsSched = initial.ScanScheduleDay != 8 || (initial.ScheduledScanTaskExists && initial.ScheduledScanTaskEnabled);
            bool needsPua = initial.PuaProtection != 0 || initial.PolicyPuaProtection != 0;
            bool needsNetProt = initial.EnableNetworkProtection != 0;
            bool needsCfa = initial.EnableControlledFolderAccess != 0;

            bool defenderNeedsMutation = needsRt || needsCloud || needsSamples || needsBehavior ||
                                         needsAvConfig || needsSched || needsPua || needsNetProt || needsCfa;

            if (initial.IsTamperProtected)
            {
                const string tpMsg = "Blocked by Windows Defender Tamper Protection; cannot be modified without disabling Tamper Protection in Windows Security.";
                foreach (var id in new[]
                {
                    "defender.realtime", "defender.cloud", "defender.samples", "defender.behavior",
                    "defender.av_config", "defender.scheduled_scan", "smartscreen.pua",
                    "security.network_protection", "security.controlled_folder_access"
                })
                {
                    blockedNotes[id] = tpMsg;
                }
            }
            else if (defenderNeedsMutation)
            {
                if (ApplyComponentHook != null)
                {
                    var neededDefenderIds = new List<string>();
                    if (needsRt) neededDefenderIds.Add("defender.realtime");
                    if (needsCloud) neededDefenderIds.Add("defender.cloud");
                    if (needsSamples) neededDefenderIds.Add("defender.samples");
                    if (needsBehavior) neededDefenderIds.Add("defender.behavior");
                    if (needsAvConfig) neededDefenderIds.Add("defender.av_config");
                    if (needsSched) neededDefenderIds.Add("defender.scheduled_scan");
                    if (needsPua) neededDefenderIds.Add("smartscreen.pua");
                    if (needsNetProt) neededDefenderIds.Add("security.network_protection");
                    if (needsCfa) neededDefenderIds.Add("security.controlled_folder_access");

                    foreach (var id in neededDefenderIds)
                    {
                        var r = ApplyComponentHook(id, initial);
                        if (r.Blocked) blockedNotes[id] = r.Message ?? "Blocked by OS protection.";
                        else if (!r.Success) failures[id] = r.Message ?? "Failed to apply.";
                    }
                }
                else
                {
                    // Apply non-tamper-flagged Defender ADMX Policy Keys + direct WMI MSFT_MpPreference.Set (avoids PowExcEnv.B!MTB & DefenderTamperingRestore)
                    if (needsRt)
                        WriteHklmDwordWithRollback(DefenderRtpPolicy, "DisableRealtimeMonitoring", 1, batchId, rollbackEngine, "Disable Defender Real-Time Protection Policy", out _);
                    if (needsCloud)
                        WriteHklmDwordWithRollback(DefenderSpynetPolicy, "SpynetReporting", 0, batchId, rollbackEngine, "Disable Defender Cloud MAPS Reporting Policy", out _);
                    if (needsSamples)
                        WriteHklmDwordWithRollback(DefenderSpynetPolicy, "SubmitSamplesConsent", 2, batchId, rollbackEngine, "Disable Automatic Sample Submission Policy", out _);
                    if (needsPua)
                        WriteHklmDwordWithRollback(DefenderPolicyBase, "PUAProtection", 0, batchId, rollbackEngine, "Disable PUA Protection Policy", out _);
                    if (needsSched)
                        WriteHklmDwordWithRollback(DefenderScanPolicy, "ScheduleDay", 8, batchId, rollbackEngine, "Set Defender Scheduled Scan Day to Never (8)", out _);

                    // Invoke MSFT_MpPreference.Set per group cleanly so any OS denial records the exact WMI error on the exact component(s)
                    var mpGroups = new List<(string[] ComponentIds, Dictionary<string, object?> Props)>();
                    if (needsRt)
                    {
                        mpGroups.Add((new[] { "defender.realtime" }, new Dictionary<string, object?>
                        {
                            ["DisableRealtimeMonitoring"] = true
                        }));
                    }
                    if (needsBehavior)
                    {
                        mpGroups.Add((new[] { "defender.behavior" }, new Dictionary<string, object?>
                        {
                            ["DisableBehaviorMonitoring"] = true
                        }));
                    }
                    if (needsAvConfig)
                    {
                        mpGroups.Add((new[] { "defender.av_config" }, new Dictionary<string, object?>
                        {
                            ["DisableIOAVProtection"] = true,
                            ["DisableScriptScanning"] = true
                        }));
                    }
                    if (needsCloud)
                    {
                        var cloudProps = new Dictionary<string, object?>();
                        if (initial.MapsReporting != 0) cloudProps["MAPSReporting"] = (byte)0;
                        if (!initial.DisableBlockAtFirstSeen) cloudProps["DisableBlockAtFirstSeen"] = true;
                        if (cloudProps.Count > 0)
                            mpGroups.Add((new[] { "defender.cloud" }, cloudProps));
                    }
                    if (needsSamples)
                    {
                        mpGroups.Add((new[] { "defender.samples" }, new Dictionary<string, object?>
                        {
                            ["SubmitSamplesConsent"] = (byte)2
                        }));
                    }
                    if (needsPua)
                    {
                        mpGroups.Add((new[] { "smartscreen.pua" }, new Dictionary<string, object?>
                        {
                            ["PUAProtection"] = (byte)0
                        }));
                    }
                    if (needsNetProt)
                    {
                        mpGroups.Add((new[] { "security.network_protection" }, new Dictionary<string, object?>
                        {
                            ["EnableNetworkProtection"] = (byte)0
                        }));
                    }
                    if (needsCfa)
                    {
                        mpGroups.Add((new[] { "security.controlled_folder_access" }, new Dictionary<string, object?>
                        {
                            ["EnableControlledFolderAccess"] = (byte)0
                        }));
                    }
                    if (needsSched)
                    {
                        mpGroups.Add((new[] { "defender.scheduled_scan" }, new Dictionary<string, object?>
                        {
                            ["ScanScheduleDay"] = (byte)8,
                            ["DisableCatchupFullScan"] = true,
                            ["DisableCatchupQuickScan"] = true
                        }));
                    }

                    foreach (var (compIds, props) in mpGroups)
                    {
                        var (ok, denied, err) = InvokeMpPreferenceSet(props);
                        if (!ok && !string.IsNullOrWhiteSpace(err))
                        {
                            foreach (var cid in compIds)
                            {
                                if (denied)
                                    blockedNotes[cid] = err;
                                else
                                    failures[cid] = err;
                            }
                        }
                    }

                    // Disable Windows Defender Scheduled Scan task if enabled (without overriding ACLs if denied)
                    if (initial.ScheduledScanTaskExists && initial.ScheduledScanTaskEnabled)
                    {
                        if (TryDisableScheduledTask(ScheduledScanTaskPath, out bool taskDenied, out string taskErr))
                        {
                            rollbackEngine.RecordTransaction(new V4TransactionRecord
                            {
                                BatchId = batchId,
                                TargetType = "ScheduledTask",
                                TargetIdentifier = ScheduledScanTaskPath,
                                PreviousState = "Enabled",
                                NewState = "Disabled",
                                Reason = "Disable Windows Defender Scheduled Scan task under explicit user confirmation"
                            });
                        }
                        else if (taskDenied)
                        {
                            blockedNotes["defender.scheduled_scan"] = taskErr;
                        }
                    }
                }
            }

            // 2. Windows Firewall Profiles (Domain, Private, Public)
            foreach (var (compId, profileName, currentOn) in new[]
            {
                ("firewall.domain", "Domain", initial.FirewallDomainEnabled),
                ("firewall.private", "Private", initial.FirewallPrivateEnabled),
                ("firewall.public", "Public", initial.FirewallPublicEnabled)
            })
            {
                if (!currentOn.HasValue || !currentOn.Value) continue;

                if (ApplyComponentHook != null)
                {
                    var r = ApplyComponentHook(compId, initial);
                    if (r.Blocked) blockedNotes[compId] = r.Message ?? "Blocked by Windows policy.";
                    else if (!r.Success) failures[compId] = r.Message ?? "Failed.";
                    continue;
                }

                rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "FirewallProfile",
                    TargetIdentifier = profileName,
                    PreviousState = "ON",
                    NewState = "OFF",
                    Reason = $"Disable Windows Firewall {profileName} profile under explicit user confirmation"
                });

                string netshArg = profileName.ToLowerInvariant() + "profile";
                var (ok, stdout, stderr) = RunNetsh($"advfirewall set {netshArg} state off");
                if (!ok)
                {
                    string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    if (err.Contains("Access", StringComparison.OrdinalIgnoreCase) || err.Contains("policy", StringComparison.OrdinalIgnoreCase))
                        blockedNotes[compId] = err.Trim();
                    else
                        failures[compId] = string.IsNullOrWhiteSpace(err) ? $"netsh advfirewall failed for {profileName}" : err.Trim();
                }
            }

            // 3. SmartScreen & Browser/App Reputation
            // 3a. Microsoft Defender SmartScreen (System Policy + Explorer)
            if (initial.PolicyEnableSmartScreen != 0 || !string.Equals(initial.ExplorerSmartScreenEnabled, "Off", StringComparison.OrdinalIgnoreCase))
            {
                if (ApplyComponentHook != null)
                {
                    var r = ApplyComponentHook("smartscreen.windows", initial);
                    if (r.Blocked) blockedNotes["smartscreen.windows"] = r.Message ?? "Blocked.";
                    else if (!r.Success) failures["smartscreen.windows"] = r.Message ?? "Failed.";
                }
                else
                {
                    if (!WriteHklmDwordWithRollback(SystemPolicySubKey, "EnableSmartScreen", 0, batchId, rollbackEngine,
                            "Disable Windows Defender SmartScreen Policy", out string err1))
                    {
                        failures["smartscreen.windows"] = err1;
                    }
                    if (!WriteHklmStringWithRollback(ExplorerSubKey, "SmartScreenEnabled", "Off", batchId, rollbackEngine,
                            "Disable Explorer SmartScreen", out string err2))
                    {
                        failures["smartscreen.windows"] = err2;
                    }
                }
            }

            // 3b. AppHost / Store Reputation
            if (initial.AppHostWebContentEval != 0)
            {
                if (ApplyComponentHook != null)
                {
                    var r = ApplyComponentHook("smartscreen.apphost", initial);
                    if (r.Blocked) blockedNotes["smartscreen.apphost"] = r.Message ?? "Blocked.";
                    else if (!r.Success) failures["smartscreen.apphost"] = r.Message ?? "Failed.";
                }
                else
                {
                    if (!WriteHkcuDwordWithRollback(AppHostSubKey, "EnableWebContentEvaluation", 0, batchId, rollbackEngine,
                            "Disable SmartScreen AppHost Web Content Evaluation", out string err))
                    {
                        failures["smartscreen.apphost"] = err;
                    }
                }
            }

            // 3c. Edge Browser SmartScreen & PUA Policy
            if (initial.PolicyEdgeSmartScreen != 0 || initial.PolicyEdgeSmartScreenPua != 0)
            {
                if (ApplyComponentHook != null)
                {
                    var r = ApplyComponentHook("smartscreen.edge", initial);
                    if (r.Blocked) blockedNotes["smartscreen.edge"] = r.Message ?? "Blocked.";
                    else if (!r.Success) failures["smartscreen.edge"] = r.Message ?? "Failed.";
                }
                else
                {
                    if (!WriteHklmDwordWithRollback(EdgePolicySubKey, "SmartScreenEnabled", 0, batchId, rollbackEngine,
                            "Disable Microsoft Edge SmartScreen Policy", out string err1))
                    {
                        failures["smartscreen.edge"] = err1;
                    }
                    if (!WriteHklmDwordWithRollback(EdgePolicySubKey, "SmartScreenPuaEnabled", 0, batchId, rollbackEngine,
                            "Disable Microsoft Edge SmartScreen PUA Policy", out string err2))
                    {
                        failures["smartscreen.edge"] = err2;
                    }
                }
            }
        }

        private static WindowsSecurityControlStatusDto BuildStatusDto(
            WindowsSecurityLiveSnapshot snap,
            SecurityBackupState? meta,
            WindowsSecurityLiveSnapshot? initialBaseline,
            Dictionary<string, string>? failures = null,
            Dictionary<string, string>? blockedNotes = null,
            string? lastBatchId = null)
        {
            failures ??= new(StringComparer.OrdinalIgnoreCase);
            blockedNotes ??= new(StringComparer.OrdinalIgnoreCase);

            var osCompat = snap.OsCompatibility ?? WindowsOsCompatibilityProbe.CaptureCompatibility();
            var components = new List<WindowsSecurityComponentStatusDto>();

            string EvalStatus(string id, bool isCurrentlyOff, bool supported, bool blockedByProtection, bool hadBaselineOff, out string statusReason)
            {
                if (!supported)
                {
                    statusReason = osCompat.ThirdPartyAntivirusNames.Count > 0 && (id.StartsWith("defender.", StringComparison.OrdinalIgnoreCase) || id == "smartscreen.pua" || id.StartsWith("security.network", StringComparison.OrdinalIgnoreCase) || id.StartsWith("security.controlled", StringComparison.OrdinalIgnoreCase))
                        ? $"Defender control inactive/unsupported on this host while third-party antivirus is registered ({string.Join(", ", osCompat.ThirdPartyAntivirusNames)})."
                        : "OS does not provide a safe supported permanent-disable toggle for this protection.";
                    return "UNSUPPORTED";
                }
                if (blockedNotes.TryGetValue(id, out var bn))
                {
                    statusReason = bn;
                    return "BLOCKED";
                }
                if (isCurrentlyOff)
                {
                    statusReason = initialBaseline != null && !hadBaselineOff
                        ? "Disabled and verified via independent readback."
                        : "Already disabled (verified in live Windows configuration).";
                    return initialBaseline != null && !hadBaselineOff ? "DISABLED" : "ALREADY_DISABLED";
                }
                if (failures.TryGetValue(id, out var fn))
                {
                    statusReason = fn;
                    return "FAILED";
                }
                if (blockedByProtection || (snap.IsTamperProtected && id.StartsWith("defender.", StringComparison.OrdinalIgnoreCase)))
                {
                    bool orgManaged = osCompat.IsMdmManaged || osCompat.IsDomainJoined ||
                                      snap.TamperProtectionSource.Contains("ATP", StringComparison.OrdinalIgnoreCase) ||
                                      snap.TamperProtectionSource.Contains("Intune", StringComparison.OrdinalIgnoreCase);
                    statusReason = snap.IsTamperProtected
                        ? (orgManaged
                            ? $"Blocked by organization-managed Tamper Protection / Defender for Endpoint ({snap.TamperProtectionSource})."
                            : "Blocked by Windows Defender Tamper Protection.")
                        : "Protected by OS security boundary (PPL/Policy); protection remains active.";
                    return "BLOCKED";
                }
                if (initialBaseline != null)
                {
                    statusReason = "Readback verification failed: protection remained active after configuration change.";
                    return "FAILED";
                }
                statusReason = "Protection is currently enabled.";
                return "ACTIVE";
            }

            void Add(string id, string group, string name, string target, string curDisplay, string origDisplay, bool isOff, bool supported, bool blocked, bool wasOff, string mechanism)
            {
                string st = EvalStatus(id, isOff, supported, blocked, wasOff, out string reason);
                components.Add(new WindowsSecurityComponentStatusDto
                {
                    Id = id,
                    Group = group,
                    Name = name,
                    Target = target,
                    CurrentState = curDisplay,
                    OriginalState = origDisplay,
                    TargetState = supported ? "Disabled" : "Unsupported / OS Default",
                    Status = st,
                    Verified = st is "DISABLED" or "ALREADY_DISABLED",
                    Supported = supported,
                    BlockedByProtection = st == "BLOCKED",
                    Reason = reason,
                    Mechanism = mechanism
                });
            }

            // Group 1: Microsoft Defender
            bool rtOff = !snap.RealTimeProtectionEnabled && (snap.DisableRealtimeMonitoring || snap.PolicyDisableRealtimeMonitoring == 1);
            bool wasRtOff = initialBaseline != null && !initialBaseline.RealTimeProtectionEnabled && (initialBaseline.DisableRealtimeMonitoring || initialBaseline.PolicyDisableRealtimeMonitoring == 1);
            Add("defender.realtime", "Microsoft Defender", "Real-Time Protection",
                @"MSFT_MpPreference.DisableRealtimeMonitoring + Defender\Real-Time Protection Policy",
                snap.RealTimeProtectionEnabled ? "Enabled" : "Disabled",
                initialBaseline == null ? "" : (initialBaseline.RealTimeProtectionEnabled ? "Enabled" : "Disabled"),
                rtOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasRtOff, "WMI MSFT_MpPreference.Set + Policy + MSFT_MpComputerStatus");

            bool cloudOff = snap.MapsReporting == 0 && (snap.DisableBlockAtFirstSeen || !snap.RealTimeProtectionEnabled || snap.PolicySpynetReporting == 0);
            bool wasCloudOff = initialBaseline != null && initialBaseline.MapsReporting == 0 && (initialBaseline.DisableBlockAtFirstSeen || !initialBaseline.RealTimeProtectionEnabled || initialBaseline.PolicySpynetReporting == 0);
            Add("defender.cloud", "Microsoft Defender", "Cloud-Delivered Protection",
                @"MSFT_MpPreference.MAPSReporting + DisableBlockAtFirstSeen + Defender\Spynet\SpynetReporting",
                $"MAPSReporting={snap.MapsReporting}, BlockAtFirstSeen={!snap.DisableBlockAtFirstSeen}",
                initialBaseline == null ? "" : $"MAPSReporting={initialBaseline.MapsReporting}, BlockAtFirstSeen={!initialBaseline.DisableBlockAtFirstSeen}",
                cloudOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasCloudOff, "WMI MSFT_MpPreference.Set + Spynet Policy");

            bool samplesOff = snap.SubmitSamplesConsent == 2;
            bool wasSamplesOff = initialBaseline != null && initialBaseline.SubmitSamplesConsent == 2;
            Add("defender.samples", "Microsoft Defender", "Automatic Sample Submission",
                @"MSFT_MpPreference.SubmitSamplesConsent + Defender\Spynet\SubmitSamplesConsent",
                snap.SubmitSamplesConsent == 2 ? "Never Send (2)" : $"Consent={snap.SubmitSamplesConsent}",
                initialBaseline == null ? "" : $"Consent={initialBaseline.SubmitSamplesConsent}",
                samplesOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasSamplesOff, "WMI MSFT_MpPreference.Set + Spynet Policy");

            bool behOff = !snap.BehaviorMonitorEnabled && (snap.DisableBehaviorMonitoring || snap.PolicyDisableBehaviorMonitoring == 1 || rtOff);
            bool wasBehOff = initialBaseline != null && !initialBaseline.BehaviorMonitorEnabled && (initialBaseline.DisableBehaviorMonitoring || initialBaseline.PolicyDisableBehaviorMonitoring == 1 || wasRtOff);
            Add("defender.behavior", "Microsoft Defender", "Behavior Monitoring",
                @"MSFT_MpComputerStatus.BehaviorMonitorEnabled + MSFT_MpPreference.DisableBehaviorMonitoring",
                snap.BehaviorMonitorEnabled ? "Enabled" : "Disabled",
                initialBaseline == null ? "" : (initialBaseline.BehaviorMonitorEnabled ? "Enabled" : "Disabled"),
                behOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasBehOff, "WMI MSFT_MpPreference.Set + MSFT_MpComputerStatus");

            // Honest Antivirus protection verification: distinguishes WinDefend core PPL status from IOAV/Script/OnAccess policies
            bool avConfigOff = !snap.AntivirusEnabled && !snap.IoavProtectionEnabled && snap.DisableScriptScanning;
            bool wasAvOff = initialBaseline != null && !initialBaseline.AntivirusEnabled && !initialBaseline.IoavProtectionEnabled && initialBaseline.DisableScriptScanning;
            Add("defender.av_config", "Microsoft Defender", "Antivirus Protection & Core Service (WinDefend)",
                @"MSFT_MpComputerStatus.AntivirusEnabled + DisableIOAVProtection + DisableScriptScanning",
                $"AntivirusEnabled={snap.AntivirusEnabled}, IOAV={snap.IoavProtectionEnabled}, ScriptScan={!snap.DisableScriptScanning}",
                initialBaseline == null ? "" : $"AntivirusEnabled={initialBaseline.AntivirusEnabled}, IOAV={initialBaseline.IoavProtectionEnabled}",
                avConfigOff, snap.DefenderWmiAvailable, snap.IsTamperProtected || snap.AntivirusEnabled, wasAvOff, "WMI/MpComputerStatus (Respects WinDefend PPL)");

            bool schedOff = snap.ScanScheduleDay == 8 && (!snap.ScheduledScanTaskExists || !snap.ScheduledScanTaskEnabled);
            bool wasSchedOff = initialBaseline != null && initialBaseline.ScanScheduleDay == 8 && (!initialBaseline.ScheduledScanTaskExists || !initialBaseline.ScheduledScanTaskEnabled);
            Add("defender.scheduled_scan", "Microsoft Defender", "Scheduled Scanning",
                @"MSFT_MpPreference.ScanScheduleDay=8 + \Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan",
                $"ScanScheduleDay={snap.ScanScheduleDay}, TaskEnabled={snap.ScheduledScanTaskEnabled}",
                initialBaseline == null ? "" : $"ScanScheduleDay={initialBaseline.ScanScheduleDay}, TaskEnabled={initialBaseline.ScheduledScanTaskEnabled}",
                schedOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasSchedOff, "Set-MpPreference + TaskScheduler");

            // Group 2: Windows Firewall
            Add("firewall.domain", "Windows Firewall", "Windows Firewall — Domain Profile",
                @"netsh advfirewall domainprofile",
                snap.FirewallDomainEnabled == true ? "ON" : (snap.FirewallDomainEnabled == false ? "OFF" : "Unavailable"),
                initialBaseline == null ? "" : (initialBaseline.FirewallDomainEnabled == true ? "ON" : "OFF"),
                snap.FirewallDomainEnabled == false, snap.FirewallDomainEnabled.HasValue, false,
                initialBaseline?.FirewallDomainEnabled == false, "netsh advfirewall");

            Add("firewall.private", "Windows Firewall", "Windows Firewall — Private Profile",
                @"netsh advfirewall privateprofile",
                snap.FirewallPrivateEnabled == true ? "ON" : (snap.FirewallPrivateEnabled == false ? "OFF" : "Unavailable"),
                initialBaseline == null ? "" : (initialBaseline.FirewallPrivateEnabled == true ? "ON" : "OFF"),
                snap.FirewallPrivateEnabled == false, snap.FirewallPrivateEnabled.HasValue, false,
                initialBaseline?.FirewallPrivateEnabled == false, "netsh advfirewall");

            Add("firewall.public", "Windows Firewall", "Windows Firewall — Public Profile",
                @"netsh advfirewall publicprofile",
                snap.FirewallPublicEnabled == true ? "ON" : (snap.FirewallPublicEnabled == false ? "OFF" : "Unavailable"),
                initialBaseline == null ? "" : (initialBaseline.FirewallPublicEnabled == true ? "ON" : "OFF"),
                snap.FirewallPublicEnabled == false, snap.FirewallPublicEnabled.HasValue, false,
                initialBaseline?.FirewallPublicEnabled == false, "netsh advfirewall");

            // Group 3: Windows SmartScreen & Reputation
            bool winSmartOff = snap.PolicyEnableSmartScreen == 0 && string.Equals(snap.ExplorerSmartScreenEnabled, "Off", StringComparison.OrdinalIgnoreCase);
            bool wasWinSmartOff = initialBaseline != null && initialBaseline.PolicyEnableSmartScreen == 0 && string.Equals(initialBaseline.ExplorerSmartScreenEnabled, "Off", StringComparison.OrdinalIgnoreCase);
            Add("smartscreen.windows", "Windows SmartScreen & Reputation", "Microsoft Defender SmartScreen & App/File Check",
                @"HKLM\...\Policies\Microsoft\Windows\System\EnableSmartScreen + Explorer\SmartScreenEnabled",
                $"Policy={snap.PolicyEnableSmartScreen?.ToString() ?? "Unset"}, Explorer={snap.ExplorerSmartScreenEnabled ?? "Default"}",
                initialBaseline == null ? "" : $"Policy={initialBaseline.PolicyEnableSmartScreen?.ToString() ?? "Unset"}, Explorer={initialBaseline.ExplorerSmartScreenEnabled ?? "Default"}",
                winSmartOff, true, false, wasWinSmartOff, "Policy & Explorer Registry");

            bool appHostOff = snap.AppHostWebContentEval == 0;
            bool wasAppHostOff = initialBaseline != null && initialBaseline.AppHostWebContentEval == 0;
            Add("smartscreen.apphost", "Windows SmartScreen & Reputation", "AppHost & Store Reputation Checks",
                @"HKCU\...\AppHost\EnableWebContentEvaluation",
                snap.AppHostWebContentEval == 0 ? "Disabled (0)" : $"Enabled ({snap.AppHostWebContentEval?.ToString() ?? "Default"})",
                initialBaseline == null ? "" : (initialBaseline.AppHostWebContentEval?.ToString() ?? "Default"),
                appHostOff, true, false, wasAppHostOff, "HKCU AppHost Registry");

            bool puaOff = snap.PuaProtection == 0 && snap.PolicyPuaProtection == 0;
            bool wasPuaOff = initialBaseline != null && initialBaseline.PuaProtection == 0 && initialBaseline.PolicyPuaProtection == 0;
            Add("smartscreen.pua", "Windows SmartScreen & Reputation", "Potentially Unwanted App (PUA) Protection",
                @"MSFT_MpPreference.PUAProtection + Defender\PUAProtection Policy",
                $"PUAProtection={snap.PuaProtection}, Policy={snap.PolicyPuaProtection?.ToString() ?? "Unset"}",
                initialBaseline == null ? "" : $"PUAProtection={initialBaseline.PuaProtection}",
                puaOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasPuaOff, "Set-MpPreference + Policy");

            bool edgeOff = snap.PolicyEdgeSmartScreen == 0 && snap.PolicyEdgeSmartScreenPua == 0;
            bool wasEdgeOff = initialBaseline != null && initialBaseline.PolicyEdgeSmartScreen == 0 && initialBaseline.PolicyEdgeSmartScreenPua == 0;
            Add("smartscreen.edge", "Windows SmartScreen & Reputation", "Microsoft Edge Browser SmartScreen & PUA Policy",
                @"HKLM\SOFTWARE\Policies\Microsoft\Edge\SmartScreenEnabled & SmartScreenPuaEnabled",
                $"SmartScreen={snap.PolicyEdgeSmartScreen?.ToString() ?? "Unset"}, PUA={snap.PolicyEdgeSmartScreenPua?.ToString() ?? "Unset"}",
                initialBaseline == null ? "" : $"SmartScreen={initialBaseline.PolicyEdgeSmartScreen?.ToString() ?? "Unset"}",
                edgeOff, true, false, wasEdgeOff, "Edge Group Policy Registry");

            // Group 4: Windows Security Additional Protections
            bool netProtOff = snap.EnableNetworkProtection == 0;
            bool wasNetProtOff = initialBaseline != null && initialBaseline.EnableNetworkProtection == 0;
            Add("security.network_protection", "Windows Security Additional", "Defender Network Protection",
                @"MSFT_MpPreference.EnableNetworkProtection",
                snap.EnableNetworkProtection == 0 ? "Disabled (0)" : $"Enabled ({snap.EnableNetworkProtection})",
                initialBaseline == null ? "" : $"Level={initialBaseline.EnableNetworkProtection}",
                netProtOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasNetProtOff, "Set-MpPreference");

            bool cfaOff = snap.EnableControlledFolderAccess == 0;
            bool wasCfaOff = initialBaseline != null && initialBaseline.EnableControlledFolderAccess == 0;
            Add("security.controlled_folder_access", "Windows Security Additional", "Controlled Folder Access",
                @"MSFT_MpPreference.EnableControlledFolderAccess",
                snap.EnableControlledFolderAccess == 0 ? "Disabled (0)" : $"Enabled ({snap.EnableControlledFolderAccess})",
                initialBaseline == null ? "" : $"Mode={initialBaseline.EnableControlledFolderAccess}",
                cfaOff, snap.DefenderWmiAvailable, snap.IsTamperProtected, wasCfaOff, "Set-MpPreference");

            // Exploit Protection does not provide a safe permanent disable-all switch (hardware DEP / kernel ASLR defaults)
            Add("security.exploit_protection", "Windows Security Additional", "Exploit Protection (System Mitigations)",
                @"Get-ProcessMitigation -System (DEP / ASLR / CFG / SEHOP)",
                "System Hardware/Kernel Mitigation Defaults Active",
                initialBaseline == null ? "" : "System Defaults",
                false, supported: false, blocked: false, wasOff: false, mechanism: "ProcessMitigation (No safe permanent disable toggle)");

            int disabledOrAlready = components.Count(c => c.Status is "DISABLED" or "ALREADY_DISABLED");
            int blockedCount = components.Count(c => c.Status == "BLOCKED");
            int unsupportedCount = components.Count(c => c.Status == "UNSUPPORTED");
            int activeOrFailed = components.Count(c => c.Status is "ACTIVE" or "FAILED");

            // Honest global state: ALL components must be disabled/already_disabled (zero active, zero blocked, zero unsupported)
            bool allOff = components.Count > 0 && disabledOrAlready == components.Count;
            string liveStatus = !snap.IsSupported
                ? "UNSUPPORTED"
                : allOff
                    ? "DISABLED"
                    : disabledOrAlready > 0
                        ? "PARTIAL"
                        : blockedCount > 0 && activeOrFailed == 0
                            ? "BLOCKED"
                            : "ACTIVE";

            return new WindowsSecurityControlStatusDto
            {
                IsSupported = snap.IsSupported,
                TamperProtectionActive = snap.IsTamperProtected,
                TamperProtectionSource = snap.TamperProtectionSource,
                SecurityCenterUiPresent = snap.SecurityHealthServiceRunning || snap.SecurityCenterServiceRunning,
                LiveStatus = liveStatus,
                State = liveStatus switch
                {
                    "DISABLED" => "Disabled",
                    "PARTIAL" => "Partial",
                    "BLOCKED" => "Blocked",
                    "UNSUPPORTED" => "Unsupported",
                    _ => "Active"
                },
                AllComponentsDisabled = allOff,
                DisabledOrAlreadyCount = disabledOrAlready,
                BlockedCount = blockedCount,
                UnsupportedCount = unsupportedCount,
                ActiveCount = activeOrFailed,
                SummaryMessage = $"{disabledOrAlready}/{components.Count} disabled/already disabled, {blockedCount} blocked, {unsupportedCount} unsupported, {activeOrFailed} active.",
                LastBatchId = lastBatchId ?? meta?.LastBatchId ?? string.Empty,
                HasBackup = meta?.BaselineSnapshot != null,
                OsCompatibility = osCompat,
                Components = components,
                Warnings = BuildWarnings()
            };
        }

        public static WindowsSecurityLiveSnapshot CaptureLiveSnapshot()
        {
            if (ProbeHook != null)
                return ProbeHook();

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new WindowsSecurityLiveSnapshot
                {
                    IsSupported = false,
                    UnsupportedReason = "Windows Security controls are only supported on Windows."
                };
            }

            var snap = new WindowsSecurityLiveSnapshot
            {
                OsCompatibility = WindowsOsCompatibilityProbe.CaptureCompatibility()
            };

            // 1. WMI Defender Computer Status & Preference (root\Microsoft\Windows\Defender)
            try
            {
                using var statusSearcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpComputerStatus");
                foreach (ManagementObject obj in statusSearcher.Get())
                {
                    snap.DefenderWmiAvailable = true;
                    snap.IsTamperProtected = ReadBool(obj, "IsTamperProtected", false);
                    snap.TamperProtectionSource = obj["TamperProtectionSource"]?.ToString() ?? "Unknown";
                    snap.AntivirusEnabled = ReadBool(obj, "AntivirusEnabled", true);
                    snap.RealTimeProtectionEnabled = ReadBool(obj, "RealTimeProtectionEnabled", true);
                    snap.BehaviorMonitorEnabled = ReadBool(obj, "BehaviorMonitorEnabled", true);
                    snap.IoavProtectionEnabled = ReadBool(obj, "IoavProtectionEnabled", true);
                    snap.OnAccessProtectionEnabled = ReadBool(obj, "OnAccessProtectionEnabled", true);
                    break;
                }
            }
            catch { }

            try
            {
                using var prefSearcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpPreference");
                foreach (ManagementObject obj in prefSearcher.Get())
                {
                    snap.DefenderWmiAvailable = true;
                    snap.DisableRealtimeMonitoring = ReadBool(obj, "DisableRealtimeMonitoring", false);
                    snap.DisableBehaviorMonitoring = ReadBool(obj, "DisableBehaviorMonitoring", false);
                    snap.DisableIoavProtection = ReadBool(obj, "DisableIOAVProtection", false);
                    snap.DisableScriptScanning = ReadBool(obj, "DisableScriptScanning", false);
                    snap.DisableBlockAtFirstSeen = ReadBool(obj, "DisableBlockAtFirstSeen", false);
                    snap.DisableCatchupFullScan = ReadBool(obj, "DisableCatchupFullScan", false);
                    snap.DisableCatchupQuickScan = ReadBool(obj, "DisableCatchupQuickScan", false);
                    snap.MapsReporting = ReadInt(obj, "MAPSReporting", 2);
                    snap.SubmitSamplesConsent = ReadInt(obj, "SubmitSamplesConsent", 1);
                    snap.PuaProtection = ReadInt(obj, "PUAProtection", 1);
                    snap.EnableControlledFolderAccess = ReadInt(obj, "EnableControlledFolderAccess", 0);
                    snap.EnableNetworkProtection = ReadInt(obj, "EnableNetworkProtection", 0);
                    snap.ScanScheduleDay = ReadInt(obj, "ScanScheduleDay", 0);
                    break;
                }
            }
            catch { }

            // 2. Service status (SecurityHealthService, wscsvc) — purely informational (never equates hiding UI with protection disabled)
            snap.SecurityHealthServiceRunning = IsServiceRunning("SecurityHealthService");
            snap.SecurityCenterServiceRunning = IsServiceRunning("wscsvc");

            // 3. Scheduled Scan Task
            var (taskExists, taskEnabled) = InspectScheduledTask(ScheduledScanTaskPath);
            snap.ScheduledScanTaskExists = taskExists;
            snap.ScheduledScanTaskEnabled = taskEnabled;

            // 4. Policy & Registry Keys
            snap.PolicyDisableAntiSpyware = ReadHklmDword(DefenderPolicyBase, "DisableAntiSpyware");
            snap.PolicyDisableRealtimeMonitoring = ReadHklmDword(DefenderRtpPolicy, "DisableRealtimeMonitoring");
            snap.PolicyDisableBehaviorMonitoring = ReadHklmDword(DefenderRtpPolicy, "DisableBehaviorMonitoring");
            snap.PolicyDisableIoavProtection = ReadHklmDword(DefenderRtpPolicy, "DisableIOAVProtection");
            snap.PolicyDisableOnAccessProtection = ReadHklmDword(DefenderRtpPolicy, "DisableOnAccessProtection");
            snap.PolicySpynetReporting = ReadHklmDword(DefenderSpynetPolicy, "SpynetReporting");
            snap.PolicySubmitSamplesConsent = ReadHklmDword(DefenderSpynetPolicy, "SubmitSamplesConsent");
            snap.PolicyPuaProtection = ReadHklmDword(DefenderPolicyBase, "PUAProtection");

            snap.PolicyEnableSmartScreen = ReadHklmDword(SystemPolicySubKey, "EnableSmartScreen");
            snap.ExplorerSmartScreenEnabled = ReadHklmString(ExplorerSubKey, "SmartScreenEnabled");
            snap.AppHostWebContentEval = ReadHkcuDword(AppHostSubKey, "EnableWebContentEvaluation");
            snap.PolicyEdgeSmartScreen = ReadHklmDword(EdgePolicySubKey, "SmartScreenEnabled");
            snap.PolicyEdgeSmartScreenPua = ReadHklmDword(EdgePolicySubKey, "SmartScreenPuaEnabled");

            // 5. Firewall profiles via netsh advfirewall show allprofiles state
            var fw = QueryFirewallProfiles();
            snap.FirewallDomainEnabled = fw.domain;
            snap.FirewallPrivateEnabled = fw.privateProf;
            snap.FirewallPublicEnabled = fw.publicProf;
            snap.FirewallServiceAvailable = fw.domain.HasValue || fw.privateProf.HasValue || fw.publicProf.HasValue;

            return snap;
        }

        private static (bool? domain, bool? privateProf, bool? publicProf) QueryFirewallProfiles()
        {
            var (ok, stdout, _) = RunNetsh("advfirewall show allprofiles state");
            if (!ok || string.IsNullOrWhiteSpace(stdout))
                return (null, null, null);

            bool? domain = null, priv = null, pub = null;
            string current = string.Empty;
            foreach (var rawLine in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("Domain Profile", StringComparison.OrdinalIgnoreCase)) current = "Domain";
                else if (line.StartsWith("Private Profile", StringComparison.OrdinalIgnoreCase)) current = "Private";
                else if (line.StartsWith("Public Profile", StringComparison.OrdinalIgnoreCase)) current = "Public";
                else if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
                {
                    bool isOn = line.EndsWith("ON", StringComparison.OrdinalIgnoreCase);
                    if (current == "Domain") domain = isOn;
                    else if (current == "Private") priv = isOn;
                    else if (current == "Public") pub = isOn;
                }
            }
            return (domain, priv, pub);
        }

        private static (bool Exists, bool Enabled) InspectScheduledTask(string fullTaskPath)
        {
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType == null) return (false, false);
                dynamic? scheduler = Activator.CreateInstance(schedulerType);
                if (scheduler == null) return (false, false);
                scheduler.Connect();
                string folderPath = Path.GetDirectoryName(fullTaskPath)?.Replace('/', '\\') ?? "\\";
                string taskName = Path.GetFileName(fullTaskPath);
                dynamic folder = scheduler.GetFolder(folderPath);
                dynamic task = folder.GetTask(taskName);
                bool enabled = task != null && (bool)task.Enabled;
                return (true, enabled);
            }
            catch
            {
                return (false, false);
            }
        }

        private static bool TryDisableScheduledTask(string fullTaskPath, out bool denied, out string error)
        {
            denied = false;
            error = string.Empty;
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType == null)
                {
                    error = "Task Scheduler COM service unavailable.";
                    return false;
                }
                dynamic? scheduler = Activator.CreateInstance(schedulerType);
                if (scheduler == null)
                {
                    error = "Unable to activate Schedule.Service.";
                    return false;
                }
                scheduler.Connect();
                string folderPath = Path.GetDirectoryName(fullTaskPath)?.Replace('/', '\\') ?? "\\";
                string taskName = Path.GetFileName(fullTaskPath);
                dynamic folder = scheduler.GetFolder(folderPath);
                dynamic task = folder.GetTask(taskName);
                if (task == null)
                {
                    error = $"Task '{fullTaskPath}' not found.";
                    return false;
                }
                task.Enabled = false;
                return !(bool)task.Enabled;
            }
            catch (UnauthorizedAccessException ex)
            {
                denied = true;
                error = $"Task Scheduler access denied without permission bypass ({ex.Message}).";
                return false;
            }
            catch (Exception ex)
            {
                denied = ex.HResult == unchecked((int)0x80070005);
                error = ex.Message;
                return false;
            }
        }

        private static bool WriteHklmDwordWithRollback(string subKey, string valueName, int newValue, string batchId, V4RollbackEngine rollbackEngine, string reason, out string error)
        {
            error = string.Empty;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                object? prev = null;
                using (var readKey = baseKey.OpenSubKey(subKey, false))
                {
                    prev = readKey?.GetValue(valueName);
                }

                string prevState = prev?.ToString() ?? "VALUE_DID_NOT_EXIST";
                if (!string.Equals(prevState, newValue.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = $@"HKLM\{subKey}\{valueName}",
                        PreviousState = prevState,
                        NewState = newValue.ToString(),
                        ValueKind = "DWord",
                        RegistryView = "Registry64",
                        Reason = reason
                    });
                }

                using var writeKey = baseKey.CreateSubKey(subKey, true);
                if (writeKey == null)
                {
                    error = $@"Unable to open HKLM\{subKey} for write.";
                    return false;
                }
                writeKey.SetValue(valueName, newValue, RegistryValueKind.DWord);
                writeKey.Flush();
                return ReadHklmDword(subKey, valueName) == newValue;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool WriteHklmStringWithRollback(string subKey, string valueName, string newValue, string batchId, V4RollbackEngine rollbackEngine, string reason, out string error)
        {
            error = string.Empty;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                object? prev = null;
                using (var readKey = baseKey.OpenSubKey(subKey, false))
                {
                    prev = readKey?.GetValue(valueName);
                }

                string prevState = prev?.ToString() ?? "VALUE_DID_NOT_EXIST";
                if (!string.Equals(prevState, newValue, StringComparison.OrdinalIgnoreCase))
                {
                    rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = $@"HKLM\{subKey}\{valueName}",
                        PreviousState = prevState,
                        NewState = newValue,
                        ValueKind = "String",
                        RegistryView = "Registry64",
                        Reason = reason
                    });
                }

                using var writeKey = baseKey.CreateSubKey(subKey, true);
                if (writeKey == null)
                {
                    error = $@"Unable to open HKLM\{subKey} for write.";
                    return false;
                }
                writeKey.SetValue(valueName, newValue, RegistryValueKind.String);
                writeKey.Flush();
                return string.Equals(ReadHklmString(subKey, valueName), newValue, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool WriteHkcuDwordWithRollback(string subKey, string valueName, int newValue, string batchId, V4RollbackEngine rollbackEngine, string reason, out string error)
        {
            error = string.Empty;
            try
            {
                object? prev = null;
                using (var readKey = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _))
                {
                    prev = readKey?.GetValue(valueName);
                }

                string prevState = prev?.ToString() ?? "VALUE_DID_NOT_EXIST";
                if (!string.Equals(prevState, newValue.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    rollbackEngine.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = $@"HKCU\{subKey}\{valueName}",
                        PreviousState = prevState,
                        NewState = newValue.ToString(),
                        ValueKind = "DWord",
                        RegistryView = "Registry64",
                        Reason = reason
                    });
                }

                using var writeKey = Session0RegistryHelper.CreateCurrentUserSubKey(subKey, out _, out string cuErr);
                if (writeKey == null)
                {
                    error = string.IsNullOrEmpty(cuErr) ? $@"Unable to open HKCU\{subKey} for write." : cuErr;
                    return false;
                }
                writeKey.SetValue(valueName, newValue, RegistryValueKind.DWord);
                writeKey.Flush();
                return ReadHkcuDword(subKey, valueName) == newValue;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool ReadBool(ManagementObject obj, string prop, bool fallback)
        {
            try
            {
                object? val = obj[prop];
                return val != null ? Convert.ToBoolean(val) : fallback;
            }
            catch { return fallback; }
        }

        private static int ReadInt(ManagementObject obj, string prop, int fallback)
        {
            try
            {
                object? val = obj[prop];
                return val != null ? Convert.ToInt32(val) : fallback;
            }
            catch { return fallback; }
        }

        private static bool IsServiceRunning(string serviceName)
        {
            try
            {
                using var sc = new System.ServiceProcess.ServiceController(serviceName);
                return sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
            }
            catch { return false; }
        }

        private static int? ReadHklmDword(string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, false);
                object? val = key?.GetValue(valueName);
                return val != null ? Convert.ToInt32(val) : null;
            }
            catch { return null; }
        }

        private static string? ReadHklmString(string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, false);
                return key?.GetValue(valueName)?.ToString();
            }
            catch { return null; }
        }

        private static int? ReadHkcuDword(string subKey, string valueName)
        {
            try
            {
                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);
                object? val = key?.GetValue(valueName);
                return val != null ? Convert.ToInt32(val) : null;
            }
            catch { return null; }
        }

        private static (bool Success, string StdOut, string StdErr) RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return (false, "", "Failed to start netsh.exe");
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(8000))
                {
                    try { p.Kill(true); } catch { }
                    return (false, stdout, "netsh timed out");
                }
                return (p.ExitCode == 0, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
        }

        /// <summary>
        /// Invokes documented WMI MSFT_MpPreference.Set in-process (avoids powershell.exe CLI AMSI false-positives
        /// such as Trojan:Win32/PowExcEnv.B!MTB while still respecting Tamper Protection and Windows security boundaries).
        /// </summary>
        private static (bool Success, bool Denied, string ErrorMessage) InvokeMpPreferenceSet(Dictionary<string, object?> properties)
        {
            if (properties == null || properties.Count == 0)
                return (true, false, string.Empty);

            try
            {
                using var mpClass = new ManagementClass(@"root\Microsoft\Windows\Defender", "MSFT_MpPreference", null);
                using ManagementBaseObject inParams = mpClass.GetMethodParameters("Set");
                foreach (var kv in properties)
                {
                    inParams[kv.Key] = kv.Value;
                }

                using ManagementBaseObject? outParams = mpClass.InvokeMethod("Set", inParams, null);
                uint returnCode = outParams?["ReturnValue"] != null ? Convert.ToUInt32(outParams["ReturnValue"]) : 0;
                if (returnCode == 0)
                    return (true, false, string.Empty);

                bool isAccessDenied = returnCode == 5 || returnCode == 0x80070005;
                string errText = isAccessDenied
                    ? $"MSFT_MpPreference.Set blocked by Windows protection (ReturnValue=0x{returnCode:X8} / Access Denied)."
                    : $"MSFT_MpPreference.Set failed (ReturnValue=0x{returnCode:X8}).";
                return (false, isAccessDenied, errText);
            }
            catch (ManagementException mex)
            {
                string msg = $"{mex.Message} (WMI ErrorCode={mex.ErrorCode}, HResult=0x{mex.HResult:X8})";
                bool denied = mex.HResult == unchecked((int)0x80070005) ||
                              mex.ErrorCode == ManagementStatus.AccessDenied ||
                              msg.Contains("Tamper", StringComparison.OrdinalIgnoreCase) ||
                              msg.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
                              msg.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                              msg.Contains("policy", StringComparison.OrdinalIgnoreCase);
                return (false, denied, msg);
            }
            catch (UnauthorizedAccessException uex)
            {
                return (false, true, $"Access denied invoking MSFT_MpPreference.Set: {uex.Message}");
            }
            catch (Exception ex)
            {
                return (false, false, ex.Message);
            }
        }

        private static void RestoreExplicitFromBaselineSnapshot(WindowsSecurityLiveSnapshot baseSnap)
        {
            if (baseSnap.FirewallDomainEnabled.HasValue)
                RunNetsh($"advfirewall set domainprofile state {(baseSnap.FirewallDomainEnabled.Value ? "on" : "off")}");
            if (baseSnap.FirewallPrivateEnabled.HasValue)
                RunNetsh($"advfirewall set privateprofile state {(baseSnap.FirewallPrivateEnabled.Value ? "on" : "off")}");
            if (baseSnap.FirewallPublicEnabled.HasValue)
                RunNetsh($"advfirewall set publicprofile state {(baseSnap.FirewallPublicEnabled.Value ? "on" : "off")}");

            RestoreHklmDword(SystemPolicySubKey, "EnableSmartScreen", baseSnap.PolicyEnableSmartScreen);
            RestoreHklmString(ExplorerSubKey, "SmartScreenEnabled", baseSnap.ExplorerSmartScreenEnabled);
            RestoreHkcuDword(AppHostSubKey, "EnableWebContentEvaluation", baseSnap.AppHostWebContentEval);
            RestoreHklmDword(EdgePolicySubKey, "SmartScreenEnabled", baseSnap.PolicyEdgeSmartScreen);
            RestoreHklmDword(EdgePolicySubKey, "SmartScreenPuaEnabled", baseSnap.PolicyEdgeSmartScreenPua);

            if (!CaptureLiveSnapshot().IsTamperProtected)
            {
                RestoreHklmDword(DefenderRtpPolicy, "DisableRealtimeMonitoring", baseSnap.PolicyDisableRealtimeMonitoring);
                RestoreHklmDword(DefenderSpynetPolicy, "SpynetReporting", baseSnap.PolicySpynetReporting);
                RestoreHklmDword(DefenderSpynetPolicy, "SubmitSamplesConsent", baseSnap.PolicySubmitSamplesConsent);
                RestoreHklmDword(DefenderPolicyBase, "PUAProtection", baseSnap.PolicyPuaProtection);
                RestoreHklmDword(DefenderScanPolicy, "ScheduleDay", null);

                var restoreProps = new Dictionary<string, object?>
                {
                    ["DisableRealtimeMonitoring"] = baseSnap.DisableRealtimeMonitoring,
                    ["DisableBehaviorMonitoring"] = baseSnap.DisableBehaviorMonitoring,
                    ["DisableIOAVProtection"] = baseSnap.DisableIoavProtection,
                    ["DisableScriptScanning"] = baseSnap.DisableScriptScanning,
                    ["DisableBlockAtFirstSeen"] = baseSnap.DisableBlockAtFirstSeen,
                    ["MAPSReporting"] = (byte)Math.Clamp(baseSnap.MapsReporting, 0, 255),
                    ["SubmitSamplesConsent"] = (byte)Math.Clamp(baseSnap.SubmitSamplesConsent, 0, 255),
                    ["PUAProtection"] = (byte)Math.Clamp(baseSnap.PuaProtection, 0, 255),
                    ["EnableControlledFolderAccess"] = (byte)Math.Clamp(baseSnap.EnableControlledFolderAccess, 0, 255),
                    ["EnableNetworkProtection"] = (byte)Math.Clamp(baseSnap.EnableNetworkProtection, 0, 255),
                    ["ScanScheduleDay"] = (byte)Math.Clamp(baseSnap.ScanScheduleDay, 0, 255),
                    ["DisableCatchupFullScan"] = baseSnap.DisableCatchupFullScan,
                    ["DisableCatchupQuickScan"] = baseSnap.DisableCatchupQuickScan
                };
                InvokeMpPreferenceSet(restoreProps);

                if (baseSnap.ScheduledScanTaskExists && baseSnap.ScheduledScanTaskEnabled)
                {
                    TryEnableScheduledTask(ScheduledScanTaskPath);
                }
            }
        }

        private static void TryEnableScheduledTask(string fullTaskPath)
        {
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
                if (schedulerType == null) return;
                dynamic? scheduler = Activator.CreateInstance(schedulerType);
                if (scheduler == null) return;
                scheduler.Connect();
                string folderPath = Path.GetDirectoryName(fullTaskPath)?.Replace('/', '\\') ?? "\\";
                string taskName = Path.GetFileName(fullTaskPath);
                dynamic folder = scheduler.GetFolder(folderPath);
                dynamic task = folder.GetTask(taskName);
                if (task != null) task.Enabled = true;
            }
            catch { }
        }

        private static void RestoreHklmDword(string subKey, string valueName, int? value)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                if (value.HasValue)
                {
                    using var writeKey = baseKey.CreateSubKey(subKey, true);
                    writeKey?.SetValue(valueName, value.Value, RegistryValueKind.DWord);
                }
                else
                {
                    using var writeKey = baseKey.OpenSubKey(subKey, true);
                    writeKey?.DeleteValue(valueName, throwOnMissingValue: false);
                }
            }
            catch { }
        }

        private static void RestoreHklmString(string subKey, string valueName, string? value)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                if (value != null)
                {
                    using var writeKey = baseKey.CreateSubKey(subKey, true);
                    writeKey?.SetValue(valueName, value, RegistryValueKind.String);
                }
                else
                {
                    using var writeKey = baseKey.OpenSubKey(subKey, true);
                    writeKey?.DeleteValue(valueName, throwOnMissingValue: false);
                }
            }
            catch { }
        }

        private static void RestoreHkcuDword(string subKey, string valueName, int? value)
        {
            try
            {
                if (value.HasValue)
                {
                    using var writeKey = Session0RegistryHelper.CreateCurrentUserSubKey(subKey, out _, out _);
                    writeKey?.SetValue(valueName, value.Value, RegistryValueKind.DWord);
                }
                else
                {
                    using var writeKey = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: true, out _, out _);
                    writeKey?.DeleteValue(valueName, throwOnMissingValue: false);
                }
            }
            catch { }
        }
    }
}
