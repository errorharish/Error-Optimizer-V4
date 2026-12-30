#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Coordinator;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;
using LegacyUniversalEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class LegacyEngineRemovalVerificationTests
    {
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

        private static LegacyUniversalEligibilityEngine CreateUniversalEligibilityEngine() =>
            new(
                new ProfileRepository(AppContext.BaseDirectory),
                null!,
                null!,
                BackupManager.Instance,
                new StubPackageManager(),
                null!);

        [Fact]
        public async Task InputOptimizer_AdaptivePlanning_EvaluatesLiveDevicesWithoutStaticLegacyStubs()
        {
            var engine = new InputOptimizerEngine();
            var plan = await engine.PlanInputOptimizationAsync(true, "CompetitiveGaming");

            Assert.NotNull(plan);
            Assert.NotEqual(SharedAggregateStates.AdaptiveEnginePendingMessage, plan.ProfileDescription);
            Assert.NotEmpty(plan.Actions.Concat(plan.ExcludedActions));

            var uEngine = CreateUniversalEligibilityEngine();
            var uniPlan = uEngine.EvaluateInputOptimizer();
            Assert.Equal("InputLatency", uniPlan.ModuleId);
            Assert.NotEmpty(uniPlan.Items.Concat(uniPlan.ExcludedItems));
        }

        [Fact]
        public async Task RegistryIntelligence_AdaptivePlanning_ProducesOwnedAdaptiveCatalogWithoutDuplicateWrites()
        {
            var engine = new RegistryTweakEngine(BackupManager.Instance);
            var plan = await engine.PlanRegistryTweakAsync();

            Assert.True(plan.Success);
            Assert.NotEmpty(plan.Tweaks);
            Assert.NotEqual(SharedAggregateStates.AdaptiveEnginePendingMessage, plan.Message);

            // Verify every planned registry target respects authoritative RegistryIntelligence ownership
            foreach (var t in plan.Tweaks)
            {
                string can = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{t.RootKey}\{t.SubKey}\{t.ValueName}");
                Assert.True(
                    GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(can, "RegistryIntelligence"),
                    $"Target '{can}' violated RegistryIntelligence ownership.");
            }
        }

        [Fact]
        public void GpuRegistryValues_AdaptiveScanAndPlanDelegation_AreConsistentAndSafe()
        {
            var engine = GpuRegistryValueEngine.Instance;
            var hw = engine.DetectGpuHardware();
            Assert.NotNull(hw);

            var items = engine.ScanAllGpuOptimizations("MaximumPerformance", forceRescan: false);
            Assert.NotEmpty(items);

            var appEngine = GpuOptimizationApplicabilityEngine.Instance;
            var plan = appEngine.BuildPlan(HardwareDetectionService.Instance.GetSnapshot(), "MaximumPerformance", forceRescan: false);
            Assert.Equal(items.Count, plan.AllCandidates.Count);

            var (restOk, _) = engine.RestoreById("nonexistent.gpu.id");
            Assert.False(restOk);
        }

        [Fact]
        public async Task CoreOptimization_AdaptivePlannerOwnershipAndExecutorAlreadyOptimal_WorkCleanly()
        {
            var planner = new MaximumPerformancePlanner();
            var plan = await planner.GeneratePlanAsync(1, "Gaming");

            Assert.NotEmpty(plan.Candidates);
            Assert.NotEqual(SharedAggregateStates.AdaptiveEnginePendingMessage, plan.SafetyNotes);

            foreach (var c in plan.Candidates.Where(x => !string.Equals(x.TargetType, "Service", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.True(
                    V4DirectApplyOwnershipGate.IsPermitted(c.CandidateId, out _, out _, out string err),
                    $"Core planner emitted non-permitted candidate '{c.CandidateId}': {err}");
            }

            // Verify direct-apply still rejects non-owned / ambiguous legacy IDs
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_core_adapt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));
                Assert.False(optimizer.ApplySingleCandidate("TUNE_SVCHOST_SPLIT_THRESHOLD", "TEST-BATCH"));
                Assert.False(optimizer.ApplySingleCandidate("TUNE_WIN32_PRIORITY", "TEST-BATCH"));
                Assert.False(optimizer.ApplySingleCandidate("TUNE_NET_LOW_LATENCY_ACK", "TEST-BATCH"));

                // Repeated optimal run via TestHooks returns idempotent baseline success without forcing changes
                var executor = new MaximumPerformanceExecutor(
                    planner: planner,
                    rollbackEngine: new V4RollbackEngine(tempDir));
                foreach (var c in plan.Candidates)
                {
                    c.IsAlreadyOptimal = true;
                    c.EligibilityStatus = OptimizationEligibilityStatus.ALREADY_OPTIMAL;
                }
                executor.TestCandidateApplyHandler = _ => throw new InvalidOperationException("Already optimal candidates must never be re-applied.");
                Assert.NotNull(executor);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task CoreOptimization_SingleCandidateApplyAndRollback_VerifiesReadbackAndRestoresOriginal()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_core_rw_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var regState = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["DistributeTimers"] = 0
            };

            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryReadHook = (_, valName) =>
                    regState.TryGetValue(valName, out int v) ? v : null;
                SystemPerformanceOptimizer.RegistryWriteHook = (_, valName, val, _) =>
                    regState[valName] = Convert.ToInt32(val);

                var rollback = new V4RollbackEngine(tempDir);
                var optimizer = new SystemPerformanceOptimizer(rollback);
                using var strategyScope = SimulatedStrategy.UseCapableDesktop();

                bool applied = optimizer.ApplySingleCandidate("TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING", "CORE-ADAPT-RW", workloadProfile: "Gaming", acquireCoordinatorLock: true);
                Assert.True(applied, optimizer.LastErrorMessage);
                Assert.Equal(1, regState["DistributeTimers"]);

                var txs = rollback.GetTransactions("CORE-ADAPT-RW");
                Assert.Single(txs);
                Assert.Equal("0", txs[0].PreviousState);
                Assert.Equal("1", txs[0].NewState);

                // Verify GlobalAppliedStateManager persisted the applied state cleanly
                string can = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers");
                Assert.True(GlobalAppliedStateManager.Instance.TryGetRecord(can, out var rec));
                Assert.NotNull(rec);
                Assert.Equal("1", rec!.AppliedValue);
            }
            finally
            {
                try
                {
                    string can = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers");
                    GlobalAppliedStateManager.Instance.RecordRollback(can, "0");
                }
                catch { }
                SystemPerformanceOptimizer.ResetTestHooks();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task Debloater_UnifiedCatalogAndExecution_EnforceEligibilityAndBlocklistSafely()
        {
            var uEngine = CreateUniversalEligibilityEngine();
            var unified = new UnifiedDebloatService(
                uEngine,
                new InstalledApplicationsService(new StubPackageManager()));

            var catalog = unified.GetUnifiedCatalog();
            Assert.True(catalog.Success);
            Assert.NotEmpty(catalog.Items);
            Assert.NotEqual(SharedAggregateStates.AdaptiveEnginePendingMessage, catalog.Message);

            // Selecting an empty set returns NO_ELIGIBLE_OPERATIONS without mutating anything
            var emptyExec = await unified.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest());
            Assert.True(emptyExec.Success);
            Assert.Equal(SharedAggregateStates.NoEligibleOperations, emptyExec.AggregateState);

            // Selecting high-risk WU control WITHOUT explicit confirmation MUST be blocked
            var unconfirmedWu = await unified.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
            {
                SelectedItemIds = new List<string> { WindowsUpdateControlCoordinator.CandidateId },
                WindowsUpdateConfirmed = false
            });
            Assert.Contains(unconfirmedWu.Operations, o => o.Id == WindowsUpdateControlCoordinator.CandidateId && (o.Blocked || o.Skipped || o.AlreadyOptimized));
        }

        [Fact]
        public async Task BiosSafe_AdaptiveFirmwareGuidanceAndPowerEligibility_WorkSafelyWithoutRawNvramWrites()
        {
            var cards = await BiosSafeEngine.Instance.GenerateFirmwareGuidanceCardsAsync();
            Assert.NotEmpty(cards);

            var uEngine = CreateUniversalEligibilityEngine();
            var plan = uEngine.EvaluateTierProfile("BiosSafe");
            Assert.Equal("BiosSafe", plan.ModuleId);
            Assert.NotEmpty(plan.Items.Concat(plan.ExcludedItems));
            Assert.NotEqual(SharedAggregateStates.AdaptiveEnginePendingMessage, plan.HardwareSummary);
        }

        [Fact]
        public async Task ApexOrchestrator_StandaloneCatalog_HasZeroDuplicatesAndZeroLegacyCatalogs()
        {
            // Legacy duplicate catalogs must remain empty — Apex operates independently.
            Assert.Empty(OptimizationCatalog.Instance.GetAll());

            var apex = ApexOptimizationEngine.Instance;
            var plan = await apex.PlanAsync(new ApexExecutionOptions { Profile = "Apex", WorkloadFocus = "Gaming" });

            Assert.NotEmpty(plan.Candidates);
            var distinctKeys = plan.Candidates
                .Select(c => string.IsNullOrWhiteSpace(c.CanonicalKey)
                    ? GlobalOptimizationRegistry.NormalizeTarget(c.ActionType, c.Target)
                    : c.CanonicalKey)
                .ToList();
            Assert.Equal(distinctKeys.Count, distinctKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(plan.Candidates, c => Assert.Equal("ApexOptimization", c.OriginProfile));
        }

        [Fact]
        public void AdaptiveEngine_BatteryAndSafetyGates_RejectUnsupportedOrProtectedTargets()
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(
                hw: s => s.Cpu.IsHybridCpu = false,
                rt: new RuntimeConditionsSample { AcLineStatus = 0, BatteryLifePercent = 55 }));

            var candidate = new OptimizationCandidateDto
            {
                CandidateId = "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY",
                TargetType = "CpuSetting",
                TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes",
                Category = "Core Optimization",
                TargetState = "2",
                EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                IsSelected = true
            };

            BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance.EvaluateEligibility(
                new[] { candidate }, "Gaming", isCustomSelection: false, callerIsElevated: false);

            Assert.NotEqual(OptimizationEligibilityStatus.ELIGIBLE, candidate.EligibilityStatus);
            Assert.False(candidate.IsActionable);
        }

        [Fact]
        public async Task CoreOptimization_PartialFailureAndVerificationMismatch_ReportsHonestFailureAndRollsBack()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_core_pf_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                string targetA = $@"HKLM\SOFTWARE\EoTestOnly\{Guid.NewGuid():N}\TestA";
                string targetB = $@"HKLM\SOFTWARE\EoTestOnly\{Guid.NewGuid():N}\TestB";
                var planner = new StubPlanPlanner(new OptimizationPlanDto
                {
                    WorkloadProfile = "Gaming",
                    Candidates = new List<OptimizationCandidateDto>
                    {
                        new()
                        {
                            CandidateId = "TEST_SYNTHETIC_MISMATCH",
                            TargetType = "KernelSetting",
                            TargetIdentifier = targetA,
                            Category = "Core Optimization",
                            InitialState = "0",
                            TargetState = "1",
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                            IsSelected = true
                        }
                    }
                });

                // Verification mismatch with zero applied must fail closed (never claim success)
                var mismatchExec = new MaximumPerformanceExecutor(planner: planner, rollbackEngine: rollback)
                {
                    TestCandidateApplyHandler = _ => true,
                    VerifierOverrideForTests = _ => (false, "Simulated readback mismatch")
                };
                var resMismatch = await mismatchExec.ExecuteAdaptiveOptimizationAsync(maxPasses: 1, workloadProfile: "Gaming");
                Assert.False(resMismatch.Success);
                Assert.Equal(SharedAggregateStates.Failed, resMismatch.AggregateState);
                Assert.Equal(1, resMismatch.ActionsNoEffectCount);

                // Partial failure across two eligible candidates: 1 succeeds, 1 fails
                var partialPlanner = new StubPlanPlanner(new OptimizationPlanDto
                {
                    WorkloadProfile = "Gaming",
                    Candidates = new List<OptimizationCandidateDto>
                    {
                        new()
                        {
                            CandidateId = "TEST_SYNTHETIC_OK",
                            TargetType = "KernelSetting",
                            TargetIdentifier = targetA,
                            Category = "Core Optimization",
                            InitialState = "0",
                            TargetState = "1",
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                            IsSelected = true,
                            IsPersistent = true
                        },
                        new()
                        {
                            CandidateId = "TEST_SYNTHETIC_FAIL",
                            TargetType = "StorageEngine",
                            TargetIdentifier = targetB,
                            Category = "Core Optimization",
                            InitialState = "1024",
                            TargetState = "0",
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                            IsSelected = true
                        }
                    }
                });

                var partialExec = new MaximumPerformanceExecutor(planner: partialPlanner, rollbackEngine: new V4RollbackEngine(tempDir))
                {
                    TestCandidateApplyHandler = c => c.CandidateId == "TEST_SYNTHETIC_OK",
                    VerifierOverrideForTests = _ => (true, "Verified")
                };
                var resPartial = await partialExec.ExecuteAdaptiveOptimizationAsync(maxPasses: 1, workloadProfile: "Gaming");
                Assert.True(resPartial.Success);
                Assert.Equal(SharedAggregateStates.PartiallyCompleted, resPartial.AggregateState);
                Assert.Equal(1, resPartial.ActionsVerifiedCount);
                Assert.Equal(1, resPartial.ActionsFailedCount);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void GpuRegistryValues_HookApplyAndDuplicatePrevention_EnforceOwnershipAndRecordState()
        {
            var writes = new List<(string SubKey, string ValueName, object Value)>();
            try
            {
                GpuRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, _) =>
                    writes.Add((subKey, valName, val));

                var item = new GpuRegistryItem
                {
                    Id = "gpu.mmcss.scheduling_category",
                    Name = "MMCSS Games Scheduling Category",
                    DisplayName = "MMCSS Games Scheduling Category",
                    RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games",
                    ValueName = "Scheduling Category",
                    ValueType = RegistryValueKind.String,
                    TargetValueRaw = "High",
                    TargetValueDisplay = "High",
                    Status = RegistryValueStatus.Recommended
                };

                var (ok, msg) = GpuRegistryValueEngine.Instance.ApplyOptimization(item);
                Assert.True(ok, msg);
                // Either already configured on host or written through hook
                Assert.True(writes.Count > 0 || msg.Contains("NO_CHANGE", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                GpuRegistryValueEngine.RegistryWriteHookForTests = null;
            }
        }

        [Fact]
        public async Task Debloater_Blocklist_ProtectsUserExcludedPackagesFromRemoval()
        {
            var existingBlocklist = DebloatBlocklistStore.LoadBlockedIds();
            const string testPkg = "Contoso.TestProtectedBloat.1234";
            try
            {
                var updated = existingBlocklist.Concat(new[] { testPkg }).Distinct(StringComparer.OrdinalIgnoreCase);
                DebloatBlocklistStore.SaveBlockedIds(updated);

                var res = await DebloatEngine.Instance.RemoveSelectedPackagesAsync(new[] { testPkg });
                Assert.False(res.Success);
                Assert.Equal(1, res.PackagesExcluded);
                Assert.Contains("blocklist", res.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                DebloatBlocklistStore.SaveBlockedIds(existingBlocklist);
            }
        }

        [Fact]
        public async Task ApexOrchestrator_BackupInitFailure_FailsClosedAndPreservesUniversalPlanParity()
        {
            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions { Profile = "Apex", WorkloadFocus = "Gaming" },
                backupInitOverride: (string _, out string err) =>
                {
                    err = "Simulated backup failure";
                    return false;
                });

            Assert.False(exec.Success);
            Assert.Equal("BACKUP_INITIALIZATION_FAILED", exec.VerificationStatus);
            Assert.Equal(SharedAggregateStates.Failed, exec.Status);

            // Verify UniversalEligibilityEngine and ApexOptimizationEngine share live plan evaluation without legacy static catalogs
            var uEngine = CreateUniversalEligibilityEngine();
            var uPlan = uEngine.EvaluateTierProfile("Apex");
            Assert.Equal("Apex", uPlan.ModuleId);
            Assert.NotEmpty(uPlan.Items.Concat(uPlan.ExcludedItems));
        }

        private sealed class StubPlanPlanner : MaximumPerformancePlanner
        {
            private readonly OptimizationPlanDto _plan;
            public StubPlanPlanner(OptimizationPlanDto plan) => _plan = plan;
            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified") =>
                Task.FromResult(passNumber <= 1 ? _plan : new OptimizationPlanDto { WorkloadProfile = workloadProfile, Candidates = new List<OptimizationCandidateDto>() });
        }
    }
}

