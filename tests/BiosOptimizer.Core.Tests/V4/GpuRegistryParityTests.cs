#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.V4.Architecture;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class GpuRegistryParityTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly Func<string, string?>? _prevLiveHook;
        private static readonly string CanSchedCat = GlobalOptimizationRegistry.NormalizeTarget(
            "SetRegistryValue",
            @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category");
        private static readonly string CanSfio = GlobalOptimizationRegistry.NormalizeTarget(
            "SetRegistryValue",
            @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority");

        public GpuRegistryParityTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_gpu_parity_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _prevLiveHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            GpuRegistryValueEngine.ResetTestHooks();
            GpuRegistryValueEngine.SnapshotDirectoryOverrideForTests = _tempDir;
            GpuRegistryValueEngine.Instance.InvalidateCache();
            GlobalAppliedStateManager.Instance.RecordRollback(CanSchedCat, "Medium");
            GlobalAppliedStateManager.Instance.RecordRollback(CanSfio, "Normal");
        }

        public void Dispose()
        {
            GlobalAppliedStateManager.LiveValueOverrideHook = _prevLiveHook;
            GpuRegistryValueEngine.ResetTestHooks();
            GpuRegistryValueEngine.Instance.InvalidateCache();
            GlobalAppliedStateManager.Instance.RecordRollback(CanSchedCat, "Medium");
            GlobalAppliedStateManager.Instance.RecordRollback(CanSfio, "Normal");
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Ignore transient cleanup lock
            }
        }

        [Fact]
        public void EvaluateGpuOptimizationPlan_ReturnsUnifiedCatalogAndReadOnlyAudit()
        {
            var plan = GpuRegistryValueEngine.Instance.EvaluateGpuOptimizationPlan("Normal", forceRescan: true);

            Assert.Equal("GpuRegistryValues", plan.ModuleId);
            Assert.Equal("GPU Registry Values", plan.ModuleTitle);
            Assert.False(string.IsNullOrWhiteSpace(plan.HardwareSummary));
            Assert.Equal(plan.TotalCatalogCount, plan.Items.Count + plan.ExcludedItems.Count);
            Assert.Equal(plan.EligibleCount, plan.Items.Count);

            var diagnostic = plan.ExcludedItems.FirstOrDefault(x => x.Id == "gpu.diagnostic.tdr_delay");
            Assert.NotNull(diagnostic);
            Assert.Equal(EligibilityState.READ_ONLY_AUDIT, diagnostic!.EligibilityState);
            Assert.DoesNotContain(plan.Items, x => x.Id == "gpu.diagnostic.tdr_delay");
        }

        [Fact]
        public async Task ExecuteGpuPlanAsync_AlreadyOptimal_NoWritesAndReturnsAlreadyOptimal()
        {
            var registryState = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"] = "High",
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority"] = "High",
                [@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode"] = 2,
                [@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\VRROptimizeEnable"] = 1,
            };

            GpuRegistryValueEngine.RegistryReadHookForTests = (_, subKey, valName) =>
                registryState.TryGetValue($@"{subKey}\{valName}", out var val) ? (true, val) : (true, null);
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                can.EndsWith(@"\SCHEDULING CATEGORY", StringComparison.OrdinalIgnoreCase)
                    ? registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"]?.ToString()
                    : (can.EndsWith(@"\SFIO PRIORITY", StringComparison.OrdinalIgnoreCase)
                        ? registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority"]?.ToString()
                        : null);

            bool writeCalled = false;
            GpuRegistryValueEngine.RegistryWriteHookForTests = (_, _, _, _) => { writeCalled = true; };

            var res = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "gpu.mmcss.scheduling_category",
                    "gpu.mmcss.sfio_priority"
                });

            Assert.True(res.Success);
            Assert.Equal("ALREADY_OPTIMAL", res.Status);
            Assert.False(writeCalled);
            Assert.Equal(0, res.VerifiedCount);
            Assert.Equal(2, res.AlreadyOptimizedCount);
        }

        [Fact]
        public async Task ExecuteGpuPlanAsync_AccessDeniedKey_ClassifiedAsRequiresAdminAndBlocked()
        {
            GpuRegistryValueEngine.RegistryReadHookForTests = (_, _, valName) =>
            {
                if (string.Equals(valName, "Scheduling Category", StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Simulated HKLM access denied");
                if (string.Equals(valName, "SFIO Priority", StringComparison.OrdinalIgnoreCase))
                    return (true, "Normal");
                return (true, null);
            };

            bool blockedWriteAttempted = false;
            GpuRegistryValueEngine.RegistryWriteHookForTests = (_, valName, _, _) =>
            {
                if (string.Equals(valName, "Scheduling Category", StringComparison.OrdinalIgnoreCase))
                    blockedWriteAttempted = true;
            };

            var plan = GpuRegistryValueEngine.Instance.EvaluateGpuOptimizationPlan("Normal", forceRescan: true);
            var deniedItem = plan.ExcludedItems.FirstOrDefault(x => x.Id == "gpu.mmcss.scheduling_category");
            Assert.NotNull(deniedItem);
            Assert.Equal(EligibilityState.REQUIRES_ADMIN, deniedItem!.EligibilityState);
            Assert.Equal("REQUIRES_ADMIN", deniedItem.CanonicalStatus);

            var res = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gpu.mmcss.scheduling_category" });

            Assert.False(res.Success);
            Assert.False(blockedWriteAttempted);
            Assert.Contains("gpu.mmcss.scheduling_category", res.RejectedIds);
            Assert.True(res.RequiresAdminCount >= 1);
        }

        [Fact]
        public async Task ExecuteGpuPlanAsync_UnwritableSnapshotDirectory_FailsClosedBeforeMutation()
        {
            string blockerFile = Path.Combine(_tempDir, "not_a_directory");
            File.WriteAllText(blockerFile, "file-blocker");
            GpuRegistryValueEngine.SnapshotDirectoryOverrideForTests = Path.Combine(blockerFile, "nested");

            GpuRegistryValueEngine.RegistryReadHookForTests = (_, _, valName) =>
                string.Equals(valName, "Scheduling Category", StringComparison.OrdinalIgnoreCase)
                    ? (true, "Medium")
                    : (true, null);
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                can.EndsWith(@"\SCHEDULING CATEGORY", StringComparison.OrdinalIgnoreCase) ? "Medium" : null;

            bool mutated = false;
            GpuRegistryValueEngine.RegistryWriteHookForTests = (_, _, _, _) => { mutated = true; };

            var res = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gpu.mmcss.scheduling_category" });

            Assert.False(res.Success);
            Assert.Equal("FAILED", res.Status);
            Assert.False(mutated);
            Assert.Contains("backup", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(res.AbortedBeforeExecutionCount >= 1);
        }

        [Fact]
        public async Task ExecuteGpuPlanAsync_ApplyReadbackVerify_DetectsMismatchAndRestoresCleanly()
        {
            var registryState = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"] = "Medium",
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority"] = "Normal"
            };

            GpuRegistryValueEngine.RegistryReadHookForTests = (_, subKey, valName) =>
                registryState.TryGetValue($@"{subKey}\{valName}", out var val) ? (true, val) : (true, null);
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                can.EndsWith(@"\SCHEDULING CATEGORY", StringComparison.OrdinalIgnoreCase)
                    ? registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"]?.ToString()
                    : (can.EndsWith(@"\SFIO PRIORITY", StringComparison.OrdinalIgnoreCase)
                        ? registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\SFIO Priority"]?.ToString()
                        : null);

            // Part A: Simulated write drop triggers real readback verification failure
            GpuRegistryValueEngine.RegistryWriteHookForTests = (_, _, _, _) => { /* simulate silently dropped write */ };
            var mismatchRes = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gpu.mmcss.scheduling_category" });

            Assert.False(mismatchRes.Success);
            Assert.Equal("FAILED", mismatchRes.Status);
            Assert.Equal(1, mismatchRes.FailedCount);
            Assert.Contains("Readback mismatch", mismatchRes.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Part B: Real write + readback verification + rollback
            GlobalAppliedStateManager.Instance.RecordRollback(CanSchedCat, "Medium");
            GlobalAppliedStateManager.Instance.RecordRollback(CanSfio, "Normal");
            GpuRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, _) =>
            {
                registryState[$@"{subKey}\{valName}"] = val;
            };

            var successRes = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "gpu.mmcss.scheduling_category",
                    "gpu.mmcss.sfio_priority"
                });

            Assert.True(successRes.Success, successRes.Error ?? successRes.Message);
            Assert.Equal("SUCCESS", successRes.Status);
            Assert.Equal(2, successRes.VerifiedCount);
            Assert.Equal("High", registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"]?.ToString());

            var (restoreOk, restoreMsg) = GpuRegistryValueEngine.Instance.RestoreById("gpu.mmcss.scheduling_category");
            Assert.True(restoreOk, restoreMsg);
            Assert.Equal("Medium", registryState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games\Scheduling Category"]?.ToString());
        }

        [Fact]
        public async Task NvidiaPowerMizerEnable_IsExcludedByHardProtectAndNeverExecutable()
        {
            GpuRegistryValueEngine.RegistryReadHookForTests = (_, _, _) => (true, null);
            bool mutated = false;
            GpuRegistryValueEngine.RegistryWriteHookForTests = (_, _, _, _) => { mutated = true; };

            var scan = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations(forceRescan: true);
            var pmScanItem = scan.FirstOrDefault(i => i.Id.Equals("gpu.nvidia.powermizer_enable", StringComparison.OrdinalIgnoreCase));
            if (pmScanItem != null)
            {
                Assert.False(pmScanItem.IsApplicable);
                Assert.Equal(RegistryValueStatus.NotApplicable, pmScanItem.Status);
                Assert.Equal(GpuOptimizationRisk.Unsupported, pmScanItem.Risk);
            }

            var plan = GpuRegistryValueEngine.Instance.EvaluateGpuOptimizationPlan("Normal", forceRescan: true);
            Assert.DoesNotContain(plan.Items, i =>
                i.Id.Equals("gpu.nvidia.powermizer_enable", StringComparison.OrdinalIgnoreCase) &&
                i.EligibilityState == EligibilityState.ELIGIBLE);

            var pmPlanItem = plan.ExcludedItems.FirstOrDefault(i =>
                i.Id.Equals("gpu.nvidia.powermizer_enable", StringComparison.OrdinalIgnoreCase));
            if (pmPlanItem != null)
            {
                Assert.Equal(EligibilityState.PROTECTED_BY_POLICY, pmPlanItem.EligibilityState);
            }

            var execRes = await GpuRegistryValueEngine.Instance.ExecuteGpuPlanAsync(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gpu.nvidia.powermizer_enable" });
            Assert.False(execRes.Success);
            Assert.False(mutated);
        }
    }
}
