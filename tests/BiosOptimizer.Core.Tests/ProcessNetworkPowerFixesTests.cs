#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using Microsoft.Win32;
using Xunit;
using ServiceRunningState = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;
using ServiceStartupType = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;

namespace BiosOptimizer.Core.Tests
{
    [Collection("UnifiedSettingsSerial")]
    public class ProcessNetworkPowerFixesTests
    {
        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot EmptySnapshot(params DiscoveredProcessInfo[] procs) =>
            new(
                procs,
                procs.ToDictionary(p => p.Identity.ProcessId),
                Array.Empty<DiscoveredServiceInfo>(),
                Array.Empty<StartupSourceCandidate>(),
                DateTime.UtcNow);

        private static AdaptiveProcessManagerConfig EnabledConfig() => new()
        {
            IsEnabled = true,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
        };

        [Fact]
        public void CanonicalProtectionProtectsWindowsIntelAmdNvidiaSecurityAndHardwareDrivers()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            var nvidiaTelemetrySvc = new DiscoveredServiceInfo
            {
                ServiceName = "NvTelemetryContainer",
                DisplayName = "NVIDIA Telemetry Container",
                BinaryPath = @"C:\Program Files\NVIDIA Corporation\NvTelemetry\NvTelemetryContainer.exe",
                Publisher = "NVIDIA Corporation",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var nvRes = classifier.ClassifyService(nvidiaTelemetrySvc, EmptySnapshot(), cfg);
            Assert.False(nvRes.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Protected, nvRes.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.NVIDIA_DRIVER_OR_SERVICE, nvRes.CanonicalCategory);

            var intelSvc = new DiscoveredServiceInfo
            {
                ServiceName = "ipfsvc",
                DisplayName = "Intel Innovation Platform Framework Service",
                BinaryPath = @"C:\Windows\System32\DriverStore\FileRepository\ipf\ipfsvc.exe",
                Publisher = "Intel Corporation",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var intelRes = classifier.ClassifyService(intelSvc, EmptySnapshot(), cfg);
            Assert.False(intelRes.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Protected, intelRes.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.INTEL_DRIVER_OR_SERVICE, intelRes.CanonicalCategory);

            var amdSvc = new DiscoveredServiceInfo
            {
                ServiceName = "AMD External Events Utility",
                DisplayName = "AMD External Events Utility",
                BinaryPath = @"C:\Program Files\AMD\CNext\CNext\atiesrxx.exe",
                Publisher = "Advanced Micro Devices, Inc.",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var amdRes = classifier.ClassifyService(amdSvc, EmptySnapshot(), cfg);
            Assert.False(amdRes.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Protected, amdRes.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.AMD_DRIVER_OR_SERVICE, amdRes.CanonicalCategory);

            var defenderProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(5001, DateTime.UtcNow, "MsMpEng", @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe", 1, 4, "services"),
                Publisher = "Microsoft Corporation",
                FileDescription = "Antimalware Service Executable",
                IsSignedOrHasPublisher = true
            };
            var secRes = classifier.ClassifyProcess(defenderProc, EmptySnapshot(defenderProc), cfg);
            Assert.True(secRes.IsProtected);
            Assert.Equal(CanonicalLifecycleCategory.SECURITY_PROTECTED, secRes.CanonicalCategory);
        }

        [Fact]
        public void ActiveWorkAndUnknownProcessesFailClosedAndAreProtected()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            var encoderProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(6002, DateTime.UtcNow, "ffmpeg", @"C:\Tools\ffmpeg.exe", 1, 4, "explorer"),
                Publisher = "FFmpeg",
                FileDescription = "FFmpeg active media encoder",
                CommandLine = "ffmpeg -i input.mp4 output.mp4",
                IsSignedOrHasPublisher = true
            };
            var encRes = classifier.ClassifyProcess(encoderProc, EmptySnapshot(encoderProc), cfg);
            Assert.True(encRes.IsProtected);
            Assert.Equal(CandidateLifecycleClass.Active, encRes.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK, encRes.CanonicalCategory);

            var unknownProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(6003, DateTime.UtcNow, "mysterytool", string.Empty, 1, 4, "explorer")
            };
            var unkRes = classifier.ClassifyProcess(unknownProc, EmptySnapshot(unknownProc), cfg);
            Assert.True(unkRes.IsProtected);
            Assert.Equal(CandidateLifecycleClass.Unknown, unkRes.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW, unkRes.CanonicalCategory);

            var unknownStartup = new StartupSourceCandidate
            {
                SourceType = StartupSourceType.RegistryRun,
                LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                ValueOrTaskName = "MysteryStartupEntry",
                ExecutablePath = string.Empty,
                Publisher = string.Empty,
                OriginalEnabledState = true,
                UserScope = "CurrentUser",
                OwningAppId = "Mystery"
            };
            var stUnkRes = classifier.ClassifyStartupCandidate(unknownStartup, EmptySnapshot(), cfg);
            Assert.False(stUnkRes.IsEligibleToManage);
            Assert.Equal(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW, stUnkRes.CanonicalCategory);
        }

        [Fact]
        public void LicensingServicesProtectedWhileIdleThirdPartyAutoStartServiceIsGovernable()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            var redGiantLicensing = new DiscoveredServiceInfo
            {
                ServiceName = "MaxonAppService",
                DisplayName = "Maxon App Service (Red Giant Licensing)",
                BinaryPath = @"C:\Program Files\Maxon\App\MaxonAppService.exe",
                Publisher = "Maxon Computer GmbH",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var rgRes = classifier.ClassifyService(redGiantLicensing, EmptySnapshot(), cfg);
            Assert.False(rgRes.IsEligibleToManage);
            Assert.Equal(CanonicalLifecycleCategory.THIRD_PARTY_SERVICE, rgRes.CanonicalCategory);

            var idleUltraViewerSvc = new DiscoveredServiceInfo
            {
                ServiceName = "UltraViewService",
                DisplayName = "UltraViewer Auto-Start Service",
                BinaryPath = @"C:\Program Files (x86)\UltraViewer\UltraViewService.exe",
                Publisher = "DucFabulous",
                RunningState = ServiceRunningState.Stopped,
                StartupType = ServiceStartupType.Automatic
            };
            var uvRes = classifier.ClassifyService(idleUltraViewerSvc, EmptySnapshot(), cfg);
            // UltraViewer (remote access) is protected even when idle/closed: it must never become an unwanted auto-start candidate.
            Assert.False(uvRes.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Protected, uvRes.LifecycleClass);
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task DisposableThirdPartyStartupEntryDisableAndRestoreVerifyRealWindowsReadback()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"EO_StartupGov_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string dummyUpdaterExe = Path.Combine(tempDir, "EoDisposableThirdPartyUpdater.exe");
            File.WriteAllBytes(dummyUpdaterExe, new byte[] { 0x4D, 0x5A });

            const string runSub = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string approvedSub = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
            string valName = $"EoDisposableUpdater_{Guid.NewGuid():N}"[..24];
            string journalPath = Path.Combine(tempDir, "journal.json");
            var journal = new StateJournal(journalPath);
            var audit = new LifecycleAuditLogger(Path.Combine(tempDir, "audit.jsonl"));

            var originalSettings = UnifiedSettingsStore.LoadSafe();
            try
            {
                var enabledSettings = UnifiedSettingsStore.LoadSafe();
                enabledSettings.AiOptimizationEnabled = true;
                enabledSettings.AiEnabled = true;
                enabledSettings.AiProcessKillerEnabled = true;
                enabledSettings.Policies.ProcessKiller = true;
                UnifiedSettingsStore.Save(enabledSettings);

                using (var runKey = Registry.CurrentUser.CreateSubKey(runSub, writable: true))
                    runKey!.SetValue(valName, $"\"{dummyUpdaterExe}\" --background-update", RegistryValueKind.String);
                using (var appKey = Registry.CurrentUser.CreateSubKey(approvedSub, writable: true))
                {
                    var enabledBytes = new byte[12];
                    enabledBytes[0] = 0x02;
                    appKey!.SetValue(valName, enabledBytes, RegistryValueKind.Binary);
                }

                var executor = new UnifiedLifecycleExecutor(journal: journal, audit: audit);
                string targetId = $"RegistryRun:HKCU\\{runSub}|{valName}";

                var disableOutcome = await executor.SetStartupGovernanceAsync(targetId, disable: true, EnabledConfig(), "UnitTestDisable");
                Assert.True(disableOutcome.Success, disableOutcome.Message);
                Assert.Equal(nameof(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE), disableOutcome.CanonicalCategory);
                Assert.Equal("STARTUP_DISABLED", disableOutcome.FinalState);
                Assert.True(disableOutcome.RollbackAvailable);

                using (var chk = Registry.CurrentUser.OpenSubKey(approvedSub, false))
                {
                    var bytes = chk?.GetValue(valName) as byte[];
                    Assert.NotNull(bytes);
                    Assert.Equal(0x03, bytes![0]);
                }

                var restoreOutcome = await executor.SetStartupGovernanceAsync(targetId, disable: false, EnabledConfig(), "UnitTestRestore");
                Assert.True(restoreOutcome.Success, restoreOutcome.Message);
                Assert.Equal("STARTUP_ENABLED", restoreOutcome.FinalState);

                using (var chkRestored = Registry.CurrentUser.OpenSubKey(approvedSub, false))
                {
                    var bytes = chkRestored?.GetValue(valName) as byte[];
                    Assert.NotNull(bytes);
                    Assert.Equal(0x02, bytes![0]);
                }
            }
            finally
            {
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(runSub, writable: true);
                    runKey?.DeleteValue(valName, throwOnMissingValue: false);
                    using var appKey = Registry.CurrentUser.OpenSubKey(approvedSub, writable: true);
                    appKey?.DeleteValue(valName, throwOnMissingValue: false);
                }
                catch { }
                try { UnifiedSettingsStore.Save(originalSettings); } catch { }
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task NetworkDnsFlushAndUnknownTargetReturnStructuredVerificationAndStates()
        {
            var engine = new NetworkOptimizerEngine(new BackupManager());
            var flush = await engine.FlushDnsCacheDetailedAsync();
            Assert.True(flush.Success, flush.Message);
            Assert.Equal("OPTIMIZED", flush.FinalState);
            Assert.Equal("NONE", flush.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(flush.ReadBackResult));
            Assert.False(string.IsNullOrWhiteSpace(flush.OperationId));

            var unknown = await engine.ApplyNetworkActionDetailedAsync("net.nonexistent.invalid_action");
            Assert.False(unknown.Success);
            Assert.Equal("FAILED", unknown.FinalState);
            Assert.Equal("NOT_FOUND", unknown.ErrorCode);
            Assert.NotEqual("OPTIMIZED", unknown.FinalState);
        }

        [Fact]
        public void PowerPlanPartialVerificationSeparatesActiveSchemeFromUnsupportedAndFailedSettings()
        {
            var settings = new List<PowerPlanSettingItem>();
            for (int i = 0; i < 4; i++)
                settings.Add(new PowerPlanSettingItem { Name = $"Verified_{i}", Supported = true, Applied = true, Verified = true });
            for (int i = 0; i < 8; i++)
                settings.Add(new PowerPlanSettingItem { Name = $"Unsupported_{i}", Supported = false, Applied = false, Verified = false });
            settings.Add(new PowerPlanSettingItem { Name = "Failed_PCIE_ASPM", Supported = true, Applied = true, Verified = false });

            var op = new PowerPlanOperationResult
            {
                Success = true,
                Verified = true,
                ActiveSchemeVerified = true,
                ActiveSchemeName = "Error Optimizer AI — Max Performance"
            };

            PowerPlanEngine.FinalizePlanSettingsVerification(op, settings, PowerPlanEngine.BalancedGuid, isModernStandby: true, "AI Max Performance");

            Assert.Equal("PARTIALLY_APPLIED", op.ActivationStatus);
            Assert.True(op.ActiveSchemeVerified);
            Assert.Equal(13, op.SettingsTotal);
            Assert.Equal(4, op.SettingsVerified);
            Assert.Equal(8, op.SettingsUnsupported);
            Assert.Equal(1, op.SettingsFailed);
            Assert.Single(op.FailedSettingNames);
            Assert.Equal("Failed_PCIE_ASPM", op.FailedSettingNames[0]);
            Assert.Equal(8, op.UnsupportedSettingNames.Count);
            Assert.Contains("4/13 settings confirmed", op.Message);
            Assert.Contains("8 unsupported", op.Message);
            Assert.Contains("1 failed", op.Message);
            Assert.Contains("Failed_PCIE_ASPM", op.Message);
        }

        [Fact]
        public void PowerPlanGuidsMatchCanonicalWindowsPowerCfgAliases()
        {
            Assert.Equal("94d3a615-a899-4ac5-ae2b-e4d8f634367f", PowerPlanEngine.GUID_SYSCOOLPOL.ToString("D"));
            Assert.Equal("36687f9e-e3a5-4dbf-b1dc-15eb381c6863", PowerPlanEngine.GUID_PERFEPP.ToString("D"));
            Assert.Equal("6738e2c4-e8a5-4a42-b16a-e040e769756e", PowerPlanEngine.GUID_DISKIDLE.ToString("D"));
            Assert.Equal("501a4d13-42af-4429-9fd1-a8218c268e20", PowerPlanEngine.GUID_PCIEXPRESS_SETTINGS_SUBGROUP.ToString("D"));
            Assert.Equal("ee12f906-d277-404b-b6da-e5fa1a576df5", PowerPlanEngine.GUID_ASPM.ToString("D"));
            Assert.Equal("7516b95f-f776-4464-8c53-06167f40cc99", PowerPlanEngine.GUID_VIDEO_SUBGROUP.ToString("D"));
            Assert.Equal("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e", PowerPlanEngine.GUID_VIDEOIDLE.ToString("D"));
            Assert.Equal("19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", PowerPlanEngine.GUID_WIRELESS_SUBGROUP.ToString("D"));
            Assert.Equal("48e6b7a6-50f5-4782-a5d4-53bb8f07e226", PowerPlanEngine.GUID_USB_SELECTIVE_SUSPEND.ToString("D"));
            Assert.Equal("93b8b6dc-0698-4d1c-9ee4-0644e900c85d", PowerPlanEngine.GUID_HETEROGENEOUS_THREAD_SCHEDULING.ToString("D"));
            Assert.Equal("bae08b81-2d5e-4688-ad6a-13243356654b", PowerPlanEngine.GUID_HETEROGENEOUS_SHORT_THREAD_SCHEDULING.ToString("D"));
        }

        [Fact]
        public void RedGiantAndMaxonServicesGovernedIndividuallyClosedVsActiveOrLicensing()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            var rgService = new DiscoveredServiceInfo
            {
                ServiceName = "Red Giant Service",
                DisplayName = "Red Giant Service",
                Description = "Provides common services to Maxon products.",
                BinaryPath = @"C:\Program Files\Red Giant\Services\Red Giant Service.exe",
                Publisher = "Maxon Computer GmbH",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };

            // Closed state: no host NLE / 3D / installer active -> safe to stop & set Manual
            var closedSnap = EmptySnapshot();
            var rgClosed = classifier.ClassifyService(rgService, closedSnap, cfg, Array.Empty<DetectedApplicationSession>());
            Assert.True(rgClosed.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, rgClosed.LifecycleClass);
            Assert.Equal(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, rgClosed.CanonicalCategory);

            // Active state: Cinema 4D open -> protected
            var c4dProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(8101, DateTime.UtcNow, "Cinema 4D", @"C:\Program Files\Maxon\Cinema 4D\Cinema 4D.exe", 1, 4, "explorer"),
                Publisher = "Maxon Computer GmbH",
                IsSignedOrHasPublisher = true
            };
            var rgActive = classifier.ClassifyService(rgService, EmptySnapshot(c4dProc), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(rgActive.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Active, rgActive.LifecycleClass);

            // UltraViewer open/minimized/tray -> UltraViewService protected
            var uvDesktop = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(8102, DateTime.UtcNow, "UltraViewer_Desktop", @"C:\Program Files (x86)\UltraViewer\UltraViewer_Desktop.exe", 1, 4, "explorer"),
                Publisher = "DUC FABULOUS CO.,LTD",
                InstallDirectory = @"C:\Program Files (x86)\UltraViewer",
                IsSignedOrHasPublisher = true
            };
            var uvSvc = new DiscoveredServiceInfo
            {
                ServiceName = "UltraViewService",
                DisplayName = "UltraViewer Service",
                BinaryPath = @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe",
                InstallDirectory = @"C:\Program Files (x86)\UltraViewer",
                Publisher = "DUC FABULOUS CO.,LTD",
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var uvOpen = classifier.ClassifyService(uvSvc, EmptySnapshot(uvDesktop), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(uvOpen.IsEligibleToManage);
            // Remote access is now protected unconditionally (policy gate), not only while its UI is open
            Assert.Equal(CandidateLifecycleClass.Protected, uvOpen.LifecycleClass);
        }

        [Fact]
        public async Task NetworkScanReadsSystemResponsivenessDecimalAndOffloadSupportHonestly()
        {
            var engine = new NetworkOptimizerEngine(new BackupManager());
            var plan = await engine.PlanNetworkOptimizationAsync(includeDiagnostics: false);

            var resp = plan.Actions.FirstOrDefault(a => a.Id == "net.mmcss.systemresponsiveness");
            Assert.NotNull(resp);
            Assert.DoesNotContain("a%", resp!.CurrentValue, StringComparison.OrdinalIgnoreCase);

            var offload = plan.Actions.FirstOrDefault(a => a.Id == "net.adapter.checksum_offload");
            Assert.NotNull(offload);
            Assert.True(offload!.FinalState is "ALREADY_OPTIMAL" or "PENDING" or "UNSUPPORTED");
        }

        [Fact]
        public void SafetyKernelServiceStop_AllowsScopedClosedAppServices_WhileStillBlockingCoreSecurityAndConnectivity()
        {
            var kernel = new BiosOptimizer.Core.V4.Safety.SafetyKernel(new BiosOptimizer.Core.V4.Safety.ProtectedProcessPolicy());

            // Default overload preserves strict S07_PROTECTED_SERVICE protection
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("Red Giant Service", 0x10u, 0x01u, 2u, false, false, false, out string defaultRule, out _));
            Assert.Equal("S07_PROTECTED_SERVICE", defaultRule);

            // Scoped closed-app governance allows stopping safe third-party app service
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Allow,
                kernel.EvaluateServiceStop("Red Giant Service", 0x10u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out string rgRule, out _));
            Assert.Equal("ALLOW_SERVICE", rgRule);

            // Remote access is never governable, even with closed-app governance
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("UltraViewService", 0x10u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out string uvRule, out _));
            Assert.Equal("S07_PROTECTED_SERVICE", uvRule);

            // Critical Windows, security, anti-cheat, connectivity, kernel driver & dependent services MUST still deny
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("WinDefend", 0x10u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out _, out _));
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("vgc", 0x10u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out _, out _));
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("WlanSvc", 0x10u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out _, out _));
            Assert.Equal(
                BiosOptimizer.IPC.Contracts.SafetyVerdict.Deny,
                kernel.EvaluateServiceStop("Red Giant Service", 0x01u, 0x01u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out string driverRule, out _));
            Assert.Equal("S01", driverRule);
        }
    }
}
