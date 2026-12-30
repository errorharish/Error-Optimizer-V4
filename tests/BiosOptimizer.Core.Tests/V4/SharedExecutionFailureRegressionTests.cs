#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using Microsoft.Win32;
using Xunit;
using LegacyUniversalEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class SharedExecutionFailureRegressionTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly Func<string, string?>? _prevLiveHook;
        private readonly Func<string, string, string, (bool Handled, object? Value, string ErrorCode)>? _prevRegRead;
        private readonly Func<string, string, string, object?, RegistryValueKind, (bool Handled, bool Success, string ErrorCode, string ErrorDetail)>? _prevRegWrite;
        private readonly Func<RegistryKey, string, string, (bool Handled, object? Value)>? _prevGpuRead;
        private readonly Action<string, string, object?, RegistryValueKind>? _prevGpuWrite;

        public SharedExecutionFailureRegressionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_shared_fix_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _prevLiveHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            _prevRegRead = RegistryTweakEngine.RegistryReadHookForTests;
            _prevRegWrite = RegistryTweakEngine.RegistryWriteHookForTests;
            _prevGpuRead = GpuRegistryValueEngine.RegistryReadHookForTests;
            _prevGpuWrite = GpuRegistryValueEngine.RegistryWriteHookForTests;
        }

        public void Dispose()
        {
            GlobalAppliedStateManager.LiveValueOverrideHook = _prevLiveHook;
            RegistryTweakEngine.RegistryReadHookForTests = _prevRegRead;
            RegistryTweakEngine.RegistryWriteHookForTests = _prevRegWrite;
            GpuRegistryValueEngine.RegistryReadHookForTests = _prevGpuRead;
            GpuRegistryValueEngine.RegistryWriteHookForTests = _prevGpuWrite;
            SystemPerformanceOptimizer.ResetTestHooks();
            ApexCatalogBuilder.RegistryReadHookForTests = null;
            ApexOptimizationExecutor.RegistryWriteHookForTests = null;
            RemoveAppxPackageHandler.GameDvrReadHookForTests = null;
            RemoveAppxPackageHandler.GameDvrWriteHookForTests = null;
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        private sealed class StubPackageManager : IPackageManager
        {
            public List<InstalledPackage> GetInstalledPackages() => new();
            public InstalledPackage? GetPackage(string name) => null;
            public InstalledPackage? GetPackage(string name, bool activeUserOnly) => null;
            public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };
            public bool RemovePackage(string fullName, bool allUsers) => false;
            public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers) => new(false, false, "Stub", "0x0", "Stub");
            public bool RestorePackage(string familyName) => false;
        }

        private static LegacyUniversalEligibilityEngine CreateUniversalEngine(IBackupManager? backupOverride = null) =>
            new(
                new ProfileRepository(AppContext.BaseDirectory),
                null!,
                null!,
                backupOverride ?? BackupManager.Instance,
                new StubPackageManager(),
                null!);

        [Fact]
        public async Task RegistryIntelligence_ExecutePlanAsync_DoesNotDeadlockOnTargetCoordinatorAndVerifiesReadback()
        {
            var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo"] = 2,
                [@"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings\AutoDetect"] = 1
            };

            int writeCount = 0;
            RegistryTweakEngine.RegistryReadHookForTests = (root, subKey, valName) =>
            {
                string key = $@"{root}\{subKey}\{valName}";
                return store.TryGetValue(key, out var val)
                    ? (true, val, "0x00000000")
                    : (false, null, string.Empty);
            };
            RegistryTweakEngine.RegistryWriteHookForTests = (root, subKey, valName, val, _) =>
            {
                writeCount++;
                store[$@"{root}\{subKey}\{valName}"] = val;
                return (true, true, "0x00000000", "Hooked write");
            };
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
            {
                if (can.Equals(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\EXPLORER\ADVANCED\LAUNCHTO", StringComparison.OrdinalIgnoreCase))
                    return store[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo"]?.ToString();
                if (can.Equals(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\INTERNET SETTINGS\AUTODETECT", StringComparison.OrdinalIgnoreCase))
                    return store[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings\AutoDetect"]?.ToString();
                return null;
            };

            var uEngine = CreateUniversalEngine();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "tweak.explorer.launch_to_this_pc",
                "tweak.network.disable_wpad_proxy_autodetect"
            };

            try
            {
                // 1. Dry-run must NOT mutate registry or call write hook
                var dryRes = await uEngine.ExecutePlanAsync("RegistryIntelligence", ids, dryRun: true);
                Assert.True(dryRes.Success, dryRes.Error ?? dryRes.Message);
                Assert.Equal(0, writeCount);
                Assert.Equal(2, Convert.ToInt32(store[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo"]));

                // 2. Real execute via ExecutePlanAsync must succeed with 0 failures and no TargetExecutionCoordinator self-deadlock
                var sw = Stopwatch.StartNew();
                var execRes = await uEngine.ExecutePlanAsync("RegistryIntelligence", ids, dryRun: false);
                sw.Stop();

                Assert.True(execRes.Success, execRes.Error ?? execRes.Message);
                // Note: 2 deadlocked items would spend >= 10s (5s per item) and fail with "Concurrent execution lock timeout."
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"Unexpectedly slow execution ({sw.Elapsed}); possible lock contention.");
                Assert.Equal(2, execRes.VerifiedCount);
                Assert.Equal(0, execRes.FailedCount);
                Assert.Equal(2, writeCount);
                Assert.False(string.IsNullOrWhiteSpace(execRes.TransactionId));
                Assert.DoesNotContain(execRes.Operations, o => (o.Reason ?? string.Empty).Contains("lock timeout", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(1, Convert.ToInt32(store[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo"]));
                Assert.Equal(0, Convert.ToInt32(store[@"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings\AutoDetect"]));

                // 3. Repeated scan classifies applied targets cleanly as ALREADY_OPTIMIZED
                var postPlan = uEngine.EvaluateRegistryIntelligence();
                Assert.Contains(postPlan.ExcludedItems, x => x.Id == "tweak.explorer.launch_to_this_pc" && x.EligibilityState == EligibilityState.ALREADY_OPTIMIZED);
                Assert.Contains(postPlan.ExcludedItems, x => x.Id == "tweak.network.disable_wpad_proxy_autodetect" && x.EligibilityState == EligibilityState.ALREADY_OPTIMIZED);
            }
            finally
            {
                GlobalAppliedStateManager.Instance.RecordRollback(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\EXPLORER\ADVANCED\LAUNCHTO", "2");
                GlobalAppliedStateManager.Instance.RecordRollback(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\INTERNET SETTINGS\AUTODETECT", "1");
            }
        }

        [Fact]
        public async Task RegistryTweakEngine_ExplicitMixedSelectionWithInapplicableAndBlocked_PreservesValidOrFailsClosedWithoutFalseBlock()
        {
            var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo"] = 2
            };
            RegistryTweakEngine.RegistryReadHookForTests = (root, subKey, valName) =>
                store.TryGetValue($@"{root}\{subKey}\{valName}", out var val) ? (true, val, "0x00000000") : (false, null, string.Empty);
            RegistryTweakEngine.RegistryWriteHookForTests = (root, subKey, valName, val, _) =>
            {
                store[$@"{root}\{subKey}\{valName}"] = val;
                return (true, true, "0x00000000", "Hooked");
            };

            var engine = new RegistryTweakEngine(BackupManager.Instance);
            try
            {
                // Including an already-optimal/valid item must never trigger false PREFLIGHT_BLOCKED
                var res = await engine.ExecuteRegistryTweaksAsync(
                    new List<string> { "tweak.explorer.launch_to_this_pc", "tweak.network.disable_wpad_proxy_autodetect" },
                    acquireCoordinatorLocks: true,
                    dryRun: true);
                Assert.NotEqual("PREFLIGHT_BLOCKED", res.Status);
                Assert.NotEmpty(res.Operations);

                // SafetyKernel/HardProtect target must never mutate (either blocked at preflight or skipped as ineligible/protected)
                var blockedRes = await engine.ExecuteRegistryTweaksAsync(
                    new List<string> { "tweak.storage.nvme_storport_idle" },
                    acquireCoordinatorLocks: true,
                    dryRun: true);
                Assert.False(blockedRes.Success);
                Assert.True(blockedRes.Status is "PREFLIGHT_BLOCKED" or "NO_ELIGIBLE_OPERATIONS", $"Unexpected status '{blockedRes.Status}'.");
                Assert.Equal(0, blockedRes.AppliedCount);

                // Applicable HardProtect target must always be blocked at preflight
                var safetyGate = EnginePreflightValidator.Evaluate("RegistryIntelligence", new[]
                {
                    new PreflightCandidateRequest
                    {
                        CandidateId = "tweak.storage.nvme_storport_idle",
                        DisplayName = "Minimize NVMe StorPort Idle Wake Latency",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device\IdlePowerMode",
                        ProposedValue = "0",
                        IsSelected = true,
                        IsApplicable = true,
                        RequiresAdmin = true,
                        HasExecutionHandler = true
                    }
                }, callerIsElevated: true, enforceOwnership: true);
                Assert.False(safetyGate.CanRun);
                Assert.Equal(PreflightRunState.Blocked, safetyGate.RunState);
            }
            finally
            {
                GlobalAppliedStateManager.Instance.RecordRollback(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\EXPLORER\ADVANCED\LAUNCHTO", "2");
            }
        }

        [Fact]
        public async Task AllSevenRebuiltEngines_SharedExecutionAndPreflightContracts_SucceedWithoutDeadlockOrStubFailure()
        {
            var uEngine = CreateUniversalEngine();

            // 1. Input Optimizer (via UniversalEligibilityEngine dryRun must not return dead TierEngine stub error)
            var inputPlan = uEngine.EvaluateInputOptimizer();
            Assert.Equal("InputLatency", inputPlan.ModuleId);
            if (inputPlan.Items.Count > 0)
            {
                var inputDry = await uEngine.ExecutePlanAsync("InputLatency", new HashSet<string> { inputPlan.Items[0].Id }, dryRun: true);
                Assert.True(inputDry.Success, inputDry.Error ?? inputDry.Message);
                Assert.DoesNotContain("No execution handler reached target", inputDry.Operations.Select(o => o.Reason));
            }

            // 2. Registry Intelligence (already tested above; verify scan + empty/selected consistency)
            var regPlan = uEngine.EvaluateRegistryIntelligence();
            Assert.Equal("RegistryIntelligence", regPlan.ModuleId);
            Assert.NotEmpty(regPlan.Items.Concat(regPlan.ExcludedItems));

            // 3. GPU Values Optimization
            var gpuEngine = GpuRegistryValueEngine.Instance;
            var gpuItems = gpuEngine.ScanAllGpuOptimizations("Gaming", forceRescan: true);
            Assert.NotEmpty(gpuItems);
            var nonDiagGpu = gpuItems.FirstOrDefault(g => g.IsApplicable && g.Category != GpuRegistryCategory.Diagnostic);
            if (nonDiagGpu != null)
            {
                GpuRegistryValueEngine.RegistryWriteHookForTests = (_, _, _, _) => { };
                // Reusing ApplyOptimizationCore(acquireLock: false) avoids lock contention when caller holds lease
                string canGpu = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{nonDiagGpu.RegistryPath}\{nonDiagGpu.ValueName}");
                using var outerLease = TargetExecutionCoordinator.Instance.TryAcquire(canGpu, TimeSpan.FromSeconds(1));
                Assert.NotNull(outerLease);
                var (gpuOk, _) = gpuEngine.ApplyOptimizationCore(nonDiagGpu, acquireLock: false);
                Assert.True(gpuOk || nonDiagGpu.Status == RegistryValueStatus.AlreadyConfigured);
                GlobalAppliedStateManager.Instance.RecordRollback(canGpu, nonDiagGpu.CurrentValueDisplay);
            }

            // 4. Core Optimization
            var corePlanner = new MaximumPerformancePlanner();
            var corePlan = await corePlanner.GeneratePlanAsync(1, "Gaming");
            Assert.NotEmpty(corePlan.Candidates);
            Assert.True(new SystemPerformanceOptimizer(new V4RollbackEngine(_tempDir)).ApplySingleCandidate("TUNE_SVCHOST_SPLIT_THRESHOLD", "TEST") == false);

            // 5. Debloater (shared GameDVR handler + non-locking overload + UnifiedDebloatService catalog)
            RemoveAppxPackageHandler.GameDvrReadHookForTests = (_, _, _) => (true, 1);
            RemoveAppxPackageHandler.GameDvrWriteHookForTests = (_, _, _, _, _) => { };
            string dvrTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR\AllowGameDVR");
            using (var dvrLease = TargetExecutionCoordinator.Instance.TryAcquire(dvrTarget, TimeSpan.FromSeconds(1)))
            {
                Assert.NotNull(dvrLease);
                var (dvrOk, _, dvrErr) = RemoveAppxPackageHandler.DisableGameDvrRegistryWithBackup(acquireCoordinatorLock: false);
                Assert.True(dvrOk, dvrErr);
            }

            // 6. BIOS Safe (SetPowerSetting handler + dryRun via UniversalEligibilityEngine)
            var biosPlan = uEngine.EvaluateTierProfile("BiosSafe");
            Assert.Equal("BiosSafe", biosPlan.ModuleId);
            if (biosPlan.Items.Count > 0)
            {
                var biosDry = await uEngine.ExecutePlanAsync("BiosSafe", new HashSet<string> { biosPlan.Items[0].Id }, dryRun: true);
                Assert.True(biosDry.Success, biosDry.Error ?? biosDry.Message);
                Assert.DoesNotContain("No execution handler reached target", biosDry.Operations.Select(o => o.Reason));
            }

            // 7. Apex Optimization (isolated in-memory hooks)
            var apexState = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Multimedia\Audio\UserDuckingPreference"] = 0
            };
            ApexCatalogBuilder.RegistryReadHookForTests = (_, subKey, valName) =>
                apexState.TryGetValue($@"{subKey}\{valName}", out var v) ? (true, v) : (true, null);
            ApexOptimizationExecutor.RegistryWriteHookForTests = (tgt, _, val, _) =>
            {
                int idx = tgt.IndexOf('\\');
                apexState[idx >= 0 ? tgt[(idx + 1)..] : tgt] = val;
                return (true, "Simulated");
            };
            var apexRes = await ApexOptimizationExecutor.Instance.ExecuteAsync(new ApexExecutionOptions
            {
                WorkloadFocus = "Gaming",
                IsCustomSelection = true,
                SelectedCandidateIds = new List<string> { "apex.audio.communications_ducking_off" }
            });
            Assert.True(apexRes.Success, apexRes.ErrorMessage);
            GlobalAppliedStateManager.Instance.RecordRollback(
                GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKCU\Software\Microsoft\Multimedia\Audio\UserDuckingPreference"), "0");
        }
    }
}
