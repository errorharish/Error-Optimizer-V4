#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using V4EligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Scopes a simulated adaptive strategy to the calling test's async flow (AsyncLocal), so parallel tests and
    /// production keep using the real engine. Profiles are generated in-memory; the host is never profiled or changed.
    /// </summary>
    internal static class SimulatedStrategy
    {
        internal sealed class FixedSource : IAdaptiveHardwareProfileSource
        {
            public AdaptiveDeviceProfile? Current { get; set; }
            public bool Throw { get; set; }
            public event Action<AdaptiveDeviceProfile>? HardwareProfileChanged;
            public AdaptiveDeviceProfile GetCurrent(bool forceRefresh = false) =>
                Throw ? throw new InvalidOperationException("Simulated missing profile.") : Current!;
            public Task<AdaptiveDeviceProfile> GetCurrentAsync(bool forceRefresh = false, CancellationToken ct = default) => Task.FromResult(GetCurrent());
            public void Invalidate() { }
            public void Change(AdaptiveDeviceProfile p) { Current = p; HardwareProfileChanged?.Invoke(p); }
        }

        public static RuntimeConditionsSample Ac() => new() { AcLineStatus = 1, BatteryLifePercent = 255, AvailablePhysicalBytes = 8L << 30, MemoryLoadPercent = 40 };

        public static AdaptiveDeviceProfile Profile(Action<HardwareSnapshot>? hw = null, RuntimeConditionsSample? rt = null, long revision = 1, bool unattributed = false, bool bindSnapshot = true)
        {
            var ctx = new DeviceOsContextSnapshot { IsElevated = true };
            var snap = unattributed ? new HardwareSnapshot() : UniversalAdaptiveHardwareProfileTests.NewAttributedSnapshot(hw);
            return new AdaptiveDeviceProfile
            {
                Revision = revision,
                Hardware = UniversalHardwareProfileBuilder.Build(snap, ctx),
                Runtime = UniversalHardwareProfileProvider.BuildRuntime(rt ?? Ac(), ctx, DateTime.UtcNow),
                SourceSnapshot = bindSnapshot ? snap : null
            };
        }

        public static IDisposable Use(AdaptiveDeviceProfile profile, out FixedSource source, Func<DateTime>? clock = null)
        {
            source = new FixedSource { Current = profile };
            return AdaptiveStrategyEngine.UseScopedForTests(new AdaptiveStrategyEngine(source, clock));
        }

        public static IDisposable Use(AdaptiveDeviceProfile profile) => Use(profile, out _);

        /// <summary>A capable desktop (NVIDIA 8 GB, WDDM 3.2, NVMe, Windows 11 26100, AC power).</summary>
        public static IDisposable UseCapableDesktop() => Use(Profile());
    }

    /// <summary>
    /// Phase 3: verifies the adaptive strategy is consumed on every V4 path that can decide or apply a candidate:
    /// UniversalEligibilityEngine.EvaluateEligibility (planner + executor), EvaluateCandidate ordering against existing
    /// gates, MaximumPerformanceExecutor.ExecuteAdaptiveOptimizationAsync, SystemPerformanceOptimizer.ApplySingleCandidate
    /// and SystemPerformanceOptimizer.ApplyCoordinatedTuning.
    /// </summary>
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class AdaptiveStrategyIntegrationTests
    {
        private const string CreativeId = "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY";
        private const string NvmeId = "TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT";

        private static OptimizationCandidateDto Candidate(string id, string target = "") => new()
        {
            CandidateId = id,
            TargetType = "Registry",
            TargetIdentifier = string.IsNullOrEmpty(target) ? $@"HKLM\SOFTWARE\EoPhase3Test\{id}\{Guid.NewGuid():N}" : target,
            Category = "CoreOptimization",
            Classification = "Recommended",
            TargetState = "Phase3",
            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
            IsSelected = true
        };

        private static MemoryPressureDiagnosticsDto Mem() => new() { PhysicalLoadPercent = 30, CommitHeadroomGb = 12, Severity = MemoryPressureSeverity.OptimalBaseline };

        private static Dictionary<string, OptimizationCandidateDto> Map(params OptimizationCandidateDto[] c) =>
            c.ToDictionary(x => x.CandidateId, StringComparer.OrdinalIgnoreCase);

        // ── Planner / executor eligibility path (EvaluateEligibility) ───────

        [Theory]
        [InlineData("General", false)]
        [InlineData("Gaming", false)]
        [InlineData("VideoEditing", true)]
        [InlineData("Rendering", true)]
        public void EvaluateEligibility_ConsumesStrategyForEachWorkload(string workload, bool creativeAllowed)
        {
            using var _ = SimulatedStrategy.UseCapableDesktop();
            var creative = Candidate(CreativeId);
            var net = Candidate("TUNE_NET_LOW_LATENCY_ACK");
            var anim = Candidate("TUNE_CORE_VISUAL_WINDOW_ANIMATIONS");

            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { creative, net, anim }, workload);

            AssertStrategy(creative, creativeAllowed);
            // Ownership-denied candidates (TcpAckFrequency, MinAnimate) stay refused at both strategy and eligibility layers.
            AssertStrategy(net, false);
            AssertStrategy(anim, false);
        }

        private static void AssertStrategy(OptimizationCandidateDto c, bool allowedByStrategy)
        {
            if (allowedByStrategy)
            {
                Assert.DoesNotContain("Adaptive strategy", c.ExclusionExplanation ?? string.Empty);
                Assert.NotEqual(OptimizationEligibilityStatus.DEFERRED, c.EligibilityStatus);
            }
            else
            {
                Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, c.EligibilityStatus);
                Assert.False(c.IsSelected);
                Assert.Contains("Adaptive strategy", c.ExclusionExplanation);
            }
        }

        [Fact]
        public void EvaluateEligibility_DifferentHardware_DifferentOutcomes()
        {
            var nvme = Candidate(NvmeId);
            using (SimulatedStrategy.UseCapableDesktop())
                V4EligibilityEngine.Instance.EvaluateEligibility(new[] { nvme }, "Gaming");
            Assert.DoesNotContain("Adaptive strategy", nvme.ExclusionExplanation ?? string.Empty);

            var sata = Candidate(NvmeId);
            using (SimulatedStrategy.Use(SimulatedStrategy.Profile(s => { s.Storage.Devices[0].MediaType = "SATA SSD"; s.Storage.Devices[0].InterfaceType = "SATA"; })))
                V4EligibilityEngine.Instance.EvaluateEligibility(new[] { sata }, "Gaming");
            Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, sata.EligibilityStatus);
            Assert.False(sata.IsActionable);
        }

        [Fact]
        public void EvaluateEligibility_UnknownHardware_FailsClosedAsDeferred()
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(unattributed: true));
            var nvme = Candidate(NvmeId);
            var ungoverned = Candidate("TUNE_SHELL_MENU_SHOW_DELAY");
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { nvme, ungoverned }, "Gaming");

            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, nvme.EligibilityStatus);
            Assert.False(nvme.IsActionable);
            Assert.Contains("insufficient hardware evidence", nvme.ExclusionExplanation);
            Assert.DoesNotContain("Adaptive strategy", ungoverned.ExclusionExplanation ?? string.Empty);
        }

        [Fact]
        public void EvaluateEligibility_MissingProfile_FailsClosedAsDeferred()
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(), out var source);
            source.Throw = true;
            var creative = Candidate(CreativeId);
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { creative }, "VideoEditing");
            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, creative.EligibilityStatus);
            Assert.False(creative.IsActionable);
        }

        [Fact]
        public void StaleRuntimeEvidence_FailsClosedForRuntimeDependentCandidates()
        {
            var profile = SimulatedStrategy.Profile(s => s.BatteryFlagRaw = 128);
            var engine = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = profile }, () => DateTime.UtcNow.AddMinutes(10));
            var plan = engine.GetPlan("Gaming");
            Assert.Equal(StrategyVerdict.Indeterminate, plan.Get("TUNE_POWER_DISABLE_SLEEP_AC").Verdict); // AC evidence is stale
            Assert.Equal(StrategyVerdict.Recommend, plan.Get("TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS").Verdict); // static evidence still valid
            Assert.Equal(StrategyVerdict.Skip, plan.Get("TUNE_GPU_HAGS").Verdict);                           // ownership-denied by Ultimate

            var fresh = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = profile }).GetPlan("Gaming");
            Assert.Equal(StrategyVerdict.Recommend, fresh.Get("TUNE_POWER_DISABLE_SLEEP_AC").Verdict);
        }

        // ── Ordering against existing gates (EvaluateCandidate as called by EvaluateEligibility) ──

        [Fact]
        public void Recommend_NeverOverridesProtectedEliminatedBatteryDependencyConflictOrOwnership()
        {
            var engine = new V4EligibilityEngine();
            var plan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile() }).GetPlan("Gaming");
            var hw = new HardwareSnapshot();

            var protectedCand = Candidate(CreativeId);
            protectedCand.IsProtectedFromOptimization = true;
            engine.EvaluateCandidate(protectedCand, hw, Mem(), true, "VideoEditing", Map(protectedCand), false, plan);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, protectedCand.EligibilityStatus);

            var eliminated = Candidate("TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION");
            engine.EvaluateCandidate(eliminated, hw, Mem(), true, "Gaming", Map(eliminated), false, plan);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, eliminated.EligibilityStatus);

            var power = Candidate("TUNE_POWER_DISABLE_SLEEP_AC");
            Assert.Equal(StrategyVerdict.Recommend, plan.Get(power.CandidateId).Verdict);
            engine.EvaluateCandidate(power, hw, Mem(), isAcPower: false, "Gaming", Map(power), false, plan);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, power.EligibilityStatus);
            Assert.Contains("battery", power.ExclusionExplanation, StringComparison.OrdinalIgnoreCase);

            // Dependency: prerequisite deferred by the strategy blocks the dependent even though the dependent is recommended.
            var hybridPlan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource
            {
                Current = SimulatedStrategy.Profile(s =>
                {
                    s.Cpu.IsHybridCpu = true;
                    s.Cpu.IsTopologyExact = true;
                    s.Cpu.PerformanceCores = 4;
                    s.Cpu.EfficientCores = 4;
                })
            }).GetPlan("Gaming");
            var heteroHw = new HardwareSnapshot { Cpu = new CpuHardwareSnapshot { IsIntel = true, IsHybridCpu = true } };
            var hetero = Candidate("TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY");
            var director = Candidate("TUNE_CPU_INTEL_THREAD_DIRECTOR");
            director.EligibilityStatus = OptimizationEligibilityStatus.DEFERRED;
            Assert.Equal(StrategyVerdict.Recommend, hybridPlan.Get(hetero.CandidateId).Verdict);
            engine.EvaluateCandidate(hetero, heteroHw, Mem(), true, "Gaming", Map(hetero, director), false, hybridPlan);
            Assert.Equal(OptimizationEligibilityStatus.DEPENDENCY_NOT_MET, hetero.EligibilityStatus);

            // Conflict: an ungoverned candidate passes the strategy and still hits the conflict engine.
            var quantum = Candidate("val.cpu.priority_separation");
            engine.EvaluateCandidate(quantum, hw, Mem(), true, "VideoEditing", Map(quantum), false, plan);
            Assert.Equal(OptimizationEligibilityStatus.CONFLICT_DETECTED, quantum.EligibilityStatus);

            // Ownership: a recommended candidate targeting a resource owned by another category stays blocked.
            var editingPlan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile() }).GetPlan("VideoEditing");
            var owned = Candidate(CreativeId);
            owned.TargetType = "Service";
            owned.TargetIdentifier = "SensorService";
            owned.Category = "Normal";
            Assert.Equal(StrategyVerdict.Recommend, editingPlan.Get(CreativeId).Verdict);
            engine.EvaluateCandidate(owned, hw, Mem(), true, "VideoEditing", Map(owned), false, editingPlan);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, owned.EligibilityStatus);
            Assert.Contains("authoritatively owned", owned.ExclusionExplanation);
        }

        [Fact]
        public void AlreadyApplied_IsNotReproposed_AcrossNeutralHardwareChange()
        {
            var source = new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile() };
            var strategy = new AdaptiveStrategyEngine(source);
            var changes = new List<StrategyChangeSet>();
            strategy.StrategyInvalidated += changes.Add;
            var engine = new V4EligibilityEngine();

            var applied = Candidate(CreativeId);
            applied.IsAlreadyOptimal = true;
            engine.EvaluateCandidate(applied, new HardwareSnapshot(), Mem(), true, "VideoEditing", Map(applied), false, strategy.GetPlan("VideoEditing"));
            Assert.Equal(OptimizationEligibilityStatus.ALREADY_OPTIMAL, applied.EligibilityStatus);
            Assert.False(applied.IsSelected);

            // RAM upgrade: new fingerprint/revision, but no verdict changes → nothing invalidated, nothing re-proposed.
            source.Change(SimulatedStrategy.Profile(s => { s.Memory.InstalledPhysicalGb = 64; s.Memory.UsablePhysicalGb = 63.8; }, revision: 2));
            Assert.Empty(changes);
            var again = Candidate(CreativeId);
            again.IsAlreadyOptimal = true;
            engine.EvaluateCandidate(again, new HardwareSnapshot(), Mem(), true, "VideoEditing", Map(again), false, strategy.GetPlan("VideoEditing"));
            Assert.Equal(OptimizationEligibilityStatus.ALREADY_OPTIMAL, again.EligibilityStatus);
        }

        [Fact]
        public void HardwareChange_InvalidatesStrategy_AndEligibilityFollows()
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(), out var source);
            var changes = new List<StrategyChangeSet>();
            AdaptiveStrategyEngine.Current.StrategyInvalidated += changes.Add;

            var before = Candidate(NvmeId);
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { before }, "Gaming");
            Assert.DoesNotContain("Adaptive strategy", before.ExclusionExplanation ?? string.Empty);

            // System drive replaced by an HDD.
            source.Change(SimulatedStrategy.Profile(s => { s.Storage.Devices[0].MediaType = "HDD"; s.Storage.Devices[0].InterfaceType = "SATA"; }, revision: 2));
            var change = Assert.Single(changes);
            Assert.Contains(NvmeId, change.AffectedCandidateIds);
            Assert.DoesNotContain("TUNE_GPU_HAGS", change.AffectedCandidateIds);

            var after = Candidate(NvmeId);
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { after }, "Gaming");
            Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, after.EligibilityStatus);
        }

        // ── Execution entry points ──────────────────────────────────────────

        private sealed class EmptyProcessIntelligence : ProcessIntelligenceEngine
        {
            public override Task<ProcessSnapshotDto> CaptureSnapshotAsync() => Task.FromResult(new ProcessSnapshotDto { Processes = new List<ProcessIdentityDto>() });
        }

        private sealed class ForcedPlanPlanner : MaximumPerformancePlanner
        {
            private readonly OptimizationPlanDto _plan;
            public ForcedPlanPlanner(OptimizationPlanDto plan) : base(serviceIntelligence: new ServiceDependencyEngine { DiscoveryOverrideForTests = () => Array.Empty<DiscoveredServiceInfo>() }) => _plan = plan;
            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified") =>
                Task.FromResult(passNumber > 1 ? new OptimizationPlanDto { WorkloadProfile = workloadProfile, Candidates = new List<OptimizationCandidateDto>() } : _plan);
        }

        [Fact]
        public void SystemTuningMetrics_DefaultToNothingApplied()
        {
            foreach (var m in new[] { new SystemTuningMetricsDto(), new OptimizationResultDto().SystemTuning })
            {
                Assert.False(m.MmcssPriorityBoostEnabled);
                Assert.False(m.Win32PrioritySeparationConfigured);
                Assert.False(m.NetworkThrottlingIndexDisabled);
                Assert.False(m.HagsConfigured);
                Assert.False(m.HighPerformancePowerPlanActive);
                Assert.Equal(0, m.SystemTuningActionsApplied);
            }
        }

        // ── Phase 3.1: one hardware snapshot per operation ──────────────────

        [Theory]
        [InlineData(false, true)]   // legacy gate says no HAGS on the bound snapshot → existing gate rejects
        [InlineData(true, false)]   // legacy gate passes on the bound snapshot → strategy and gate agree
        public void EvaluateEligibility_HardwareGatesReadTheStrategySnapshot(bool legacySupportsHags, bool expectUnsupported)
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(s => s.Gpus[0].SupportsHags = legacySupportsHags));
            var hags = Candidate("TUNE_GPU_HAGS");
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { hags }, "Gaming");

            if (expectUnsupported)
            {
                Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, hags.EligibilityStatus);
                Assert.Contains("WDDM 2.7+ hardware-accelerated scheduling", hags.ExclusionExplanation);
            }
            else
            {
                Assert.NotEqual(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, hags.EligibilityStatus);
                Assert.NotEqual(OptimizationEligibilityStatus.DEFERRED, hags.EligibilityStatus);
            }
        }

        [Fact]
        public void EvaluateEligibility_UnboundEvidence_FailsClosed()
        {
            using var _ = SimulatedStrategy.Use(SimulatedStrategy.Profile(bindSnapshot: false));
            var creative = Candidate(CreativeId);
            var ungoverned = Candidate("TUNE_SHELL_MENU_SHOW_DELAY");
            V4EligibilityEngine.Instance.EvaluateEligibility(new[] { creative, ungoverned }, "VideoEditing");

            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, creative.EligibilityStatus);
            Assert.Contains("not bound", creative.ExclusionExplanation);
            Assert.DoesNotContain("Adaptive strategy", ungoverned.ExclusionExplanation ?? string.Empty);
        }

        [Fact]
        public void NewSnapshot_RevalidatesStrategy_EvenWhenHardwareIsUnchanged()
        {
            var first = SimulatedStrategy.Profile();
            var source = new SimulatedStrategy.FixedSource { Current = first };
            var engine = new AdaptiveStrategyEngine(source);
            var planA = engine.GetPlan("Gaming");
            Assert.Same(planA, engine.GetPlan("Gaming"));

            // Re-detection yields a new snapshot instance with identical hardware (same fingerprint and revision).
            var second = SimulatedStrategy.Profile();
            Assert.Equal(first.Hardware.Fingerprint, second.Hardware.Fingerprint);
            source.Current = second;
            var planB = engine.GetPlan("Gaming");

            Assert.NotSame(planA, planB);
            Assert.Same(second.SourceSnapshot, planB.SourceSnapshot);
        }
    }
}
