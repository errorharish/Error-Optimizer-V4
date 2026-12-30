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
using BiosOptimizer.Core.V4.AIProcessKiller;
using BiosOptimizer.Core.V4.Persistent;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    [Collection("UnifiedSettingsSerial")]
    public class ProcessNetworkPowerFixesTests
    {
        [Fact]
    public async Task NetworkUnknownTarget_ReturnsStructuredNotFoundWithoutLiveMutation()
    {
        var engine = new NetworkOptimizerEngine(new BackupManager());
        var unknown = await engine.ApplyNetworkActionDetailedAsync("net.nonexistent.invalid_action");
        Assert.False(unknown.Success);
        Assert.Equal("FAILED", unknown.FinalState);
        Assert.Equal("NOT_FOUND", unknown.ErrorCode);
        Assert.NotEqual("OPTIMIZED", unknown.FinalState);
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
        public void RedGiantAndUltraViewerServices_ProtectedByRoleAndClosedAppInvariant()
        {
            var detector = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var serviceAnalyzer = new ServiceDependencyAnalyzer();

            var rgService = new DiscoveredComponentRecord
            {
                ComponentKey = "svc:Red Giant Service",
                Kind = ComponentKind.Service,
                Name = "Red Giant Service",
                ServiceName = "Red Giant Service",
                DisplayName = "Red Giant Service",
                ExecutablePath = @"C:\Program Files\Red Giant\Services\Red Giant Service.exe",
                Publisher = "Maxon Computer GmbH",
                IsSignatureValid = true,
                RunningState = BiosOptimizer.Core.V4.Persistent.ServiceRunningState.Running,
                StartupType = BiosOptimizer.Core.V4.Persistent.ServiceStartupType.Automatic
            };

            // Closed state: even when GUI is closed, background services are never terminated solely because app GUI is closed
            var ownershipClosed = new OwnershipAnalysisResult
            {
                ComponentKey = rgService.ComponentKey,
                ApplicationName = "Red Giant",
                HasCertainOwnership = true,
                IsUserActive = false
            };
            var rgClosed = serviceAnalyzer.AnalyzeService(
                rgService,
                ownershipClosed,
                new[] { rgService },
                new Dictionary<string, OwnershipAnalysisResult> { [rgService.ComponentKey] = ownershipClosed });
            Assert.True(rgClosed.HasDependencyOrUncertainty);

            // UltraViewer open/minimized or closed -> UltraViewService always protected
            var uvSvc = new DiscoveredComponentRecord
            {
                ComponentKey = "svc:UltraViewService",
                Kind = ComponentKind.Service,
                Name = "UltraViewService",
                ServiceName = "UltraViewService",
                DisplayName = "UltraViewer Service",
                ExecutablePath = @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe",
                Publisher = "DUC FABULOUS CO.,LTD",
                IsSignatureValid = true,
                RunningState = BiosOptimizer.Core.V4.Persistent.ServiceRunningState.Running,
                StartupType = BiosOptimizer.Core.V4.Persistent.ServiceStartupType.Automatic
            };
            var uvDecision = detector.Evaluate(uvSvc, detector.CaptureHardwareFacts());
            Assert.True(uvDecision.IsProtected);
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
