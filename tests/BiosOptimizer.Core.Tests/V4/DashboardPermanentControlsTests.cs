#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SequentialWuAndUcpdHooks")]
    public sealed class DashboardPermanentControlsTests
    {
        private static WindowsSecurityLiveSnapshot MakeFullActiveSnapshot(bool tamperProtected = false) => new()
        {
            IsSupported = true,
            IsTamperProtected = tamperProtected,
            TamperProtectionSource = tamperProtected ? "UI" : "Off",
            DefenderWmiAvailable = true,
            AntivirusEnabled = true,
            RealTimeProtectionEnabled = true,
            BehaviorMonitorEnabled = true,
            IoavProtectionEnabled = true,
            OnAccessProtectionEnabled = true,
            DisableRealtimeMonitoring = false,
            DisableBehaviorMonitoring = false,
            DisableIoavProtection = false,
            DisableScriptScanning = false,
            DisableBlockAtFirstSeen = false,
            MapsReporting = 2,
            SubmitSamplesConsent = 1,
            PuaProtection = 1,
            EnableControlledFolderAccess = 1,
            EnableNetworkProtection = 1,
            ScanScheduleDay = 0,
            ScheduledScanTaskExists = true,
            ScheduledScanTaskEnabled = true,
            FirewallDomainEnabled = true,
            FirewallPrivateEnabled = true,
            FirewallPublicEnabled = true,
            PolicyEnableSmartScreen = 1,
            ExplorerSmartScreenEnabled = "RequireAdmin",
            AppHostWebContentEval = 1,
            PolicyEdgeSmartScreen = 1,
            PolicyEdgeSmartScreenPua = 1,
            SystemExploitMitigationsPresent = true
        };

        [Fact]
        public void SecurityDisable_EnforcesConfirmationAndElevation_BeforeTouchingAnyComponent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_sec_gate_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            int applyCalls = 0;

            try
            {
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = tempDir;
                WindowsSecurityControlCoordinator.ProbeHook = () => MakeFullActiveSnapshot();
                WindowsSecurityControlCoordinator.ApplyComponentHook = (_, _) => { applyCalls++; return (true, false, null); };

                var noConfirm = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = false, WarningAcknowledged = true, CallerIsElevated = true });
                Assert.False(noConfirm.Success);
                Assert.Equal("REQUIRES_CONFIRMATION", noConfirm.Outcome);
                Assert.Equal(0, applyCalls);

                var noAck = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = true, WarningAcknowledged = false, CallerIsElevated = true });
                Assert.False(noAck.Success);
                Assert.Equal("REQUIRES_CONFIRMATION", noAck.Outcome);
                Assert.Equal(0, applyCalls);

                var noAdmin = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = true, WarningAcknowledged = true, CallerIsElevated = false });
                Assert.False(noAdmin.Success);
                Assert.Equal("REQUIRES_ADMIN", noAdmin.Outcome);
                Assert.Equal(0, applyCalls);
            }
            finally
            {
                WindowsSecurityControlCoordinator.ProbeHook = null;
                WindowsSecurityControlCoordinator.ApplyComponentHook = null;
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = null;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void SecurityDisable_RespectsTamperProtection_NeverFakesFullSuccessWhenBlockedOrUnsupported_AndPreservesBackupForRestore()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_sec_tp_{Guid.NewGuid():N}");
            string txDir = Path.Combine(Path.GetTempPath(), $"eo_sec_tx_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(txDir);

            var currentSnap = MakeFullActiveSnapshot(tamperProtected: true);
            bool restoreCalled = false;

            try
            {
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = tempDir;
                WindowsSecurityControlCoordinator.ProbeHook = () => currentSnap;
                WindowsSecurityControlCoordinator.ApplyComponentHook = (id, _) =>
                {
                    // Tamper Protection active -> Defender items must NOT be forcefully applied
                    if (id.StartsWith("defender.", StringComparison.OrdinalIgnoreCase) ||
                        id == "smartscreen.pua" ||
                        id.StartsWith("security.", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, true, "Blocked by Tamper Protection");
                    }

                    // Independent supported controls (Firewall + SmartScreen) succeed & persist
                    if (id == "firewall.domain") currentSnap.FirewallDomainEnabled = false;
                    if (id == "firewall.private") currentSnap.FirewallPrivateEnabled = false;
                    if (id == "firewall.public") currentSnap.FirewallPublicEnabled = false;
                    if (id == "smartscreen.windows")
                    {
                        currentSnap.PolicyEnableSmartScreen = 0;
                        currentSnap.ExplorerSmartScreenEnabled = "Off";
                    }
                    if (id == "smartscreen.apphost") currentSnap.AppHostWebContentEval = 0;
                    if (id == "smartscreen.edge")
                    {
                        currentSnap.PolicyEdgeSmartScreen = 0;
                        currentSnap.PolicyEdgeSmartScreenPua = 0;
                    }
                    return (true, false, null);
                };
                WindowsSecurityControlCoordinator.RestoreHook = (_, _) =>
                {
                    restoreCalled = true;
                    currentSnap = MakeFullActiveSnapshot(tamperProtected: true);
                    return (true, false, "Restored Firewall & SmartScreen defaults.");
                };

                var rollback = new V4RollbackEngine(txDir);
                var result = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = true, WarningAcknowledged = true, CallerIsElevated = true },
                    rollback);

                // Never claims full VERIFIED when Defender is BLOCKED by Tamper Protection and Exploit Protection is UNSUPPORTED
                Assert.True(result.Success);
                Assert.Equal("PARTIAL", result.Outcome);
                Assert.False(result.Verified);
                Assert.True(result.BlockedCount > 0);
                Assert.True(result.UnsupportedCount >= 1);
                Assert.Equal(6, result.DisabledCount); // 3 firewall + 3 SmartScreen/AppHost/Edge components

                var rt = Assert.Single(result.Components, c => c.Id == "defender.realtime");
                Assert.Equal("BLOCKED", rt.Status);
                Assert.True(rt.BlockedByProtection);

                var exploit = Assert.Single(result.Components, c => c.Id == "security.exploit_protection");
                Assert.Equal("UNSUPPORTED", exploit.Status);

                var fwDom = Assert.Single(result.Components, c => c.Id == "firewall.domain");
                Assert.Equal("DISABLED", fwDom.Status);
                Assert.True(fwDom.Verified);

                // Backup state saved on disk for recovery
                Assert.True(File.Exists(Path.Combine(tempDir, "security_last_state.json")));

                // Restore works cleanly
                var restoreRes = WindowsSecurityControlCoordinator.ExecuteRestore(
                    new WindowsSecurityControlRequestDto { CallerIsElevated = true, BatchId = result.BatchId },
                    rollback);
                Assert.True(restoreCalled);
                Assert.True(restoreRes.Success);
                Assert.Equal("RESTORED", restoreRes.Outcome);

                // Already-disabled baseline is idempotent (ALREADY_OPTIMIZED without mutations)
                int secondApplies = 0;
                WindowsSecurityControlCoordinator.ApplyComponentHook = (_, _) => { secondApplies++; return (true, false, null); };
                currentSnap = new WindowsSecurityLiveSnapshot
                {
                    IsSupported = true,
                    IsTamperProtected = false,
                    DefenderWmiAvailable = true,
                    AntivirusEnabled = true, // Simulate WinDefend PPL still active while all configurable protections are off
                    RealTimeProtectionEnabled = false,
                    BehaviorMonitorEnabled = false,
                    IoavProtectionEnabled = false,
                    OnAccessProtectionEnabled = false,
                    DisableRealtimeMonitoring = true,
                    DisableBehaviorMonitoring = true,
                    DisableIoavProtection = true,
                    DisableScriptScanning = true,
                    DisableBlockAtFirstSeen = true,
                    MapsReporting = 0,
                    SubmitSamplesConsent = 2,
                    PuaProtection = 0,
                    PolicyPuaProtection = 0,
                    EnableControlledFolderAccess = 0,
                    EnableNetworkProtection = 0,
                    ScanScheduleDay = 8,
                    ScheduledScanTaskExists = false,
                    FirewallDomainEnabled = false,
                    FirewallPrivateEnabled = false,
                    FirewallPublicEnabled = false,
                    PolicyEnableSmartScreen = 0,
                    ExplorerSmartScreenEnabled = "Off",
                    AppHostWebContentEval = 0,
                    PolicyEdgeSmartScreen = 0,
                    PolicyEdgeSmartScreenPua = 0,
                };
                var idempotentRun = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = true, WarningAcknowledged = true, CallerIsElevated = true },
                    rollback);
                Assert.Equal(0, secondApplies);
                Assert.Equal(0, idempotentRun.DisabledCount);
                Assert.True(idempotentRun.AlreadyDisabledCount >= 14);
                Assert.Equal("PARTIAL", idempotentRun.Outcome);
            }
            finally
            {
                WindowsSecurityControlCoordinator.ProbeHook = null;
                WindowsSecurityControlCoordinator.ApplyComponentHook = null;
                WindowsSecurityControlCoordinator.RestoreHook = null;
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = null;
                try { Directory.Delete(tempDir, true); } catch { }
                try { Directory.Delete(txDir, true); } catch { }
            }
        }

        [Fact]
        public async Task DuplicateExecutionEntries_RemovedFromApexCoreAndOtherOptimizationPages()
        {
            // APEX catalog (default) must NOT expose Windows Update disable or Windows Security disable
            var apexCatalog = new ApexCatalogBuilder().BuildCatalog();
            Assert.DoesNotContain(apexCatalog.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);
            Assert.DoesNotContain(apexCatalog.Candidates, c => c.CandidateId == "ultimate.service.wuauserv");
            Assert.DoesNotContain(apexCatalog.Candidates, c =>
                c.DisplayName.Contains("Windows Security Disable", StringComparison.OrdinalIgnoreCase));

            // V4 Core Planner must NOT expose Windows Update disable or Windows Security disable
            var corePlanner = new MaximumPerformancePlanner();
            var corePlan = await corePlanner.GeneratePlanAsync(1, "Unified");
            Assert.DoesNotContain(corePlan.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);
            Assert.DoesNotContain(corePlan.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.LegacyCoreCandidateId);
            Assert.DoesNotContain(corePlan.Candidates, c =>
                c.DisplayName.Contains("Windows Security Disable", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void WindowsUpdate_TracksBootSessionAndDetectsPostRebootPersistenceVsDrift()
        {
            string tempWuRoot = Path.Combine(Path.GetTempPath(), $"eo_wu_boot_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempWuRoot);

            string boot1 = "2026-12-08T01:00:00.0000000Z";
            string boot2 = "2026-12-08T05:00:00.0000000Z";
            string currentBoot = boot1;
            bool bitsDrifted = false;
            bool disabled = true;

            try
            {
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = tempWuRoot;
                WindowsOsCompatibilityProbe.BootTimeUtcHook = () => currentBoot;
                WindowsOsCompatibilityProbe.ProbeHook = () => new WindowsOsCompatibilityDto
                {
                    OsProductName = "Windows 11 Home Single Language",
                    OsEdition = "CoreSingleLanguage",
                    BuildNumber = 26300,
                    IsWindows11 = true,
                    IsHomeEdition = true
                };

                File.WriteAllText(
                    Path.Combine(tempWuRoot, "wu_last_state.json"),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        LastBatchId = "wu_boot_test_batch",
                        LastAction = "DISABLE",
                        PendingRestart = true,
                        AppliedBootTimeUtc = boot1,
                        SoftwareDistributionBackupVerified = true
                    }));

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = disabled && !bitsDrifted,
                    IsModified = true,
                    PartialDriftDetected = bitsDrifted,
                    LiveStatus = (disabled && !bitsDrifted) ? "AUTOMATIC_UPDATES_SUPPRESSED" : "DISABLE_PARTIAL",
                    NoAutoUpdateEnabled = true,
                    AuOptionsDisabled = true,
                    DeliveryOptDisabled = true,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = bitsDrifted ? 2 : 3,
                    EnabledUpdateTasksCount = 0,
                    StatusReason = bitsDrifted ? "BITS drifted to Automatic" : "All disabled"
                };

                // 1. Pre-reboot check: same boot timestamp -> PENDING_REBOOT_CHECK
                var preReboot = WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.False(preReboot.HasRebootedSinceApply);
                Assert.Equal("PENDING_REBOOT_CHECK", preReboot.PersistenceStatus);
                Assert.True(preReboot.IsDisabled);
                Assert.True(preReboot.OsCompatibility?.IsHomeEdition);

                // 2. Post-reboot with settings preserved -> PERSISTED_ACROSS_REBOOT
                currentBoot = boot2;
                var postRebootOk = WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.True(postRebootOk.HasRebootedSinceApply);
                Assert.Equal("PERSISTED_ACROSS_REBOOT", postRebootOk.PersistenceStatus);
                Assert.True(postRebootOk.IsDisabled);

                // 3. Post-reboot where BITS reverted externally -> DRIFTED_POST_REBOOT
                bitsDrifted = true;
                var postRebootDrift = WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.True(postRebootDrift.HasRebootedSinceApply);
                Assert.Equal("DRIFTED_POST_REBOOT", postRebootDrift.PersistenceStatus);
                Assert.Equal("DISABLE_PARTIAL", postRebootDrift.LiveStatus);
                Assert.False(postRebootDrift.IsDisabled);
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = null;
                WindowsOsCompatibilityProbe.BootTimeUtcHook = null;
                WindowsOsCompatibilityProbe.ProbeHook = null;
                try { Directory.Delete(tempWuRoot, true); } catch { }
            }
        }

        [Fact]
        public void WindowsSecurity_VerifiesPolicyDisabledBehaviorAndCloud_AndHandlesThirdPartyAvAndOrgManagedDevices()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_sec_compat_{Guid.NewGuid():N}");
            string txDir = Path.Combine(Path.GetTempPath(), $"eo_sec_compat_tx_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(txDir);

            try
            {
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = tempDir;

                // Scenario 1: RealTimeProtection/BehaviorMonitor disabled via ADMX policy & MAPSReporting=0,
                // while local MSFT_MpPreference.DisableBehaviorMonitoring & DisableBlockAtFirstSeen remain false (real Windows 11 26300 behavior)
                var snap = MakeFullActiveSnapshot(tamperProtected: false);
                WindowsSecurityControlCoordinator.ProbeHook = () => snap;
                WindowsOsCompatibilityProbe.ProbeHook = () => new WindowsOsCompatibilityDto
                {
                    OsProductName = "Windows 11 Pro",
                    OsEdition = "Professional",
                    BuildNumber = 26100,
                    IsWindows11 = true
                };
                WindowsSecurityControlCoordinator.ApplyComponentHook = (id, _) =>
                {
                    if (id == "defender.realtime")
                    {
                        snap.RealTimeProtectionEnabled = false;
                        snap.DisableRealtimeMonitoring = true;
                    }
                    if (id == "defender.behavior")
                    {
                        // Simulate telemetry BehaviorMonitorEnabled=false while MSFT_MpPreference bool stays false
                        snap.BehaviorMonitorEnabled = false;
                        snap.PolicyDisableBehaviorMonitoring = 1;
                    }
                    if (id == "defender.cloud")
                    {
                        snap.MapsReporting = 0;
                        snap.PolicySpynetReporting = 0;
                    }
                    if (id == "defender.samples") snap.SubmitSamplesConsent = 2;
                    if (id == "defender.scheduled_scan") { snap.ScanScheduleDay = 8; snap.ScheduledScanTaskEnabled = false; }
                    if (id == "smartscreen.pua") { snap.PuaProtection = 0; snap.PolicyPuaProtection = 0; }
                    if (id == "security.network_protection") snap.EnableNetworkProtection = 0;
                    if (id == "security.controlled_folder_access") snap.EnableControlledFolderAccess = 0;
                    if (id == "firewall.domain") snap.FirewallDomainEnabled = false;
                    if (id == "firewall.private") snap.FirewallPrivateEnabled = false;
                    if (id == "firewall.public") snap.FirewallPublicEnabled = false;
                    if (id == "smartscreen.windows") { snap.PolicyEnableSmartScreen = 0; snap.ExplorerSmartScreenEnabled = "Off"; }
                    if (id == "smartscreen.apphost") snap.AppHostWebContentEval = 0;
                    if (id == "smartscreen.edge") { snap.PolicyEdgeSmartScreen = 0; snap.PolicyEdgeSmartScreenPua = 0; }
                    return (true, false, null);
                };

                var result = WindowsSecurityControlCoordinator.ExecuteDisable(
                    new WindowsSecurityControlRequestDto { Confirmed = true, WarningAcknowledged = true, CallerIsElevated = true },
                    new V4RollbackEngine(txDir));

                Assert.Equal(0, result.FailedCount);
                Assert.Equal("DISABLED", Assert.Single(result.Components, c => c.Id == "defender.cloud").Status);
                Assert.Equal("DISABLED", Assert.Single(result.Components, c => c.Id == "defender.behavior").Status);
                Assert.Equal("DISABLED", Assert.Single(result.Components, c => c.Id == "defender.realtime").Status);
                Assert.Equal("BLOCKED", Assert.Single(result.Components, c => c.Id == "defender.av_config").Status);
                Assert.Equal("UNSUPPORTED", Assert.Single(result.Components, c => c.Id == "security.exploit_protection").Status);
                Assert.Equal("PARTIAL", result.Outcome);

                // Scenario 2: Organization-managed (Intune/ATP) Tamper Protection
                WindowsOsCompatibilityProbe.ProbeHook = () => new WindowsOsCompatibilityDto
                {
                    OsProductName = "Windows 11 Enterprise",
                    OsEdition = "Enterprise",
                    BuildNumber = 22631,
                    IsWindows11 = true,
                    IsDomainJoined = true,
                    IsMdmManaged = true
                };
                var orgSnap = MakeFullActiveSnapshot(tamperProtected: true);
                orgSnap.TamperProtectionSource = "ATP";
                WindowsSecurityControlCoordinator.ProbeHook = () => orgSnap;
                var orgStatus = WindowsSecurityControlCoordinator.GetStatus();
                var orgRt = Assert.Single(orgStatus.Components, c => c.Id == "defender.realtime");
                Assert.Equal("BLOCKED", orgRt.Status);
                Assert.Contains("organization-managed", orgRt.Reason, StringComparison.OrdinalIgnoreCase);

                // Scenario 3: Third-party AV registered -> Defender WMI inactive -> accurate UNSUPPORTED naming third-party AV
                WindowsOsCompatibilityProbe.ProbeHook = () => new WindowsOsCompatibilityDto
                {
                    OsProductName = "Windows 10 Home",
                    OsEdition = "Core",
                    BuildNumber = 19045,
                    IsWindows11 = false,
                    IsHomeEdition = true,
                    ThirdPartyAntivirusNames = new List<string> { "Bitdefender Antivirus" },
                    DefenderPassiveMode = true
                };
                var thirdPartySnap = MakeFullActiveSnapshot(tamperProtected: false);
                thirdPartySnap.DefenderWmiAvailable = false;
                WindowsSecurityControlCoordinator.ProbeHook = () => thirdPartySnap;
                var tpStatus = WindowsSecurityControlCoordinator.GetStatus();
                var tpRt = Assert.Single(tpStatus.Components, c => c.Id == "defender.realtime");
                Assert.Equal("UNSUPPORTED", tpRt.Status);
                Assert.Contains("Bitdefender Antivirus", tpRt.Reason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                WindowsSecurityControlCoordinator.ProbeHook = null;
                WindowsSecurityControlCoordinator.ApplyComponentHook = null;
                WindowsSecurityControlCoordinator.BackupRootOverrideForTests = null;
                WindowsOsCompatibilityProbe.ProbeHook = null;
                WindowsOsCompatibilityProbe.BootTimeUtcHook = null;
                try { Directory.Delete(tempDir, true); } catch { }
                try { Directory.Delete(txDir, true); } catch { }
            }
        }
    }
}
