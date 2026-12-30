#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Power;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>Mocked Windows power policy; nothing here touches the real power plans.</summary>
    public class AiMaxPerformanceProfileTests
    {
        private static readonly Guid Ai = new("a1b00003-e0e0-4000-8000-000000000001");
        private static readonly Guid Ultimate = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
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
        [InlineData("Minimum Processor State", 5u, 5u)]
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
            Assert.Contains(spec, s => s.Name == "Heterogeneous Thread Scheduling Policy" && s.Ac == 5u);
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
        public void SelectAiMaxRetentionAndDuplicates_PreservesCanonicalAndMigratesLegacyWithoutDeletingWindowsOrOemPlans()
        {
            var plans = new List<PowerPlanItem>
            {
                new() { Guid = PowerPlanEngine.BalancedGuid, Name = "Balanced", IsInstalled = true, IsBuiltin = true, IsErrorOptimizerOwned = false },
                new() { Guid = "99999999-1111-1111-1111-111111111111", Name = "OEM Gaming Performance", IsInstalled = true, IsBuiltin = false, IsErrorOptimizerOwned = false },
                new() { Guid = PowerPlanEngine.LEGACY_AI_MAX_PERF_GUID_STR, Name = PowerPlanEngine.LEGACY_AI_MAX_PERF_PLAN_NAME, PlanType = "AI_MAX_PERFORMANCE", IsInstalled = true, IsActive = true, IsErrorOptimizerOwned = true },
                new() { Guid = "bbbbbbbb-2222-2222-2222-222222222222", Name = "Error Optimizer AI — Max Performance", PlanType = "AI_MAX_PERFORMANCE", IsInstalled = true, IsErrorOptimizerOwned = true },
                new() { Guid = PowerPlanEngine.AI_MAX_PERF_GUID_STR, Name = PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, PlanType = "AI_MAX_PERFORMANCE", IsInstalled = true, IsErrorOptimizerOwned = true },
            };

            var (retained, duplicates) = PowerPlanEngine.SelectAiMaxRetentionAndDuplicates(plans);

            Assert.NotNull(retained);
            Assert.Equal(PowerPlanEngine.AI_MAX_PERF_GUID_STR, retained!.Guid);
            Assert.Equal(2, duplicates.Count);
            Assert.Contains(duplicates, d => d.Guid == PowerPlanEngine.LEGACY_AI_MAX_PERF_GUID_STR);
            Assert.Contains(duplicates, d => d.Guid == "bbbbbbbb-2222-2222-2222-222222222222");
            Assert.DoesNotContain(duplicates, d => d.Guid == PowerPlanEngine.BalancedGuid || d.Guid == "99999999-1111-1111-1111-111111111111");

            // When only retired a1b00001-... exists, do NOT retain it: create a1b00003-... first and mark legacy for post-verification removal
            var legacyOnly = plans.Where(p => p.Guid != PowerPlanEngine.AI_MAX_PERF_GUID_STR && p.Guid != "bbbbbbbb-2222-2222-2222-222222222222").ToList();
            var (retainedLegacy, legacyDups) = PowerPlanEngine.SelectAiMaxRetentionAndDuplicates(legacyOnly);
            Assert.Null(retainedLegacy);
            Assert.Single(legacyDups);
            Assert.Equal(PowerPlanEngine.LEGACY_AI_MAX_PERF_GUID_STR, legacyDups[0].Guid);
        }

        [Fact]
        public void SelectBaseSchemeCandidates_HandlesModernStandbyUltimateTemplateAndMissingBuiltinPlans()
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

            // ERROR AI MAX PERFORMANCE ALWAYS prioritizes Windows Ultimate Performance template even on Modern Standby / Laptop
            var modernStandbyCandidates = PowerPlanEngine.SelectBaseSchemeCandidates(
                oemOnlyPlans, PowerPlanEngine.UltimatePerformanceGuid, isModernStandby: true, isLaptop: true, preferUltimateTemplate: true);
            Assert.Equal(PowerPlanEngine.UltimatePerformanceGuid, modernStandbyCandidates[0]);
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

        private sealed class FakePowerPlanBackend : IPowerPlanBackend, IDisposable
        {
            private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "eo_aimax_test_" + Guid.NewGuid().ToString("N"));
            public MockStore Store { get; } = new();
            public Dictionary<Guid, (string Name, string Desc)> Schemes { get; } = new();
            public HashSet<Guid> DuplicatableTemplates { get; } = new() { Ultimate, Balanced };
            public Dictionary<string, PowerPlanOwnershipRecord> OwnershipRecords { get; } = new(StringComparer.OrdinalIgnoreCase);
            public StartupPowerPlanConfig StartupConfig { get; set; } = new();
            public string? BaselineSchemeGuid { get; set; }
            public bool AiEnabled { get; set; } = true;
            public bool PowerPlanFeatureEnabled { get; set; } = true;
            public bool PowerPlanPolicyEnabled { get; set; } = true;
            public (bool Blocked, string Reason) SafetyResult { get; set; } = (false, string.Empty);
            public AiMaxHostContext HostContext { get; set; } = new(
                CpuName: "Test Hybrid CPU",
                PhysicalCores: 8,
                RamTotalGb: 32,
                CpuVendor: "Intel",
                HasHybridArchitecture: true,
                IsLaptop: true,
                IsModernStandby: true,
                EfficiencyClassCount: 2,
                IsOnAcPower: true,
                HasHeavyWorkload: false);
            public List<(Guid Base, Guid? Desired)> DuplicationCalls { get; } = new();
            public List<Guid> DeletedSchemes { get; } = new();

            public FakePowerPlanBackend()
            {
                Directory.CreateDirectory(_tempDir);
                Schemes[Balanced] = ("Balanced", "Windows Balanced");
                Store.Active = Balanced;
            }

            public void SeedDefaultsForScheme(Guid scheme, uint initialVal = 48)
            {
                var spec = AiMaxPerformanceProfile.Build(2);
                Store.Seed(scheme, spec, initialVal, initialVal);
                // Seed Class 2 probe too if hybrid
                Store.Set(scheme, AiMaxPerformanceProfile.ForClass(new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"), 2), 5, 5);
                var spec3 = AiMaxPerformanceProfile.Build(3);
                foreach (var s in spec3.Where(x => x.EfficiencyClass == 2))
                    Store.Set(scheme, s.Setting, initialVal, initialVal);
            }

            public void DemandMutation(string action) { }
            public (Guid Guid, string Name) GetActiveScheme() =>
                Schemes.TryGetValue(Store.Active, out var info) ? (Store.Active, info.Name) : (Store.Active, "Unknown");
            public List<(Guid Guid, string Name, string Description)> EnumerateSchemes(CancellationToken ct) =>
                Schemes.Select(kv => (kv.Key, kv.Value.Name, kv.Value.Desc)).ToList();
            public bool SchemeExists(Guid schemeGuid) => Schemes.ContainsKey(schemeGuid);
            public bool IsSchemeReadable(Guid schemeGuid) => Schemes.ContainsKey(schemeGuid);

            public Task<(bool Success, Guid CreatedGuid, int? ExitCode, string? StdErr)> DuplicateSchemeAsync(Guid baseSchemeGuid, Guid? desiredGuid, CancellationToken ct)
            {
                DuplicationCalls.Add((baseSchemeGuid, desiredGuid));
                if (!Schemes.ContainsKey(baseSchemeGuid) && !DuplicatableTemplates.Contains(baseSchemeGuid))
                    return Task.FromResult((false, Guid.Empty, (int?)1, (string?)"Base template unavailable"));

                Guid created = desiredGuid.HasValue && desiredGuid.Value != Guid.Empty ? desiredGuid.Value : Guid.NewGuid();
                Schemes[created] = ("Duplicated Plan", "Cloned");
                SeedDefaultsForScheme(created, 48);
                return Task.FromResult((true, created, (int?)0, (string?)null));
            }

            public Task<(bool Activated, uint Win32Error, int? PowercfgExitCode, string? PowercfgStdErr)> ActivateSchemeAsync(Guid targetGuid, CancellationToken ct)
            {
                if (!Schemes.ContainsKey(targetGuid))
                    return Task.FromResult((false, 2u, (int?)1, (string?)"Not found"));
                bool ok = Store.Activate(targetGuid);
                return Task.FromResult((ok, ok ? 0u : 1u, (int?)(ok ? 0 : 1), (string?)null));
            }

            public Task SetSchemeMetadataAsync(Guid schemeGuid, string name, string desc, CancellationToken ct)
            {
                if (Schemes.ContainsKey(schemeGuid)) Schemes[schemeGuid] = (name, desc);
                return Task.CompletedTask;
            }

            public Task DeleteSchemeAsync(Guid schemeGuid, CancellationToken ct)
            {
                if (Schemes.Remove(schemeGuid)) DeletedSchemes.Add(schemeGuid);
                return Task.CompletedTask;
            }

            public IPowerSettingStore GetSettingStore(PowerPlanEngine engine) => Store;
            public Dictionary<string, PowerPlanOwnershipRecord> GetOwnershipRecords() => new(OwnershipRecords, StringComparer.OrdinalIgnoreCase);
            public void SaveOwnershipRecord(PowerPlanOwnershipRecord record) => OwnershipRecords[PowerPlanEngine.NormalizeGuid(record.Guid)] = record;
            public void RemoveOwnershipRecord(string normGuid) => OwnershipRecords.Remove(PowerPlanEngine.NormalizeGuid(normGuid));
            public StartupPowerPlanConfig GetStartupConfig() => new()
            {
                StartupPowerPlanGuid = StartupConfig.StartupPowerPlanGuid,
                StartupPowerPlanName = StartupConfig.StartupPowerPlanName,
                AutoEnableOnStartup = StartupConfig.AutoEnableOnStartup,
                ContinuousEnforcement = StartupConfig.ContinuousEnforcement,
                LastStartupExecutionResult = StartupConfig.LastStartupExecutionResult,
                LastStartupExecutionMessage = StartupConfig.LastStartupExecutionMessage,
                LastStartupExecutionTime = StartupConfig.LastStartupExecutionTime
            };
            public void SaveStartupConfig(StartupPowerPlanConfig config) => StartupConfig = config;
            public string? LoadBaselineSchemeGuid() => BaselineSchemeGuid;
            public void SaveBaselineScheme(string normGuid, string name) => BaselineSchemeGuid = normGuid;
            public string GetAiMaxSnapshotPath() => Path.Combine(_tempDir, "ai_max_rollback.json");
            public (bool AiEnabled, bool PowerPlanFeatureEnabled, bool PowerPlanPolicyEnabled) GetAiPolicyState() =>
                (AiEnabled, PowerPlanFeatureEnabled, PowerPlanPolicyEnabled);
            public (bool Blocked, string Reason) EvaluatePowerPlanSafety() => SafetyResult;
            public AiMaxHostContext GetHostContext() => HostContext;
            public int? CountParkedProcessors() => 0;
            public void PopulateSchemeSettings(PowerPlanItem plan) { }
            public void Dispose() { try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { } }
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_ClonesUltimatePerformance_EnforcesCoreUnparkingAcDc_AndReusesIdempotently()
        {
            using var backend = new FakePowerPlanBackend();
            var engine = new PowerPlanEngine(backend, backend.Store);

            var res1 = await engine.CreateOrGetAiMaxPerformancePlanAsync();

            Assert.True(res1.Success, res1.Message);
            Assert.True(res1.Verified, res1.Message);
            Assert.Equal(PowerPlanEngine.AI_MAX_PERF_GUID_STR, res1.ActiveSchemeGuid);
            Assert.Equal(PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, res1.ActiveSchemeName);
            Assert.Equal(PowerPlanEngine.UltimatePerformanceGuid, res1.BaseSchemeUsed);
            Assert.Single(backend.DuplicationCalls);
            Assert.Equal((Ultimate, Ai), backend.DuplicationCalls[0]);

            // Mandatory CPU Core Unparking AC=100, DC=100 read back for 0cc5b647 & ea062031
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMAXCORES));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, AiMaxPerformanceProfile.ForClass(PowerPlanEngine.GUID_CPMINCORES, 1)));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, AiMaxPerformanceProfile.ForClass(PowerPlanEngine.GUID_CPMAXCORES, 1)));

            // Repeated call reuses dedicated plan with zero extra duplications or writes
            int writesBefore = backend.Store.Writes;
            var res2 = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.True(res2.Success);
            Assert.True(res2.Verified);
            Assert.Single(backend.DuplicationCalls);
            Assert.Equal(writesBefore, backend.Store.Writes);
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_MigratesLegacyPlan_OnlyDeletesLegacyAfterVerification()
        {
            using var backend = new FakePowerPlanBackend();
            var legacyGuid = PowerPlanEngine.LEGACY_AI_MAX_PERF_GUID;
            var oemGuid = new Guid("99999999-1111-1111-1111-111111111111");
            backend.Schemes[legacyGuid] = (PowerPlanEngine.LEGACY_AI_MAX_PERF_PLAN_NAME, "Old plan");
            backend.Schemes[oemGuid] = ("OEM Gaming", "Vendor plan");
            backend.BaselineSchemeGuid = PowerPlanEngine.BalancedGuid;
            backend.Store.Active = legacyGuid;
            var engine = new PowerPlanEngine(backend, backend.Store);

            // 1. If mandatory Core Unparking fails verification, retired legacy plan MUST NOT be deleted
            backend.Store.Overridden.Add(PowerPlanEngine.GUID_CPMINCORES);
            var failedRes = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.False(failedRes.Success);
            Assert.False(failedRes.Verified);
            Assert.Contains(legacyGuid, backend.Schemes.Keys);
            Assert.Empty(backend.DeletedSchemes);

            // 2. Once verification succeeds, legacy a1b00001-... is deleted while Balanced & OEM remain untouched
            backend.Store.Overridden.Remove(PowerPlanEngine.GUID_CPMINCORES);
            var okRes = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.True(okRes.Success, okRes.Message);
            Assert.True(okRes.Verified);
            Assert.False(backend.Schemes.ContainsKey(legacyGuid));
            Assert.Contains(legacyGuid, backend.DeletedSchemes);
            Assert.True(backend.Schemes.ContainsKey(Balanced));
            Assert.True(backend.Schemes.ContainsKey(oemGuid));
            Assert.Equal(Ai, backend.Store.Active);
        }

        [Fact]
        public async Task StartupSwitchReconciliationAndRollback_WorkEndToEndWithoutHostMutations()
        {
            using var backend = new FakePowerPlanBackend();
            var engine = new PowerPlanEngine(backend, backend.Store);

            // 1. Enable AI Max Performance from Balanced
            var enableRes = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.True(enableRes.Success && enableRes.Verified);
            engine.StopBackgroundEnforcement("Test deterministic tick control");

            // 2. Simulate external plan switch + drifted Core Parking values -> governor reconciles cleanly
            backend.Store.Activate(Balanced);
            backend.Store.Set(Ai, PowerPlanEngine.GUID_CPMINCORES, 48, 48);
            backend.Store.Set(Ai, PowerPlanEngine.GUID_CPMAXCORES, 50, 50);
            bool keepRunning = await engine.ReconcileGovernorTickAsync();
            Assert.True(keepRunning);
            Assert.Equal(Ai, backend.Store.Active);
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMAXCORES));

            // 3. Subsequent governor tick performs ZERO redundant writes when nothing drifted
            int writesAfterSync = backend.Store.Writes;
            int activationsAfterSync = backend.Store.Activations;
            await engine.ReconcileGovernorTickAsync();
            Assert.Equal(writesAfterSync, backend.Store.Writes);
            Assert.Equal(activationsAfterSync, backend.Store.Activations);

            // 4. Simulate startup with drifted DC core parking -> startup reconciles cleanly
            backend.Store.Set(Ai, PowerPlanEngine.GUID_CPMINCORES, 100, 25);
            backend.StartupConfig.AutoEnableOnStartup = true;
            backend.StartupConfig.StartupPowerPlanGuid = PowerPlanEngine.AI_MAX_PERF_GUID_STR;
            var startupAuto = await engine.InitializeStartupAutoApplyAsync();
            Assert.True(startupAuto.Success && startupAuto.Verified);
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));

            var startupSummary = await engine.ExecuteStartupPowerOptimizationAsync();
            Assert.NotEqual("FAILED", startupSummary.Status);

            // 5. Disable / Rollback restores Balanced and previous scheme settings
            var rollbackRes = await engine.RestorePreviousPowerPlanAsync();
            Assert.True(rollbackRes.Success && rollbackRes.Verified);
            Assert.Equal(Balanced, backend.Store.Active);
            Assert.Equal((48u, 48u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.False(File.Exists(backend.GetAiMaxSnapshotPath()));
        }

        [Fact]
        public async Task ExecuteStartupPowerOptimization_HonorsSafetyBlockAndManualUserLock()
        {
            using var backend = new FakePowerPlanBackend
            {
                SafetyResult = (true, "Protected by SafetyKernel policy")
            };
            var engine = new PowerPlanEngine(backend, backend.Store);

            var blockedSummary = await engine.ExecuteStartupPowerOptimizationAsync();
            Assert.Equal(1, blockedSummary.Blocked);
            Assert.Equal(Balanced, backend.Store.Active);
            Assert.Empty(backend.DuplicationCalls);

            // Unblock SafetyKernel, set explicit USER_REQUEST lock on Balanced -> respected cleanly
            backend.SafetyResult = (false, string.Empty);
            await engine.ApplyPowerPlanAsync(PowerPlanEngine.BalancedGuid, PowerPlanChangeSource.USER_REQUEST);
            var lockedSummary = await engine.ExecuteStartupPowerOptimizationAsync();
            Assert.Equal(Balanced, backend.Store.Active);
            Assert.Empty(backend.DuplicationCalls);
            Assert.Contains("Respected explicit manual user", lockedSummary.Summary);
            engine.StopBackgroundEnforcement("Test cleanup");
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_SucceedsWithPlatformLimit_WhenClass0CoreParkingCappedAt48Percent()
        {
            using var backend = new FakePowerPlanBackend();
            var spec = AiMaxPerformanceProfile.Build(2);
            backend.Store.EnforceDeclaredMax = true;
            backend.Store.Seed(Ultimate, spec, 50, 50);
            backend.Store.DeclaredMax[PowerPlanEngine.GUID_CPMINCORES] = 48;

            var engine = new PowerPlanEngine(backend, backend.Store);
            var res = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            engine.StopBackgroundEnforcement("Test cleanup");

            Assert.True(res.Success, res.Message);
            Assert.True(res.Verified, res.Message);
            Assert.Equal("PLATFORM_CONSTRAINED", res.ActivationStatus);
            Assert.Equal(1, res.SettingsPlatformConstrained);
            Assert.Equal(0, res.SettingsFailed);
            Assert.Equal((48u, 48u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, AiMaxPerformanceProfile.ForClass(PowerPlanEngine.GUID_CPMINCORES, 1)));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMAXCORES));
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_ModernStandbyUnsupportedCoreParking_ActivatesCleanly_WhileNonModernStandbyRejectsUnsupported()
        {
            var s0ixSpec = AiMaxPerformanceProfile.Build(1)
                .Where(s => s.Setting != PowerPlanEngine.GUID_CPMINCORES && s.Setting != PowerPlanEngine.GUID_CPMAXCORES)
                .ToList();

            using var s0ixBackend = new FakePowerPlanBackend();
            s0ixBackend.Schemes[Ai] = (PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, "Pre-seeded S0ix");
            s0ixBackend.Store.Seed(Ai, s0ixSpec, 50, 50);
            s0ixBackend.HostContext = s0ixBackend.HostContext with { IsModernStandby = true };

            var s0ixEngine = new PowerPlanEngine(s0ixBackend, s0ixBackend.Store);
            var s0ixRes = await s0ixEngine.CreateOrGetAiMaxPerformancePlanAsync();
            s0ixEngine.StopBackgroundEnforcement("Test cleanup");

            Assert.True(s0ixRes.Success, s0ixRes.Message);
            Assert.True(s0ixRes.ActiveSchemeVerified, s0ixRes.Message);
            Assert.Equal(Ai, s0ixBackend.Store.Active);

            using var s3Backend = new FakePowerPlanBackend();
            s3Backend.Schemes[Ai] = (PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, "Pre-seeded S3 without core parking");
            s3Backend.Store.Seed(Ai, s0ixSpec, 50, 50);
            s3Backend.HostContext = s3Backend.HostContext with { IsModernStandby = false };

            var s3Engine = new PowerPlanEngine(s3Backend, s3Backend.Store);
            var s3Res = await s3Engine.CreateOrGetAiMaxPerformancePlanAsync();
            s3Engine.StopBackgroundEnforcement("Test cleanup");

            Assert.False(s3Res.Success);
            Assert.False(s3Res.Verified);
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_ModernStandbyS0ixZeroOverriddenCoreParking_SucceedsPartiallyWhileReportingExplicitDiagnostic()
        {
            using var s0ixBackend = new FakePowerPlanBackend();
            s0ixBackend.HostContext = s0ixBackend.HostContext with
            {
                IsLaptop = true,
                IsModernStandby = true
            };
            s0ixBackend.Schemes[Ai] = (PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, "Pre-seeded S0ix");
            s0ixBackend.SeedDefaultsForScheme(Ai, 0);
            s0ixBackend.Store.Overridden.Add(PowerPlanEngine.GUID_CPMINCORES);
            s0ixBackend.Store.Overridden.Add(AiMaxPerformanceProfile.ForClass(PowerPlanEngine.GUID_CPMINCORES, 1));

            var engine = new PowerPlanEngine(s0ixBackend, s0ixBackend.Store);
            var res = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            engine.StopBackgroundEnforcement("Test cleanup");

            Assert.True(res.Success, res.Message);
            Assert.True(res.ActiveSchemeVerified, res.Message);
            var c0 = res.VerifiedSettings.Single(s => s.SettingGuid == PowerPlanEngine.GUID_CPMINCORES);
            Assert.False(c0.Supported);
            Assert.Equal(0u, c0.CurrentAC);
            Assert.Equal(0u, c0.CurrentDC);
            Assert.Contains("Modern Standby (S0ix)", c0.Description);
        }

        [Fact]
        public async Task CreateOrGetAiMaxPerformancePlan_DesktopAcVerified_AcceptsDesktopWithoutBatteryDcFailure()
        {
            using var desktopBackend = new FakePowerPlanBackend();
            desktopBackend.HostContext = desktopBackend.HostContext with
            {
                IsLaptop = false,
                IsModernStandby = false,
                HasHybridArchitecture = false,
                EfficiencyClassCount = 1
            };

            var desktopSpec = AiMaxPerformanceProfile.Build(1);
            desktopBackend.Schemes[Ai] = (PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, "Desktop S3");
            desktopBackend.Store.Seed(Ai, desktopSpec, 50, 50);

            var engine = new PowerPlanEngine(desktopBackend, desktopBackend.Store);
            var res = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            engine.StopBackgroundEnforcement("Test cleanup");

            Assert.True(res.Success, res.Message);
            Assert.True(res.Verified, res.Message);
            Assert.Equal(Ai, desktopBackend.Store.Active);
            Assert.Equal((100u, 100u), desktopBackend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
        }

        [Fact]
        public async Task ReconcileGovernorTick_RespectsBiosSafeAspmOwnership_AndPreservesAspmDuringDriftReconciliation()
        {
            using var backend = new FakePowerPlanBackend();
            var engine = new PowerPlanEngine(backend, backend.Store);

            var enableRes = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.True(enableRes.Success && enableRes.Verified);
            engine.StopBackgroundEnforcement("Deterministic tick control");

            // Simulate BiosSafe / rollback changing GUID_ASPM AC to 1
            backend.Store.Set(Ai, PowerPlanEngine.GUID_ASPM, 1u, 1u);
            int writesBefore = backend.Store.Writes;
            bool keepRunning = await engine.ReconcileGovernorTickAsync();
            Assert.True(keepRunning);
            Assert.Equal(writesBefore, backend.Store.Writes);
            Assert.Equal((1u, 1u), backend.Store.Get(Ai, PowerPlanEngine.GUID_ASPM));

            // Simulate non-ASPM drift (CPMINCORES) -> governor reconciles core parking while keeping BiosSafe-owned ASPM untouched
            backend.Store.Set(Ai, PowerPlanEngine.GUID_CPMINCORES, 48u, 48u);
            keepRunning = await engine.ReconcileGovernorTickAsync();
            Assert.True(keepRunning);
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.Equal((1u, 1u), backend.Store.Get(Ai, PowerPlanEngine.GUID_ASPM));
        }

        [Fact]
        public async Task DisplayAndSleepNever_ArePreservedAcrossApplyGovernorTicksRestartAndAcDcTransitions()
        {
            using var backend = new FakePowerPlanBackend();
            var engine = new PowerPlanEngine(backend, backend.Store);

            // Seed non-zero Windows defaults before enabling AI Max (15m/5m display, 0/15m sleep)
            var spec = AiMaxPerformanceProfile.Build(backend.HostContext.EfficiencyClassCount);
            backend.SeedDefaultsForScheme(Ai, 48);
            backend.Schemes[Ai] = (PowerPlanEngine.AI_MAX_PERF_PLAN_NAME, "Pre-seeded");
            backend.Store.Set(Ai, PowerPlanEngine.GUID_VIDEOIDLE, 900u, 300u);
            backend.Store.Set(Ai, PowerPlanEngine.GUID_STANDBYIDLE, 0u, 900u);

            var res = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            engine.StopBackgroundEnforcement("Deterministic tick control");

            Assert.True(res.Success && res.Verified, res.Message);
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_VIDEOIDLE));
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_STANDBYIDLE));
            Assert.Equal((0u, 0u), (Named(spec, "Turn Off Display After").Ac, Named(spec, "Turn Off Display After").Dc));
            Assert.Equal((0u, 0u), (Named(spec, "Sleep After").Ac, Named(spec, "Sleep After").Dc));

            // Simulate Windows / OEM / AC-DC transition resetting Display & Sleep away from Never
            backend.Store.Set(Ai, PowerPlanEngine.GUID_VIDEOIDLE, 900u, 300u);
            backend.Store.Set(Ai, PowerPlanEngine.GUID_STANDBYIDLE, 600u, 900u);
            bool keepRunning = await engine.ReconcileGovernorTickAsync();
            Assert.True(keepRunning);
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_VIDEOIDLE));
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_STANDBYIDLE));

            // Subsequent tick does zero writes when Display/Sleep remain Never
            int writesAfterFix = backend.Store.Writes;
            await engine.ReconcileGovernorTickAsync();
            Assert.Equal(writesAfterFix, backend.Store.Writes);

            // Restart re-apply preserves Display=Never, Sleep=Never and 100% Core Unparking
            var startupRes = await engine.InitializeStartupAutoApplyAsync();
            engine.StopBackgroundEnforcement("Test cleanup");
            Assert.True(startupRes.Success && startupRes.Verified, startupRes.Message);
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_VIDEOIDLE));
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_STANDBYIDLE));
            Assert.Equal((100u, 100u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
        }

        [Fact]
        public async Task ReconcileGovernorTick_DoesNotLoopOnFirmwareBlockedSetting_AndHonorsUserSwitchAndRestore()
        {
            using var backend = new FakePowerPlanBackend();
            var engine = new PowerPlanEngine(backend, backend.Store);

            var enableRes = await engine.CreateOrGetAiMaxPerformancePlanAsync();
            Assert.True(enableRes.Success && enableRes.Verified);
            engine.StopBackgroundEnforcement("Deterministic tick control");

            // Firmware overrides VIDEOIDLE back to 300s (non-clamped OEM override)
            backend.Store.Set(Ai, PowerPlanEngine.GUID_VIDEOIDLE, 300u, 300u);
            backend.Store.Overridden.Add(PowerPlanEngine.GUID_VIDEOIDLE);

            // First tick tries once and records blocked state
            await engine.ReconcileGovernorTickAsync();
            int writesAfterBlockedTick = backend.Store.Writes;

            // Second tick performs zero redundant writes while blocked value hasn't changed
            await engine.ReconcileGovernorTickAsync();
            Assert.Equal(writesAfterBlockedTick, backend.Store.Writes);
            backend.Store.Overridden.Remove(PowerPlanEngine.GUID_VIDEOIDLE);

            // Manual switch to Balanced clears governor startup flag and keeps Balanced active across ticks
            var swRes = await engine.ApplyPowerPlanAsync(Balanced.ToString("D"), PowerPlanChangeSource.USER_REQUEST);
            Assert.True(swRes.Success && swRes.Verified);
            Assert.False(engine.GetStartupConfig().AutoEnableOnStartup);
            Assert.False(engine.IsBackgroundEnforcementRunning);

            await engine.ReconcileGovernorTickAsync();
            Assert.Equal(Balanced, backend.Store.Active);

            // Clicking Activate on AI_MAX_PERF_GUID via USER_REQUEST clears manual Balanced lock & reconciles fully
            var reactivateRes = await engine.ApplyPowerPlanAsync(PowerPlanEngine.AI_MAX_PERF_GUID_STR, PowerPlanChangeSource.USER_REQUEST);
            engine.StopBackgroundEnforcement("Test cleanup");
            Assert.True(reactivateRes.Success && reactivateRes.Verified);
            Assert.Equal(Ai, backend.Store.Active);
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_VIDEOIDLE));
            Assert.Equal((0u, 0u), backend.Store.Get(Ai, PowerPlanEngine.GUID_STANDBYIDLE));

            // RestoreBalancedPlanAsync also restores previous settings snapshot cleanly
            var restoreRes = await engine.RestoreBalancedPlanAsync();
            Assert.True(restoreRes.Success && restoreRes.Verified);
            Assert.Equal(Balanced, backend.Store.Active);
            Assert.Equal((48u, 48u), backend.Store.Get(Ai, PowerPlanEngine.GUID_CPMINCORES));
            Assert.False(File.Exists(backend.GetAiMaxSnapshotPath()));
        }
    }
}
