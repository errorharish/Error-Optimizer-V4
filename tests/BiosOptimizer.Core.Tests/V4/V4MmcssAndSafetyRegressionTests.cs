#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public class V4MmcssAndSafetyRegressionTests
    {
        #region MMCSS Behavior Tests

        [Fact]
        public void Mmcss_GpuPerformanceHandler_DoesNotClaimGpuPriorityImprovement()
        {
            var handler = new GpuPerformanceHandler();
            var entry = new OptimizationEntry
            {
                Id = "GPUPerformance",
                DisplayName = "MMCSS Games Scheduling",
                SourceProfile = "TestProfile"
            };

            string display = handler.GetCurrentValueDisplay(entry);
            Assert.NotNull(display);
            // Display should reflect scheduling category and SFIO, not claim GPU Priority 8 as maximized GPU performance
            Assert.DoesNotContain("GPU scheduling priority already maximized", display);
        }

        [Fact]
        public void Mmcss_OptimizationCatalog_GamesPriorityAccuratelyDocumented()
        {
            var mmcssOpt = OptimizationCatalog.Instance.GetById("GAMING.MMCSS_GAMES_PRIORITY");

            Assert.NotNull(mmcssOpt);
            Assert.Contains("SFIO", mmcssOpt.Name);
            Assert.Contains("GPU Priority is not currently used", mmcssOpt.Description);
            Assert.Contains("Priority is treated as 2", mmcssOpt.Description);
        }

        [Fact]
        public void Mmcss_SystemResponsiveness_ClampBehaviorDocumented()
        {
            var srOpt = OptimizationCatalog.Instance.GetById("SYSTEM.MMCSS_SYSTEM_RESPONSIVENESS_CLAMP");

            Assert.NotNull(srOpt);
            Assert.Contains("clamp", srOpt.Description, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void LargePageMinimum_PageFaultClustering_ClassifiedAsDisabledPendingValidation()
        {
            var lpmOpt = OptimizationCatalog.Instance.GetById("RAM.PAGE_FAULT_CLUSTERING");

            Assert.NotNull(lpmOpt);
            Assert.Contains("LargePageMinimum has no documented effect", lpmOpt.Description);
            var eval = lpmOpt.Evaluator!(null!);
            Assert.Equal(OptimizationAuditStatus.NotApplicable, eval.Status);
            Assert.Contains("disabled pending validation", eval.Reason, StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Distinct Convergence Status Tests

        [Fact]
        public void ConvergenceStatus_Constants_AreDistinctAndValid()
        {
            Assert.Equal("NO_SAFE_CANDIDATES_REMAINING", OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING);
            Assert.Equal("TARGET_REACHED", OptimizationResultStates.TARGET_REACHED);
            Assert.Equal("PASS_LIMIT_REACHED", OptimizationResultStates.PASS_LIMIT_REACHED);
            Assert.Equal("DIMINISHING_RETURNS", OptimizationResultStates.DIMINISHING_RETURNS);
            Assert.Equal("TIMEOUT", OptimizationResultStates.TIMEOUT);
            Assert.Equal("CANCELLED", OptimizationResultStates.CANCELLED);
            Assert.Equal("PARTIAL_FAILURE", OptimizationResultStates.PARTIAL_FAILURE);

            var set = new HashSet<string>
            {
                OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING,
                OptimizationResultStates.TARGET_REACHED,
                OptimizationResultStates.PASS_LIMIT_REACHED,
                OptimizationResultStates.DIMINISHING_RETURNS,
                OptimizationResultStates.TIMEOUT,
                OptimizationResultStates.CANCELLED,
                OptimizationResultStates.PARTIAL_FAILURE
            };

            Assert.Equal(7, set.Count);
        }

        [Fact]
        public void ProcessOpportunityEngine_WithinTargetBand_ReturnsTrueWhenWithinCeiling()
        {
            var engine = new ProcessOpportunityEngine();
            var band = new ProcessTargetBandDto
            {
                TargetFootprintFloor = 50,
                TargetFootprintCeiling = 80
            };

            Assert.True(engine.IsWithinTargetBand(70, band));
            Assert.True(engine.IsWithinTargetBand(80, band));
            Assert.False(engine.IsWithinTargetBand(85, band));
        }

        #endregion

        #region MSI Mode Safety Tests

        [Fact]
        public void MsiModeSafety_RejectsCoreSystemBridgeControllers()
        {
            var engine = MsiModeSafetyEngine.Instance;
            var bridgeDev = new MsiDeviceCandidate
            {
                DeviceId = "PCI\\VEN_8086&DEV_1901",
                HardwareId = "PCI\\VEN_8086&DEV_1901&SUBSYS_00000000",
                DeviceDescription = "Intel Xeon E3 - 1200/1500 v5/6th Gen Intel Core PCIe Root Port",
                DriverService = "pci",
                DeviceClass = "System"
            };

            var eval = engine.EvaluateDeviceMsiSafety(bridgeDev);
            Assert.False(eval.IsSafeToApply);
            Assert.Equal(MsiSafetyStatus.Unsupported, eval.Status);
            Assert.Contains("strictly prohibited", eval.Reason);
        }

        [Fact]
        public void MsiModeSafety_NeverEnablesMsiWithoutDriverCapabilityAndWhitelist()
        {
            var engine = MsiModeSafetyEngine.Instance;
            var unknownGpu = new MsiDeviceCandidate
            {
                DeviceId = "PCI\\VEN_10DE&DEV_2484",
                HardwareId = "PCI\\VEN_10DE&DEV_2484&SUBSYS_00000000",
                DeviceDescription = "NVIDIA GeForce RTX 3070",
                DriverService = "nvlddmkm",
                DeviceClass = "Display",
                IsDriverMsiCapable = false, // Not verified
                IsVendorWhitelisted = false // Not whitelisted
            };

            var eval = engine.EvaluateDeviceMsiSafety(unknownGpu);
            Assert.False(eval.IsSafeToApply);
            Assert.Equal(MsiSafetyStatus.DisabledPendingValidation, eval.Status);
            Assert.Contains("Bypassed for device safety", eval.Reason);
        }

        [Fact]
        public void MsiModeSafety_RollbackRestoresPreviousStateOrDeletesKey()
        {
            var engine = MsiModeSafetyEngine.Instance;
            var recKeyNotExist = new V4TransactionRecord
            {
                TargetType = "MsiInterruptProperties",
                TargetIdentifier = @"SYSTEM\CurrentControlSet\Enum\PCI\NonExistentTestDevice\MessageSignaledInterruptProperties",
                PreviousState = "KEY_DID_NOT_EXIST",
                NewState = "1"
            };

            // Test execution handles missing key safely
            bool ok = engine.RollbackMsi(recKeyNotExist, out string msg);
            Assert.True(ok);
            Assert.Contains("Restored MSI state", msg);
        }

        #endregion

        #region Defender Exclusion Consent & Path Validation Tests

        [Fact]
        public void DefenderExclusion_DisabledByDefault()
        {
            var engine = DefenderExclusionPolicyEngine.Instance;
            Assert.False(engine.IsAutomaticBroadExclusionEnabled);
        }

        [Fact]
        public void DefenderExclusion_ExposesSecurityWarning()
        {
            Assert.False(string.IsNullOrWhiteSpace(DefenderExclusionPolicyEngine.SecurityWarning));
            Assert.Contains("SECURITY WARNING", DefenderExclusionPolicyEngine.SecurityWarning);
            Assert.Contains("reduces antivirus protection", DefenderExclusionPolicyEngine.SecurityWarning);
        }

        [Fact]
        public void DefenderExclusion_RejectsExecutionWithoutExplicitUserConsent()
        {
            var engine = DefenderExclusionPolicyEngine.Instance;
            var rollback = new V4RollbackEngine();

            bool ok = engine.AddExclusionWithConsent(
                path: @"C:\Games\VerifiedGame",
                userConsented: false,
                batchId: "TEST-BATCH",
                rollbackEngine: rollback,
                out string msg);

            Assert.False(ok);
            Assert.Contains("Explicit user consent is required", msg);
        }

        [Fact]
        public void DefenderExclusion_RejectsDriveRootsAndWildcards()
        {
            var engine = DefenderExclusionPolicyEngine.Instance;

            // Drive roots
            Assert.False(engine.ValidateExclusionPath("C:\\", out var err1));
            Assert.Contains("strictly prohibited", err1);

            Assert.False(engine.ValidateExclusionPath("D:", out var err2));
            Assert.Contains("strictly prohibited", err2);

            // Wildcards
            Assert.False(engine.ValidateExclusionPath(@"C:\Games\*", out var err3));
            Assert.Contains("Wildcards are strictly prohibited", err3);

            // Relative path
            Assert.False(engine.ValidateExclusionPath(@"Games\MyGame", out var err4));
            Assert.Contains("not an absolute path", err4);
        }

        [Fact]
        public void DefenderExclusion_RejectsSystemAndWindowsDirectories()
        {
            var engine = DefenderExclusionPolicyEngine.Instance;
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            Assert.False(engine.ValidateExclusionPath(winDir, out var err1));
            Assert.Contains("strictly prohibited", err1);

            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            Assert.False(engine.ValidateExclusionPath(sysDir, out var err2));
            Assert.Contains("strictly prohibited", err2);
        }

        [Fact]
        public void DefenderExclusion_AcceptsValidExistingDirectory()
        {
            var engine = DefenderExclusionPolicyEngine.Instance;
            string tempDir = Path.GetTempPath().TrimEnd('\\', '/');

            bool valid = engine.ValidateExclusionPath(tempDir, out var err);
            Assert.True(valid, $"Expected valid directory '{tempDir}' but got error: {err}");
        }

        #endregion
    }
}
