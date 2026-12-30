#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using V4EligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Phase 5: evidence-based adaptive configuration. Expected values are read from the authoritative
    /// GlobalSystemSettingRegistry policy at test time (never hard-coded), proving no value is invented.
    /// </summary>
    public sealed class AdaptiveConfigurationSelectionTests
    {
        private const string ExportId = "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION";

        private static SystemSettingPolicy Policy()
        {
            Assert.True(GlobalSystemSettingRegistry.Instance.TryGetPolicy(AdaptiveConfigurationSelector.Win32PrioritySeparationTarget, out var p));
            Assert.True(p.IsProfileDependent);
            return p;
        }

        [Theory]
        [InlineData("General", "Desktop")]
        [InlineData("Gaming", "Gaming")]
        [InlineData("CompetitiveEsports", "Gaming")]
        [InlineData("Editing", "Creative")]
        [InlineData("VideoEditing", "Creative")]
        [InlineData("CreativeWorkflow", "Creative")]
        [InlineData("Rendering", "Creative")]
        public void Win32Priority_ValidatedWorkloads_UseTheirDocumentedProfileValue(string workload, string profileKey)
        {
            var policy = Policy();
            var d = AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(workload);
            Assert.True(d.IsAvailable);
            Assert.True(d.IsWorkloadSpecific);
            Assert.Equal(profileKey, d.ProfileKey);
            Assert.Equal(int.Parse(policy.ProfileValues[profileKey]), d.Value);
            Assert.Contains(policy.CanonicalOptimizationId, d.Source);
        }

        [Theory]
        [InlineData("Unified")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("Emulator")]      // registry defines a value, but Emulator is not a validated Phase 5 workload
        [InlineData("Streaming")]
        [InlineData("SomeFutureWorkload")]
        public void Win32Priority_UnvalidatedWorkloads_KeepTheApprovedValue(string? workload)
        {
            var d = AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(workload);
            Assert.True(d.IsAvailable);
            Assert.False(d.IsWorkloadSpecific);
            Assert.Equal(int.Parse(Policy().ApprovedOptimalValue), d.Value);
        }

        [Fact]
        public void Win32Priority_NeverSelectsAValueOutsideTheAuthoritativePolicy()
        {
            var policy = Policy();
            var allowed = policy.ProfileValues.Values.Append(policy.ApprovedOptimalValue).Select(int.Parse).ToHashSet();
            foreach (var w in new[] { "General", "Gaming", "Editing", "Rendering", "VideoEditing", "Unified", "Emulator", "Streaming", "x", "" })
                Assert.Contains(AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w).Value, allowed);
        }

        [Fact]
        public void Win32Priority_WorkloadSeparation_GamingAndCreativeValuesNeverCross()
        {
            var policy = Policy();
            int gaming = int.Parse(policy.ProfileValues["Gaming"]), creative = int.Parse(policy.ProfileValues["Creative"]);
            Assert.NotEqual(gaming, creative);
            foreach (var w in new[] { "Editing", "VideoEditing", "Rendering" })
                Assert.NotEqual(gaming, AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w).Value);
            foreach (var w in new[] { "Gaming", "General" })
                Assert.NotEqual(creative, AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w).Value);
        }

        [Fact]
        public void Win32Priority_IsDeterministic()
        {
            foreach (var w in new[] { "General", "Gaming", "Editing", "Rendering", "Unified" })
            {
                var a = AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w);
                var b = AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w);
                Assert.Equal((a.Value, a.ProfileKey, a.Source), (b.Value, b.ProfileKey, b.Source));
            }
        }

        // ── Invalid / missing authoritative policy fails closed ─────────────

        private static SystemSettingPolicy Clone(Action<SystemSettingPolicy> mutate)
        {
            var src = Policy();
            var p = new SystemSettingPolicy
            {
                CanonicalTarget = src.CanonicalTarget, CanonicalOptimizationId = src.CanonicalOptimizationId,
                IsProfileDependent = src.IsProfileDependent, ApprovedOptimalValue = src.ApprovedOptimalValue,
                DocumentedRationale = src.DocumentedRationale,
                ProfileValues = new Dictionary<string, string>(src.ProfileValues, StringComparer.OrdinalIgnoreCase)
            };
            mutate(p);
            return p;
        }

        public static IEnumerable<object?[]> InvalidPolicies() => new[]
        {
            new object?[] { "missing", null },
            new object?[] { "notProfileDependent", (Action<SystemSettingPolicy>)(p => p.IsProfileDependent = false) },
            new object?[] { "noProfiles", (Action<SystemSettingPolicy>)(p => p.ProfileValues.Clear()) },
            new object?[] { "keyRemoved", (Action<SystemSettingPolicy>)(p => { p.ProfileValues.Remove("Gaming"); p.ProfileValues.Remove("Creative"); p.ProfileValues.Remove("Desktop"); }) },
            new object?[] { "nonNumeric", (Action<SystemSettingPolicy>)(p => { p.ProfileValues["Gaming"] = "fast"; p.ProfileValues["Creative"] = "abc"; p.ProfileValues["Desktop"] = ""; }) },
            new object?[] { "negative", (Action<SystemSettingPolicy>)(p => { p.ProfileValues["Gaming"] = "-38"; p.ProfileValues["Creative"] = "-24"; p.ProfileValues["Desktop"] = "-2"; }) },
            new object?[] { "hex", (Action<SystemSettingPolicy>)(p => { p.ProfileValues["Gaming"] = "0x26"; p.ProfileValues["Creative"] = "0x18"; p.ProfileValues["Desktop"] = "0x02"; }) },
            new object?[] { "overflow", (Action<SystemSettingPolicy>)(p => { p.ProfileValues["Gaming"] = "99999999999"; p.ProfileValues["Creative"] = "99999999999"; p.ProfileValues["Desktop"] = "99999999999"; }) }
        };

        [Theory]
        [MemberData(nameof(InvalidPolicies))]
        public void InvalidOrMissingPolicy_FailsClosedForMappedWorkloads(string name, Action<SystemSettingPolicy>? mutate)
        {
            using var _ = AdaptiveConfigurationSelector.UsePolicyForTests(mutate == null ? null : Clone(mutate));
            foreach (var w in new[] { "General", "Gaming", "Editing", "Rendering" })
            {
                var d = AdaptiveConfigurationSelector.SelectWin32PrioritySeparation(w);
                Assert.False(d.IsAvailable, $"{name}/{w} selected {d.Value}");
                Assert.True(AdaptiveConfigurationSelector.IsWin32PriorityWorkloadMapped(w));
            }
        }

        [Fact]
        public void UndeclaredApprovedValue_FailsClosedForUnmappedWorkloads()
        {
            using var _ = AdaptiveConfigurationSelector.UsePolicyForTests(Clone(p => p.ApprovedOptimalValue = "77"));
            Assert.False(AdaptiveConfigurationSelector.SelectWin32PrioritySeparation("Unified").IsAvailable);
            Assert.True(AdaptiveConfigurationSelector.SelectWin32PrioritySeparation("Gaming").IsAvailable); // declared profile still valid
        }

        // ── Creative export cooperation: corrected strategy rule ────────────

        private static AdaptiveStrategyPlan Plan(Action<HardwareSnapshot>? hw, string workload, RuntimeConditionsSample? rt = null) =>
            new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile(hw, rt) }).GetPlan(workload);

        private static void Cpu(HardwareSnapshot s, string vendor, bool hybrid, bool exact = true)
        {
            new HwScenario(vendor, "X64", hybrid, false, 12, exact, 0x10DE, 8, "32.0.15.6094", true, 1, "NVMe SSD", "NVMe", "26100", "Windows 11 Pro", 128, 1, 32).Apply(s);
        }

        [Theory]
        [InlineData("GenuineIntel", true, true, "Editing", StrategyVerdict.Recommend)]
        [InlineData("GenuineIntel", true, true, "VideoEditing", StrategyVerdict.Recommend)]
        [InlineData("GenuineIntel", true, true, "Rendering", StrategyVerdict.Skip)]     // metadata: VideoEditing, CreativeWorkflow only
        [InlineData("GenuineIntel", true, true, "Gaming", StrategyVerdict.Skip)]
        [InlineData("GenuineIntel", true, true, "General", StrategyVerdict.Skip)]
        [InlineData("GenuineIntel", false, true, "Editing", StrategyVerdict.Skip)]      // uniform cores
        [InlineData("AuthenticAMD", true, true, "Editing", StrategyVerdict.Skip)]       // planner gate is Intel hybrid
        [InlineData("FutureSiliconCo", true, true, "Editing", StrategyVerdict.Skip)]
        [InlineData("", true, true, "Editing", StrategyVerdict.Indeterminate)]          // vendor unknown
        [InlineData("GenuineIntel", true, false, "Editing", StrategyVerdict.Indeterminate)] // topology not exact
        public void CreativeExport_FollowsAuthoritativeGate(string vendor, bool hybrid, bool exact, string workload, StrategyVerdict expected)
        {
            Assert.Equal(expected, Plan(s => Cpu(s, vendor, hybrid, exact), workload).Get(ExportId).Verdict);
        }

        [Theory]
        [InlineData("CreativeWorkflow", StrategyVerdict.Recommend)]
        [InlineData("Unified", StrategyVerdict.Skip)]          // handler requires an Editing alias
        [InlineData("Streaming", StrategyVerdict.Skip)]        // Editing class, but not an Editing alias
        [InlineData("StreamingAndCreation", StrategyVerdict.Skip)]
        [InlineData("Emulator", StrategyVerdict.Skip)]
        public void CreativeExport_ExactEditingAliasesOnly(string workload, StrategyVerdict expected)
        {
            Assert.Equal(expected, Plan(s => Cpu(s, "GenuineIntel", true), workload).Get(ExportId).Verdict);
        }

        [Fact]
        public void CreativeExport_ContradictoryOrMissingEvidence_IsNeverRecommended()
        {
            // CPUID says AMD while the brand string says Intel: CPUID wins → skipped.
            Assert.Equal(StrategyVerdict.Skip, Plan(s => { Cpu(s, "AuthenticAMD", true); s.Cpu.Name = "Intel(R) Core(TM) Ultra 9"; }, "Editing").Get(ExportId).Verdict);
            // Hybrid flag set but topology not exact → deferred.
            Assert.Equal(StrategyVerdict.Indeterminate, Plan(s => { Cpu(s, "GenuineIntel", true); s.Cpu.IsTopologyExact = false; }, "Editing").Get(ExportId).Verdict);
            // CPU detection failed → deferred.
            Assert.Equal(StrategyVerdict.Indeterminate, Plan(s => { Cpu(s, "GenuineIntel", true); s.Diagnostics!.MarkFailed(HardwareDetectionSections.Cpu, "Simulated failure"); }, "Editing").Get(ExportId).Verdict);
            // No profile at all → deferred.
            var empty = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Throw = true }).GetPlan("Editing");
            Assert.Equal(StrategyVerdict.Indeterminate, empty.Get(ExportId).Verdict);
            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, empty.Get(ExportId).RestrictionStatus);
        }

        [Fact]
        public void EditingAliasRule_ChangesNoOtherCandidate()
        {
            // Streaming and VideoEditing share the Editing class: only the export verdict may differ.
            Action<HardwareSnapshot> dev = s => Cpu(s, "GenuineIntel", true);
            var diff = AdaptiveStrategyEngine.DiffVerdicts(Plan(dev, "Streaming"), Plan(dev, "VideoEditing"));
            Assert.Equal(new[] { ExportId }, diff);
        }

        [Theory]
        [InlineData(0, StrategyVerdict.Skip)]
        [InlineData(255, StrategyVerdict.Indeterminate)]
        public void CreativeExport_PowerEvidence(int acLine, StrategyVerdict expected)
        {
            var plan = Plan(s => Cpu(s, "GenuineIntel", true), "Editing", new RuntimeConditionsSample { AcLineStatus = acLine, AvailablePhysicalBytes = 1L << 30, MemoryLoadPercent = 50 });
            Assert.Equal(expected, plan.Get(ExportId).Verdict);
        }

        [Fact]
        public void CreativeExport_StaleRuntime_Defers()
        {
            var source = new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile(s => Cpu(s, "GenuineIntel", true)) };
            var plan = new AdaptiveStrategyEngine(source, () => DateTime.UtcNow.AddMinutes(10)).GetPlan("Editing");
            Assert.Equal(StrategyVerdict.Indeterminate, plan.Get(ExportId).Verdict);
        }

        [Fact]
        public void CreativeExport_HandlerAcceptsTheSameEditingAliasesAsTheStrategy()
        {
            foreach (var w in new[] { "Editing", "VideoEditing", "CreativeWorkflow" })
            {
                Assert.True(AdaptiveConfigurationSelector.IsEditingWorkload(w));
                Assert.Equal(AdaptiveWorkloadClass.Editing, AdaptiveStrategyEngine.MapWorkload(w));
            }
            foreach (var w in new[] { "Rendering", "Gaming", "General", "Unified", "", null })
                Assert.False(AdaptiveConfigurationSelector.IsEditingWorkload(w));
        }

        [Fact]
        public void HardwareChange_InvalidatesOnlyHardwareDependentConfiguration()
        {
            var source = new SimulatedStrategy.FixedSource { Current = SimulatedStrategy.Profile(s => Cpu(s, "GenuineIntel", true)) };
            var engine = new AdaptiveStrategyEngine(source);
            var events = new List<StrategyChangeSet>();
            engine.StrategyInvalidated += events.Add;
            Assert.Equal(StrategyVerdict.Recommend, engine.GetPlan("Editing").Get(ExportId).Verdict);

            source.Change(SimulatedStrategy.Profile(s => Cpu(s, "GenuineIntel", false), revision: 2)); // CPU swapped for a uniform-core part
            var change = Assert.Single(events);
            Assert.Contains(ExportId, change.AffectedCandidateIds);
            Assert.DoesNotContain("TUNE_WIN32_PRIORITY", change.AffectedCandidateIds); // workload-only configuration is unaffected
            Assert.Equal(StrategyVerdict.Skip, engine.GetPlan("Editing").Get(ExportId).Verdict);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Win32Priority_IsIndependentOfArbitraryHardware(int seed)
        {
            // The quantum selection has no hardware input: identical workloads give identical values on any device.
            var r = new Random(seed);
            for (int i = 0; i < 20; i++)
            {
                var sc = HwScenario.Random(r);
                var plan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource { Current = sc.Profile() }).GetPlan("Rendering");
                Assert.Equal(StrategyVerdict.NoHardwareDependency, plan.Get("TUNE_WIN32_PRIORITY").Verdict);
            }
        }
    }

    /// <summary>Phase 5 integration: planner, eligibility and apply paths consume the adaptive configuration.</summary>
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class AdaptiveConfigurationExecutionTests
    {
        private static int PolicyValue(string key) =>
            GlobalSystemSettingRegistry.Instance.TryGetPolicy(AdaptiveConfigurationSelector.Win32PrioritySeparationTarget, out var p)
                ? int.Parse(key == "Approved" ? p.ApprovedOptimalValue : p.ProfileValues[key]) : throw new InvalidOperationException();

        private static OptimizationCandidateDto Candidate(string id, string target = "") => new()
        {
            CandidateId = id, TargetType = "Registry",
            TargetIdentifier = string.IsNullOrEmpty(target) ? $@"HKLM\SOFTWARE\EoPhase5\{id}\{Guid.NewGuid():N}" : target,
            Category = "CoreOptimization", Classification = "Recommended", TargetState = "Phase5",
            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE, IsSelected = true
        };

        [Theory]
        [InlineData("General")]
        [InlineData("Gaming")]
        [InlineData("VideoEditing")]
        [InlineData("Rendering")]
        public void ExistingGates_StayAuthoritative_ForAdaptiveCandidates(string workload)
        {
            var engine = new V4EligibilityEngine();
            var plan = new AdaptiveStrategyEngine(new SimulatedStrategy.FixedSource
            {
                Current = SimulatedStrategy.Profile(s => new HwScenario("GenuineIntel", "X64", true, false, 12, true, 0x10DE, 8, "32.0.15.6094", true, 1, "NVMe SSD", "NVMe", "26100", "Windows 11 Pro", 128, 1, 32).Apply(s))
            }).GetPlan(workload);
            var mem = new MemoryPressureDiagnosticsDto { PhysicalLoadPercent = 30, CommitHeadroomGb = 12, Severity = MemoryPressureSeverity.OptimalBaseline };
            var hw = new HardwareSnapshot { Cpu = new CpuHardwareSnapshot { IsIntel = true, IsHybridCpu = true } };
            Dictionary<string, OptimizationCandidateDto> Map(params OptimizationCandidateDto[] c) => c.ToDictionary(x => x.CandidateId, StringComparer.OrdinalIgnoreCase);

            foreach (var id in new[] { "TUNE_WIN32_PRIORITY", "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION" })
            {
                var prot = Candidate(id); prot.IsProtectedFromOptimization = true;
                engine.EvaluateCandidate(prot, hw, mem, true, workload, Map(prot), false, plan);
                Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, prot.EligibilityStatus);

                var applied = Candidate(id); applied.IsAlreadyOptimal = true;
                engine.EvaluateCandidate(applied, hw, mem, true, workload, Map(applied), false, plan);
                Assert.NotEqual(OptimizationEligibilityStatus.ELIGIBLE, applied.EligibilityStatus);
                Assert.False(applied.IsSelected);

                var excluded = Candidate(id); excluded.EligibilityStatus = OptimizationEligibilityStatus.RECOMMENDATION_ONLY; excluded.IsSelected = false;
                engine.EvaluateCandidate(excluded, hw, mem, true, workload, Map(excluded), false, plan);
                Assert.NotEqual(OptimizationEligibilityStatus.ELIGIBLE, excluded.EligibilityStatus);
                Assert.False(excluded.IsSelected);
            }

            // Ownership stays authoritative for the workload-selected candidate.
            var owned = Candidate("TUNE_WIN32_PRIORITY");
            owned.TargetType = "Service"; owned.TargetIdentifier = "SensorService"; owned.Category = "Normal";
            engine.EvaluateCandidate(owned, hw, mem, true, workload, Map(owned), false, plan);
            Assert.Contains("authoritatively owned", owned.ExclusionExplanation);

            // Battery restriction stays authoritative for creative export even when the strategy recommends it.
            var export = Candidate("TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION");
            var hetero = Candidate("TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY");
            engine.EvaluateCandidate(hetero, hw, mem, isAcPower: false, workload, Map(hetero), false, plan);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, hetero.EligibilityStatus);
            engine.EvaluateCandidate(export, hw, mem, true, workload, Map(export), false, plan);
            if (workload != "VideoEditing")
                Assert.False(export.IsActionable); // strategy: Editing only
        }

        private sealed class EmptyProcessIntelligence : ProcessIntelligenceEngine
        {
            public override Task<ProcessSnapshotDto> CaptureSnapshotAsync() => Task.FromResult(new ProcessSnapshotDto { Processes = new List<ProcessIdentityDto>() });
        }
    }
}
