#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Implementations.Storage;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using CoreUniversalEligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests
{
    public sealed class GlobalEligibilityEnforcementTests
    {
        private sealed class FakeProfileRepo : IProfileRepository
        {
            private readonly Dictionary<string, ProfileDef> _profiles;
            public FakeProfileRepo(Dictionary<string, ProfileDef> profiles) => _profiles = new(profiles, StringComparer.OrdinalIgnoreCase);
            public ProfileDef? LoadProfile(string tierId) => _profiles.TryGetValue(tierId, out var p) ? p : null;
            public ProfileDef? LoadResolvedProfile(string tierId) => LoadProfile(tierId);
            public bool ValidateProfile(ProfileDef profile) => profile != null;
        }

        private sealed class FakeRegistry : IActionRegistry
        {
            private readonly Dictionary<string, IActionHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
            public void RegisterHandler(IActionHandler h) => _handlers[h.ActionName] = h;
            public IActionHandler? GetHandler(string actionName) => _handlers.TryGetValue(actionName, out var h) ? h : null;
        }

        private sealed class FakeHandler : IActionHandler
        {
            public string ActionName => "FakeRegAction";
            public Dictionary<string, string> State { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> UnsupportedTargets { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> AppliedTargets { get; } = new();

            public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context) =>
                UnsupportedTargets.Contains(entry.Target) ? TargetState.NotApplicable : TargetState.Ready;

            public string GetCurrentValueDisplay(OptimizationEntry entry) =>
                State.TryGetValue(entry.Target, out var v) ? v : "0";

            public OptimizationResult Apply(OptimizationEntry entry)
            {
                AppliedTargets.Add(entry.Target);
                State[entry.Target] = entry.Value?.ToString() ?? string.Empty;
                return new OptimizationResult { Status = ResultStatus.Success, ItemId = entry.Id, ActionName = entry.Action, DisplayName = entry.DisplayName };
            }
        }

        private static ApexHardwareProfileDto BuildHw(bool win11 = true, bool x3d = false) => new()
        {
            CpuName = x3d ? "AMD Ryzen 7 7800X3D" : "Intel Core i7-13700K",
            PhysicalCores = 8,
            LogicalProcessors = 16,
            IsHybridCpu = !x3d,
            IsDualCcdAmd3DVcache = false,
            GpuName = "NVIDIA GeForce RTX 4070",
            VramGb = 12,
            IsDiscreteGpu = true,
            SupportsHags = true,
            TotalRamGb = 32,
            AvailableRamGb = 20,
            HasNvmeStorage = true,
            IsOnAcPower = true,
            OsName = win11 ? "Windows 11 Pro" : "Windows 10 Pro",
            IsWindows11 = win11,
            IsAdministrator = true
        };

        private static OptimizationEntry MakeEntry(string id, string target, string value, string action = "FakeRegAction", List<string>? os = null) => new()
        {
            Id = id,
            DisplayName = id,
            Description = id,
            Category = "CPU Scheduling",
            Action = action,
            Target = target,
            Value = value,
            Risk = "Safe",
            Os = os ?? new List<string> { "Windows 10", "Windows 11" }
        };

        [Fact]
        public async Task ApexEvaluatorAndExecutor_EnforceEligibilityLifecycle_AppliedDisappearsAndManualRevertReappears()
        {
            var handler = new FakeHandler();
            handler.State["HKCU\\EO\\Eligible"] = "0";
            handler.State["HKCU\\EO\\Optimal"] = "1";
            handler.State["HKCU\\EO\\Unsupported"] = "0";
            handler.UnsupportedTargets.Add("HKCU\\EO\\Unsupported");

            var repo = new FakeProfileRepo(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new()
                {
                    Id = "Normal",
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("item.eligible", "HKCU\\EO\\Eligible", "1"),
                        MakeEntry("item.optimal", "HKCU\\EO\\Optimal", "1"),
                        MakeEntry("item.unsupported", "HKCU\\EO\\Unsupported", "1"),
                        MakeEntry("item.os_only_10", "HKCU\\EO\\Win10Only", "1", os: new List<string> { "Windows 10" }),
                        MakeEntry("item.missing_handler", "HKCU\\EO\\Unknown", "1", action: "UnregisteredAction"),
                    }
                }
            });
            var reg = new FakeRegistry();
            reg.RegisterHandler(handler);
            var hw = BuildHw(win11: true);

            // 1. Fresh scan: ONLY item.eligible is eligible
            var evaluator = new ApexEligibilityEvaluator();
            var plan = await evaluator.GeneratePlanAsync(new ApexExecutionOptions(), repo, reg, hw);
            var eligibleIds = plan.Candidates.Where(c => c.IsEligible && !c.IsAlreadyOptimal && !c.IsProtected).Select(c => c.CandidateId).ToList();
            Assert.Equal(new[] { "item.eligible" }, eligibleIds);
            Assert.Equal(ApexEligibilityStates.AlreadyOptimized, plan.Candidates.Single(c => c.CandidateId == "item.optimal").EligibilityStatus);
            Assert.Equal(ApexEligibilityStates.Unsupported, plan.Candidates.Single(c => c.CandidateId == "item.os_only_10").EligibilityStatus);
            Assert.Equal(ApexEligibilityStates.Unsupported, plan.Candidates.Single(c => c.CandidateId == "item.missing_handler").EligibilityStatus);

            // 2. Stale bulk selection submitting ALL items -> executes ONLY item.eligible
            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions
                {
                    IsCustomSelection = true,
                    SelectedCandidateIds = new List<string> { "item.eligible", "item.optimal", "item.unsupported", "item.os_only_10", "item.missing_handler" },
                    FailIfBackupUnavailable = false
                },
                CancellationToken.None,
                repoOverride: repo,
                registryOverride: reg,
                hardwareOverride: hw,
                backupInitOverride: (string _, out string err) => { err = string.Empty; return true; });

            Assert.Single(handler.AppliedTargets);
            Assert.Equal("HKCU\\EO\\Eligible", handler.AppliedTargets[0]);
            Assert.Equal(1, exec.ActionsAlreadyOptimal);

            // 3. Re-scan after apply: item.eligible transitioned to AlreadyOptimized
            var postPlan = await evaluator.GeneratePlanAsync(new ApexExecutionOptions(), repo, reg, hw);
            Assert.Empty(postPlan.Candidates.Where(c => c.IsEligible));
            Assert.Equal(ApexEligibilityStates.AlreadyOptimized, postPlan.Candidates.Single(c => c.CandidateId == "item.eligible").EligibilityStatus);

            // 4. Simulate manual reversion -> becomes Eligible again on fresh scan
            handler.State["HKCU\\EO\\Eligible"] = "0";
            var revertedPlan = await evaluator.GeneratePlanAsync(new ApexExecutionOptions(), repo, reg, hw);
            Assert.Equal(new[] { "item.eligible" }, revertedPlan.Candidates.Where(c => c.IsEligible).Select(c => c.CandidateId).ToList());
        }

        [Fact]
        public void CoreEligibilityEngine_RejectsProtectedBatteryHardwareIncompatible()
        {
            var engine = new CoreUniversalEligibilityEngine();
            var hw = new HardwareSnapshot
            {
                Cpu = new CpuHardwareSnapshot { Name = "Intel Core i5-10400", IsHybridCpu = false, IsDualCcdAmd3DVcache = false }
            };
            hw.PrimaryGpu.Name = "Basic";
            hw.PrimaryGpu.SupportsHags = false;
            hw.PrimaryGpu.VramGb = 4.0;
            var mem = new MemoryPressureDiagnosticsDto { IsActiveWorkloadProtected = false, PhysicalLoadPercent = 30, CommitHeadroomGb = 12, Severity = MemoryPressureSeverity.OptimalBaseline };

            var batteryPower = new OptimizationCandidateDto { CandidateId = "TUNE_POWER_PLAN_ULTIMATE", TargetType = "PowerPlan", TargetIdentifier = "Ultimate", Category = "Power", Classification = "Core" };
            var hybridCpu = new OptimizationCandidateDto { CandidateId = "TUNE_CPU_INTEL_THREAD_DIRECTOR", TargetType = "Registry", TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power", Category = "CPU", Classification = "Core" };
            var protectedCand = new OptimizationCandidateDto { CandidateId = "PROTECTED_SVC", IsProtectedFromOptimization = true, TargetType = "Service", TargetIdentifier = "WinDefend", Category = "Services" };
            var standby = new OptimizationCandidateDto { CandidateId = "TUNE_STANDBY_CACHE_PURGE", TargetType = "Memory", TargetIdentifier = "StandbyList", Category = "Memory" };

            var map = new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase)
            {
                [batteryPower.CandidateId] = batteryPower,
                [hybridCpu.CandidateId] = hybridCpu,
                [protectedCand.CandidateId] = protectedCand,
                [standby.CandidateId] = standby
            };

            engine.EvaluateCandidate(batteryPower, hw, mem, isAcPower: false, "Gaming", map, false);
            engine.EvaluateCandidate(hybridCpu, hw, mem, isAcPower: true, "Gaming", map, false);
            engine.EvaluateCandidate(protectedCand, hw, mem, isAcPower: true, "Gaming", map, false);
            engine.EvaluateCandidate(standby, hw, mem, isAcPower: true, "Gaming", map, false);

            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, batteryPower.EligibilityStatus);
            Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, hybridCpu.EligibilityStatus);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, protectedCand.EligibilityStatus);
            Assert.Equal(OptimizationEligibilityStatus.ALREADY_OPTIMAL, standby.EligibilityStatus);
            Assert.False(batteryPower.IsActionable);
            Assert.False(hybridCpu.IsActionable);
            Assert.False(protectedCand.IsActionable);
            Assert.False(standby.IsActionable);
        }

        [Fact]
        public async Task OneClickEngine_ExecutePlan_RefusesNonRecommendedEvenWhenSelected()
        {
            var plan = new OneClickPlan
            {
                Actions = new List<OneClickActionItem>
                {
                    new() { Id = "done-1", Title = "Already Done", Status = OneClickActionStatus.AlreadyCompleted, IsSelected = true },
                    new() { Id = "na-1", Title = "Unsupported", Status = OneClickActionStatus.NotApplicable, IsSelected = true },
                    new() { Id = "admin-1", Title = "Needs Elevation", Status = OneClickActionStatus.RequiresAdmin, IsSelected = true }
                }
            };

            var res = await new OneClickOptimizationEngine().ExecutePlanAsync(plan, progress: null, CancellationToken.None);
            Assert.Equal(0, res.AppliedCount);
            Assert.Equal(0, res.VerifiedCount);
            Assert.Equal(1, res.AlreadyOptimizedCount);
            Assert.Equal(3, res.SkippedCount);
        }

        [Fact]
        public async Task GpuRamAndNetworkEngines_FailClosedOnIneligibleDiagnosticOrOptimalInputs()
        {
            var gpuEngine = GpuRegistryValueEngine.Instance;

            var diag = new GpuRegistryItem { Id = "gpu.diag", Risk = GpuOptimizationRisk.DiagnosticOnly, Category = GpuRegistryCategory.Diagnostic, Status = RegistryValueStatus.Recommended };
            var (diagOk, diagMsg) = gpuEngine.ApplyOptimization(diag);
            Assert.False(diagOk);
            Assert.Contains("Diagnostic", diagMsg, StringComparison.OrdinalIgnoreCase);

            var unsup = new GpuRegistryItem { Id = "gpu.unsup", Risk = GpuOptimizationRisk.Unsupported, Status = RegistryValueStatus.NotApplicable };
            var (unsupOk, _) = gpuEngine.ApplyOptimization(unsup);
            Assert.False(unsupOk);

            var already = new GpuRegistryItem { Id = "gpu.already", Risk = GpuOptimizationRisk.LowRisk, Category = GpuRegistryCategory.Universal, Status = RegistryValueStatus.AlreadyConfigured };
            var (alreadyOk, alreadyMsg) = gpuEngine.ApplyOptimization(already);
            Assert.True(alreadyOk);
            Assert.Contains("already", alreadyMsg, StringComparison.OrdinalIgnoreCase);

            var ramEngine = MachineRegistryValueEngine.Instance;
            bool ramOk = ramEngine.ApplyRegistryValue(new MachineRegistryValueItem { Id = "ram.na", Status = RegistryValueStatus.NotApplicable, CandidateValueRaw = 1 }, out string ramMsg);
            Assert.False(ramOk);
            Assert.Contains("not applicable", ramMsg, StringComparison.OrdinalIgnoreCase);

            var netEngine = new NetworkOptimizerEngine(new BackupManager());
            var netRes = await netEngine.ApplyNetworkActionAsync(" ");
            Assert.False(netRes.Success);

            var storageRes = await new StorageEngine().ExecuteSafeStorageCleanupAsync(new List<string> { "nonexistent.invalid.category", "C:\\Windows\\System32" }, CancellationToken.None);
            Assert.Equal(0L, storageRes.ReclaimedBytes);
        }

        [Fact]
        public void ApexCatalogBuilder_SelectsGenuineProfileLayeringWithoutDuplicatingTargets()
        {
            var repo = new FakeProfileRepo(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new()
                {
                    Id = "Normal",
                    Entries = new List<OptimizationEntry> { MakeEntry("n.1", "HKCU\\EO\\N1", "1") }
                },
                ["Pro"] = new()
                {
                    Id = "Pro",
                    Entries = new List<OptimizationEntry> { MakeEntry("p.1", "HKCU\\EO\\P1", "1") }
                },
                ["Ultimate"] = new()
                {
                    Id = "Ultimate",
                    Entries = new List<OptimizationEntry> { MakeEntry("u.1", "HKCU\\EO\\U1", "1") }
                },
                ["MaximumPerformance"] = new()
                {
                    Id = "MaximumPerformance",
                    Entries = new List<OptimizationEntry> { MakeEntry("m.1", "HKCU\\EO\\M1", "1") }
                }
            });

            var builder = new ApexCatalogBuilder();
            var normal = builder.BuildCatalog(repo, "Normal").Candidates.Select(c => c.CandidateId).ToList();
            var pro = builder.BuildCatalog(repo, "Pro").Candidates.Select(c => c.CandidateId).ToList();
            var ultimate = builder.BuildCatalog(repo, "Ultimate").Candidates.Select(c => c.CandidateId).ToList();
            var maxPerf = builder.BuildCatalog(repo, "MaximumPerformance").Candidates.Select(c => c.CandidateId).ToList();

            Assert.Equal(new[] { "n.1" }, normal);
            Assert.Equal(2, pro.Count);
            Assert.Equal(3, ultimate.Count);
            Assert.Equal(4, maxPerf.Count);
        }

        [Fact]
        public async Task OneClickEngine_SelectedSubsetNeverDumpsAllEightActionsIntoOperations()
        {
            var plan = new OneClickPlan
            {
                Actions = Enumerable.Range(1, 8).Select(idx => new OneClickActionItem
                {
                    Id = $"act-{idx}",
                    Title = $"Action {idx}",
                    Status = OneClickActionStatus.AlreadyCompleted,
                    IsSelected = idx == 1
                }).ToList()
            };

            var res = await new OneClickOptimizationEngine().ExecutePlanAsync(plan, progress: null, CancellationToken.None);
            Assert.Single(res.CompletedActions);
            Assert.Equal(0, res.AppliedCount);
            Assert.Equal(0, res.VerifiedCount);
            Assert.Equal(1, res.AlreadyOptimizedCount);
        }

        [Fact]
        public void StateNormalizer_And_RamValidation_EnforceRealTruth()
        {
            Assert.False(BiosOptimizer.Core.Services.StateNormalizer.IsSatisfied("20", "0"));
            Assert.False(BiosOptimizer.Core.Services.StateNormalizer.IsSatisfied("3", "1"));
            Assert.True(BiosOptimizer.Core.Services.StateNormalizer.IsSatisfied("1", "1"));

            var engine = MachineRegistryValueEngine.Instance;
            var scanned = engine.ScanAllValues().FirstOrDefault(i => i.Id == "val.svchost.split_threshold");
            if (scanned != null && scanned.DetectedInstalledRamGb > 0 && scanned.DetectedInstalledRamGb < 400)
            {
                bool ok = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", null, 512, out _, out string msg);
                Assert.False(ok);
                Assert.Contains("exceeds detected physical RAM", msg, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
