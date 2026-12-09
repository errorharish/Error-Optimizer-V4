#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Power;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>Mocked Windows power policy; nothing here touches the real power plans.</summary>
    public class AiMaxPerformanceProfileTests
    {
        private static readonly Guid Ai = new("a1b00001-e0e0-4000-8000-000000000001");
        private static readonly Guid Ultimate = new("e5ecbfe6-3fbb-4ef5-a9ce-a3198142b3a3");
        private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");

        private sealed class MockStore : IPowerSettingStore
        {
            private readonly Dictionary<(Guid, Guid), (uint Ac, uint Dc)> _values = new();
            public HashSet<Guid> Unsupported { get; } = new();
            public HashSet<Guid> Overridden { get; } = new();   // firmware/OEM ignores writes
            public Guid Active { get; set; } = Balanced;
            public int Writes { get; private set; }
            public int Activations { get; private set; }

            public void Seed(Guid scheme, IEnumerable<AiMaxSetting> spec, uint ac, uint dc)
            {
                foreach (var s in spec) _values[(scheme, s.Setting)] = (ac, dc);
            }
            public void Set(Guid scheme, Guid setting, uint ac, uint dc) => _values[(scheme, setting)] = (ac, dc);
            public (uint Ac, uint Dc) Get(Guid scheme, Guid setting) => _values[(scheme, setting)];

            public bool TryRead(Guid scheme, Guid subgroup, Guid setting, out uint ac, out uint dc)
            {
                ac = dc = 0;
                if (Unsupported.Contains(setting) || !_values.TryGetValue((scheme, setting), out var v)) return false;
                (ac, dc) = v;
                return true;
            }
            public Dictionary<Guid, uint> DeclaredMax { get; } = new();
            public bool EnforceDeclaredMax { get; set; }
            public bool TryGetRange(Guid subgroup, Guid setting, out uint min, out uint max)
            {
                min = 0;
                return DeclaredMax.TryGetValue(setting, out max);
            }
            public bool Write(Guid scheme, Guid subgroup, Guid setting, uint ac, uint dc)
            {
                Writes++;
                if (EnforceDeclaredMax && DeclaredMax.TryGetValue(setting, out uint max) && (ac > max || dc > max)) return false;
                if (!Overridden.Contains(setting)) _values[(scheme, setting)] = (ac, dc);
                return true;
            }
            public Guid GetActiveScheme() => Active;
            public bool Activate(Guid scheme) { Active = scheme; Activations++; return true; }
        }

        private static Task<List<PowerPlanSettingItem>> Apply(MockStore store, IReadOnlyList<AiMaxSetting> spec) =>
            AiMaxPerformanceProfile.ApplyAsync(store, Ai, spec, () => { if (store.Active != Ai) store.Activate(Ai); return Task.CompletedTask; });

        private static AiMaxSetting Named(IReadOnlyList<AiMaxSetting> spec, string name) => spec.Single(s => s.Name == name);

        [Theory]
        [InlineData("Core Parking Minimum Cores", 100u, 100u)]
        [InlineData("Core Parking Maximum Cores", 100u, 100u)]
        [InlineData("Minimum Processor State", 100u, 5u)]
        [InlineData("Maximum Processor State", 100u, 100u)]
        [InlineData("Processor Performance Boost Mode", 2u, 1u)]
        [InlineData("Energy Performance Preference", 0u, 25u)]
        public void Profile_RequiredAcAndDcTargets(string name, uint ac, uint dc)
        {
            var setting = Named(AiMaxPerformanceProfile.Build(1), name);
            Assert.Equal(ac, setting.Ac);
            Assert.Equal(dc, setting.Dc);
        }

        [Fact]
        public void IntelHybrid_ConfiguresBothEfficiencyClasses_WithDocumentedGuids()
        {
            var spec = AiMaxPerformanceProfile.Build(2);

            Assert.Equal(new Guid("0cc5b647-c1df-4637-891a-dec35c318583"), Named(spec, "Core Parking Minimum Cores").Setting);
            Assert.Equal(new Guid("0cc5b647-c1df-4637-891a-dec35c318584"), Named(spec, "Core Parking Minimum Cores (Efficiency Class 1)").Setting);
            Assert.Equal(new Guid("ea062031-0e34-4ff1-9b6d-eb1059334029"), Named(spec, "Core Parking Maximum Cores (Efficiency Class 1)").Setting);
            Assert.Equal(new Guid("893dee8e-2bef-41e0-89c6-b55d0929964d"), Named(spec, "Minimum Processor State (Efficiency Class 1)").Setting);
            Assert.Equal(new Guid("bc5038f7-23e0-4960-96da-33abaf5935ed"), Named(spec, "Maximum Processor State (Efficiency Class 1)").Setting);
            Assert.Equal(100u, Named(spec, "Core Parking Minimum Cores (Efficiency Class 1)").Ac);
            Assert.Contains(spec, s => s.Name == "Heterogeneous Thread Scheduling Policy" && s.Ac == 2u);
            Assert.Equal(spec.Count, spec.Select(s => s.Setting).Distinct().Count());
        }

        [Fact]
        public void ThreeClassCpu_ConfiguresOnlyTheVariantsWindowsDefines()
        {
            var spec = AiMaxPerformanceProfile.Build(3);
            Assert.Contains(spec, s => s.Name == "Minimum Processor State (Efficiency Class 2)");
            Assert.DoesNotContain(spec, s => s.Name == "Core Parking Minimum Cores (Efficiency Class 2)");
        }

        [Fact]
        public void UniformCpu_AmdOrConventionalIntel_GetsNoPerClassOrHeterogeneousSettings()
        {
            var spec = AiMaxPerformanceProfile.Build(1);
            Assert.All(spec, s => Assert.Equal(0, s.EfficiencyClass));
            Assert.DoesNotContain(spec, s => s.Name.Contains("Heterogeneous"));
            Assert.Equal(100u, Named(spec, "Core Parking Minimum Cores").Ac);
        }

        [Fact]
        public async Task Activation_AppliesActivatesAndReadsBackEveryValue()
        {
            var spec = AiMaxPerformanceProfile.Build(2);
            var store = new MockStore();
            store.Seed(Ai, spec, 48, 48);

            var items = await Apply(store, spec);

            Assert.Equal(Ai, store.Active);
            Assert.All(items, i => Assert.True(i.Verified, i.Name + ": " + i.Description));
            Assert.All(items, i => Assert.Equal((i.TargetAC, i.TargetDC), store.Get(Ai, i.SettingGuid)));
        }

        [Fact]
        public async Task ValuesChangedOnAlreadyActivePlan_AreRecommittedByReactivating()
        {
            var spec = AiMaxPerformanceProfile.Build(1);
            var store = new MockStore { Active = Ai };
            store.Seed(Ai, spec, 5, 5);

            await Apply(store, spec);

            Assert.Equal(1, store.Activations);
        }

        [Fact]
        public async Task RepeatedActivation_IsIdempotent()
        {
            var spec = AiMaxPerformanceProfile.Build(2);
            var store = new MockStore();
            store.Seed(Ai, spec, 48, 48);
            await Apply(store, spec);
            int writes = store.Writes, activations = store.Activations;

            var second = await Apply(store, spec);

            Assert.Equal(writes, store.Writes);
            Assert.Equal(activations, store.Activations);
            Assert.All(second, i => Assert.True(i.AlreadyOptimized && i.Verified));
        }

        [Fact]
        public async Task UnsupportedAndOverriddenSettings_AreNeverReportedAsVerified()
        {
            var spec = AiMaxPerformanceProfile.Build(1);
            var store = new MockStore();
            store.Seed(Ai, spec, 48, 48);
            var boost = Named(spec, "Processor Performance Boost Mode");
            var parking = Named(spec, "Core Parking Minimum Cores");
            store.Unsupported.Add(boost.Setting);
            store.Overridden.Add(parking.Setting);

            var items = await Apply(store, spec);
            var op = new PowerPlanOperationResult { Success = true, Verified = true };
            PowerPlanEngine.FinalizePlanSettingsVerification(op, items, null, false, "AI Max Performance");

            Assert.Equal("PARTIALLY_APPLIED", op.ActivationStatus);
            Assert.Equal(new[] { boost.Name }, op.UnsupportedSettingNames);
            Assert.Equal(new[] { parking.Name }, op.FailedSettingNames);
            Assert.Equal(48u, items.Single(i => i.Name == parking.Name).CurrentAC);
        }

        [Theory]
        [InlineData(false, 100u, true)]   // Windows stores the documented percentage
        [InlineData(true, 48u, false)]    // Windows enforces its limit: reported, not claimed
        public async Task ReducedParkingRange_IsNeverSilentlyClampedIntoSuccess(bool enforced, uint stored, bool verified)
        {
            var spec = AiMaxPerformanceProfile.Build(1);
            var store = new MockStore { EnforceDeclaredMax = enforced };
            store.Seed(Ai, spec, 48, 48);
            var parking = Named(spec, "Core Parking Minimum Cores");
            store.DeclaredMax[parking.Setting] = 48;

            var item = (await Apply(store, spec)).Single(i => i.Name == parking.Name);

            Assert.Equal(100u, item.TargetAC);
            Assert.Equal(stored, item.CurrentAC);
            Assert.Equal(verified, item.Verified);
        }

        [Theory]
        [InlineData("Windows 10", 1, new[] { "Latency Hint Processor Performance", "Maximum Processor Frequency Cap" })]
        [InlineData("Windows 11", 2, new string[0])]
        public async Task WindowsProfiles_ApplyWhatIsExposed_AndReportTheRest(string os, int classes, string[] notExposed)
        {
            var spec = AiMaxPerformanceProfile.Build(classes);
            var store = new MockStore();
            store.Seed(Ai, spec, 48, 48);
            foreach (var name in notExposed) store.Unsupported.Add(Named(spec, name).Setting);

            var items = await Apply(store, spec);

            Assert.Equal(notExposed.OrderBy(n => n), items.Where(i => !i.Supported).Select(i => i.Name).OrderBy(n => n));
            Assert.True(items.Where(i => i.Supported).All(i => i.Verified), os);
        }

        [Fact]
        public async Task Rollback_RestoresTheExactPreviousValues()
        {
            var spec = AiMaxPerformanceProfile.Build(2);
            var store = new MockStore();
            uint n = 0;
            foreach (var s in spec) store.Set(Ai, s.Setting, 7 + n, 11 + n++);
            var before = AiMaxPerformanceProfile.Capture(store, Ai, spec);

            await Apply(store, spec);
            int failed = AiMaxPerformanceProfile.Restore(store, Ai, before);

            Assert.Equal(0, failed);
            Assert.Equal(before, AiMaxPerformanceProfile.Capture(store, Ai, spec));
        }

        [Fact]
        public async Task ComparedWithUltimate_NeverLessAggressive_AndStrictlyMoreOnParking()
        {
            var spec = AiMaxPerformanceProfile.Build(2);
            var store = new MockStore();
            store.Seed(Ai, spec, 48, 48);
            // Ultimate Performance values read from a Windows 11 hybrid laptop
            var ultimate = new Dictionary<string, uint>
            {
                ["Minimum Processor State"] = 100, ["Maximum Processor State"] = 100,
                ["Core Parking Minimum Cores"] = 4, ["Core Parking Maximum Cores"] = 100,
                ["Energy Performance Preference"] = 0, ["Performance Increase Threshold"] = 30,
                ["Performance Decrease Threshold"] = 10, ["Performance Increase Policy"] = 2,
                ["Performance Decrease Policy"] = 1, ["Performance Decrease Time"] = 1
            };
            foreach (var s in spec)
                if (ultimate.TryGetValue(s.Name, out uint v)) store.Set(Ultimate, s.Setting, v, v);

            await Apply(store, spec);
            var diff = AiMaxPerformanceProfile.Compare(store, Ai, Ultimate, "Ultimate Performance", spec);

            Assert.DoesNotContain(diff, d => d.Verdict == "LESS_AGGRESSIVE");
            Assert.Contains(diff, d => d.Setting == "Core Parking Minimum Cores" && d.Verdict == "MORE_AGGRESSIVE");
        }

        [Fact]
        public void CoreParkingPoliciesAndIdleScheduling_MatchAcMaxAndDcBatteryTargets()
        {
            var hybridSpec = AiMaxPerformanceProfile.Build(new AiMaxHardwareCapabilities(
                EfficiencyClassCount: 2,
                CpuVendor: "Intel",
                IsHybridCpu: true,
                IsLaptop: true,
                IsModernStandby: true));

            Assert.Equal((2u, 0u), (Named(hybridSpec, "Core Parking Increase Policy").Ac, Named(hybridSpec, "Core Parking Increase Policy").Dc));
            Assert.Equal((1u, 0u), (Named(hybridSpec, "Core Parking Decrease Policy").Ac, Named(hybridSpec, "Core Parking Decrease Policy").Dc));
            Assert.Equal((100u, 3u), (Named(hybridSpec, "Core Parking Decrease Time").Ac, Named(hybridSpec, "Core Parking Decrease Time").Dc));
            Assert.Equal((0u, 50u), (Named(hybridSpec, "Core Parking Concurrency Headroom Threshold").Ac, Named(hybridSpec, "Core Parking Concurrency Headroom Threshold").Dc));
            Assert.Equal((1u, 95u), (Named(hybridSpec, "Core Parking Concurrency Threshold").Ac, Named(hybridSpec, "Core Parking Concurrency Threshold").Dc));
            Assert.Equal((0u, 2u), (Named(hybridSpec, "Allow Throttle States").Ac, Named(hybridSpec, "Allow Throttle States").Dc));
            Assert.Equal((0u, 1u), (Named(hybridSpec, "Processor Idle Threshold Scaling").Ac, Named(hybridSpec, "Processor Idle Threshold Scaling").Dc));
            Assert.Equal((100u, 60u), (Named(hybridSpec, "Initial Performance Efficiency Class 1").Ac, Named(hybridSpec, "Initial Performance Efficiency Class 1").Dc));
        }

        [Fact]
        public void DiscoverEffectiveEfficiencyClasses_DetectsClass2OnHybridCpu_AndSkipsOnUniformCpu()
        {
            var store = new MockStore();
            var class2MinState = AiMaxPerformanceProfile.ForClass(new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"), 2);
            store.Set(Ai, class2MinState, 5, 5);

            // Uniform/AMD CPU (1 class): never widens to hybrid classes
            Assert.Equal(1, AiMaxPerformanceProfile.DiscoverEffectiveEfficiencyClasses(store, Ai, 1));
            // Hybrid CPU (2 hardware classes + Windows PPM class 2 exposed): widens cleanly to 3
            Assert.Equal(3, AiMaxPerformanceProfile.DiscoverEffectiveEfficiencyClasses(store, Ai, 2));
        }

        [Fact]
        public void SelectAiMaxRetentionAndDuplicates_PreservesCanonicalAndNeverDeletesWindowsOrOemPlans()
        {
            var plans = new List<PowerPlanItem>
            {
                new() { Guid = PowerPlanEngine.BalancedGuid, Name = "Balanced", IsInstalled = true, IsBuiltin = true, IsErrorOptimizerOwned = false },
                new() { Guid = "99999999-1111-1111-1111-111111111111", Name = "OEM Gaming Performance", IsInstalled = true, IsBuiltin = false, IsErrorOptimizerOwned = false },
                new() { Guid = "bbbbbbbb-2222-2222-2222-222222222222", Name = "Error Optimizer AI — Max Performance", PlanType = "AI_MAX_PERFORMANCE", IsInstalled = true, IsActive = true, IsErrorOptimizerOwned = true },
                new() { Guid = PowerPlanEngine.AI_MAX_PERF_GUID_STR, Name = "Error Optimizer AI — Max Performance", PlanType = "AI_MAX_PERFORMANCE", IsInstalled = true, IsErrorOptimizerOwned = true },
            };

            var (retained, duplicates) = PowerPlanEngine.SelectAiMaxRetentionAndDuplicates(plans);

            Assert.NotNull(retained);
            Assert.Equal(PowerPlanEngine.AI_MAX_PERF_GUID_STR, retained!.Guid);
            var dup = Assert.Single(duplicates);
            Assert.Equal("bbbbbbbb-2222-2222-2222-222222222222", dup.Guid);
        }

        [Fact]
        public void SelectBaseSchemeCandidates_HandlesModernStandbyAndMissingBuiltinPlans()
        {
            // OEM image missing Windows Balanced & High Performance completely -> falls back cleanly to installed OEM scheme
            var oemOnlyPlans = new List<PowerPlanItem>
            {
                new() { Guid = "aaaa0000-0000-0000-0000-000000000001", Name = "OEM Default", IsInstalled = true, IsActive = true, IsErrorOptimizerOwned = false },
                new() { Guid = PowerPlanEngine.BalancedGuid, Name = "Balanced", IsInstalled = false }
            };

            var oemCandidates = PowerPlanEngine.SelectBaseSchemeCandidates(oemOnlyPlans, PowerPlanEngine.BalancedGuid, isModernStandby: true, isLaptop: true);
            Assert.Equal(new[] { "aaaa0000-0000-0000-0000-000000000001" }, oemCandidates);

            // Desktop S3 with Ultimate + High + Balanced -> prefers Ultimate, High, then Balanced
            var desktopPlans = new List<PowerPlanItem>
            {
                new() { Guid = PowerPlanEngine.BalancedGuid, Name = "Balanced", IsInstalled = true, IsActive = true },
                new() { Guid = PowerPlanEngine.HighPerformanceGuid, Name = "High performance", IsInstalled = true },
                new() { Guid = PowerPlanEngine.UltimatePerformanceGuid, Name = "Ultimate Performance", IsInstalled = true }
            };
            var desktopCandidates = PowerPlanEngine.SelectBaseSchemeCandidates(desktopPlans, null, isModernStandby: false, isLaptop: false);
            Assert.Equal(PowerPlanEngine.UltimatePerformanceGuid, desktopCandidates[0]);
            Assert.Equal(PowerPlanEngine.HighPerformanceGuid, desktopCandidates[1]);
            Assert.Equal(PowerPlanEngine.BalancedGuid, desktopCandidates[2]);
        }

        [Fact]
        public async Task PlatformConstrainedCoreParking_ReportsExplicitPlatformLimit_AndRemainsIdempotent()
        {
            var spec = AiMaxPerformanceProfile.Build(2);
            var store = new MockStore { EnforceDeclaredMax = true };
            store.Seed(Ai, spec, 48, 48);
            var parkingClass0 = Named(spec, "Core Parking Minimum Cores");
            store.DeclaredMax[parkingClass0.Setting] = 48;

            // 1. Initial apply from non-48 baseline on Class 0 (e.g. 4% Balanced default) while Class 1 accepts 100%
            store.Set(Ai, parkingClass0.Setting, 4, 4);
            var items1 = await Apply(store, spec);
            var c0 = items1.Single(i => i.Name == "Core Parking Minimum Cores");
            var c1 = items1.Single(i => i.Name == "Core Parking Minimum Cores (Efficiency Class 1)");

            Assert.Equal(100u, c0.TargetAC);
            Assert.Equal(48u, c0.CurrentAC);
            Assert.Equal(48u, c0.CurrentDC);
            Assert.False(c0.Verified);
            Assert.True(c0.PlatformConstrained);
            Assert.Equal("APPLIED_WITH_PLATFORM_LIMIT", c0.Status);
            Assert.Contains("Applied with Platform Limit", c0.Description);
            Assert.True(c1.Verified);
            Assert.Equal(100u, c1.CurrentAC);

            var op = new PowerPlanOperationResult { Success = true, Verified = true, ActiveSchemeName = "AI Max" };
            PowerPlanEngine.FinalizePlanSettingsVerification(op, items1, PowerPlanEngine.BalancedGuid, isModernStandby: false, "AI Max Performance");
            Assert.Equal("PLATFORM_CONSTRAINED", op.ActivationStatus);
            Assert.Equal(1, op.SettingsPlatformConstrained);
            Assert.Equal(0, op.SettingsFailed);
            Assert.Single(op.PlatformConstrainedSettingNames);
            Assert.Contains("Max=48%", op.PlatformConstrainedSettingNames[0]);

            // 2. Repeated apply stays idempotent (AlreadyOptimized, no unnecessary scheme reactivation)
            int actsBefore = store.Activations;
            var items2 = await Apply(store, spec);
            var c0Repeat = items2.Single(i => i.Name == "Core Parking Minimum Cores");
            Assert.Equal(actsBefore, store.Activations);
            Assert.True(c0Repeat.AlreadyOptimized);
            Assert.True(c0Repeat.PlatformConstrained);
            Assert.Equal("APPLIED_WITH_PLATFORM_LIMIT", c0Repeat.Status);
        }
    }
}
