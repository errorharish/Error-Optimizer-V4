#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using V4EligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Phase 2 hardware-aware adaptive strategy. All device profiles are generated in-memory; nothing here
    /// queries, mutates, executes on or benchmarks the host machine.
    /// </summary>
    public sealed class AdaptiveStrategyEngineTests
    {
        private const long GiB = 1024L * 1024 * 1024;
        private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        private static readonly string[] HybridIds = { "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY", "TUNE_CORE_CPU_HYBRID_PCORE_ROUTING", "TUNE_CPU_INTEL_THREAD_DIRECTOR" };
        private static readonly string[] X3dIds = { "TUNE_CPU_AMD_3D_VCACHE" };
        private static readonly string[] EliminatedGovernedIds = { "TUNE_GPU_NVIDIA_POWERMIZER", "TUNE_STORAGE_SSD_PREFETCH_DISABLE", "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK", "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION" };
        // Phase 5/6.1: TcpAckFrequency candidates are ownership-denied (Ambiguous); only creative render I/O stays workload-only.
        private static readonly string[] WorkloadOnlyIds = { "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY" };

        private static RuntimeConditionsSample Ac() => new() { AcLineStatus = 1, BatteryLifePercent = 255, AvailablePhysicalBytes = 6 * GiB, MemoryLoadPercent = 55, ProcessorFrequencyLimited = false };

        private static AdaptiveDeviceProfile Device(Action<HardwareSnapshot>? hw = null, RuntimeConditionsSample? rt = null, long revision = 1)
        {
            var ctx = new DeviceOsContextSnapshot { BuildNumber = 0, IsElevated = true };
            var snap = UniversalAdaptiveHardwareProfileTests.NewAttributedSnapshot(hw);
            return new AdaptiveDeviceProfile
            {
                Revision = revision,
                Hardware = UniversalHardwareProfileBuilder.Build(snap, ctx),
                Runtime = UniversalHardwareProfileProvider.BuildRuntime(rt ?? Ac(), ctx, Now)
            };
        }

        private static AdaptiveStrategyPlan Plan(AdaptiveDeviceProfile d, AdaptiveWorkloadClass? w = AdaptiveWorkloadClass.Gaming) => AdaptiveStrategyEngine.Evaluate(d, w);

        private static StrategyVerdict V(AdaptiveStrategyPlan p, string id) => p.Get(id).Verdict;

        private static void SetCpu(HardwareSnapshot s, string vendor, bool hybrid, bool asymmetricL3, int physical = 8)
        {
            s.Cpu.VendorIdentifier = vendor;
            s.Cpu.PhysicalCores = physical;
            s.Cpu.LogicalProcessors = physical * 2;
            s.Cpu.IsHybridCpu = hybrid;
            s.Cpu.PerformanceCores = hybrid ? physical / 2 : 0;
            s.Cpu.EfficientCores = hybrid ? physical - physical / 2 : 0;
            s.Cpu.L3CacheSizesBytes = asymmetricL3 ? new List<long> { 96L << 20, 32L << 20 } : new List<long> { 32L << 20 };
        }

        // ── RAM ─────────────────────────────────────────────────────────────

        [Fact]
        public void Ram_ArbitraryCapacitiesAndSpeeds_DoNotByThemselvesChangeTheStrategy()
        {
            var baseline = Plan(Device());
            var rng = new Random(4242);
            for (int i = 0; i < 60; i++)
            {
                double gb = Math.Round(0.5 + rng.NextDouble() * 4096, 2);
                int modules = rng.Next(1, 17);
                int speed = rng.Next(800, 12000);
                var plan = Plan(Device(s =>
                {
                    s.Memory.InstalledPhysicalGb = gb;
                    s.Memory.UsablePhysicalGb = gb;
                    s.Memory.SpeedMhz = speed;
                    s.Memory.DimmCount = modules;
                    s.Memory.Modules = Enumerable.Range(0, modules).Select(m => new MemoryModuleSnapshot { DeviceLocator = $"M{m}", CapacityBytes = (long)(gb * GiB / modules), SpeedMts = speed, ConfiguredSpeedMts = speed, SmbiosMemoryType = 0x22 }).ToList();
                }));

                // No rule has a RAM-capacity threshold, so the strategy must be identical: identical strategies are only
                // justified because nothing relevant differs.
                Assert.Empty(AdaptiveStrategyEngine.DiffVerdicts(baseline, plan));
            }
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(double.NaN)]
        [InlineData(-1.0)]
        public void Ram_InvalidCapacity_DefersOnlyMemoryEvidenceCandidates(double gb)
        {
            var baseline = Plan(Device());
            var plan = Plan(Device(s => { s.Memory.InstalledPhysicalGb = gb; s.Memory.UsablePhysicalGb = gb; }));
            var diff = AdaptiveStrategyEngine.DiffVerdicts(baseline, plan);

            Assert.Equal(new[] { "TUNE_CORE_MEM_STANDBY_CACHE_PRESSURE_RELIEF", "TUNE_CORE_MEMORY_STANDBY_DYNAMIC_PRESSURE_RELIEF", "TUNE_STANDBY_CACHE_PURGE" }.OrderBy(x => x), diff.OrderBy(x => x));
            Assert.All(diff, id => Assert.Equal(StrategyVerdict.Indeterminate, V(plan, id)));
        }

        [Fact]
        public void Ram_MissingRuntimeMemoryEvidence_DefersPressureCandidates()
        {
            var plan = Plan(Device(rt: new RuntimeConditionsSample { AcLineStatus = 1 }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(plan, "TUNE_STANDBY_CACHE_PURGE"));
            Assert.Equal(StrategyVerdict.Recommend, V(Plan(Device()), "TUNE_STANDBY_CACHE_PURGE"));
        }

        // ── CPU ─────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("GenuineIntel", true, false, StrategyVerdict.Recommend, StrategyVerdict.Skip)]
        [InlineData("GenuineIntel", false, false, StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("AuthenticAMD", false, true, StrategyVerdict.Skip, StrategyVerdict.Recommend)]
        [InlineData("AuthenticAMD", false, false, StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("Qualcomm Technologies Inc", true, false, StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("NewSiliconCo", true, true, StrategyVerdict.Skip, StrategyVerdict.Skip)]
        public void Cpu_VendorAndTopology_SelectDifferentStrategies(string vendor, bool hybrid, bool asymmetricL3, StrategyVerdict expectHybrid, StrategyVerdict expectX3d)
        {
            var plan = Plan(Device(s => SetCpu(s, vendor, hybrid, asymmetricL3)));
            Assert.All(HybridIds, id => Assert.Equal(expectHybrid, V(plan, id)));
            Assert.All(X3dIds, id => Assert.Equal(expectX3d, V(plan, id)));
            if (expectHybrid == StrategyVerdict.Skip)
                Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, plan.Get(HybridIds[0]).RestrictionStatus);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(7)]
        [InlineData(13)]
        public void Cpu_ArbitraryTopologies_MatchCapabilityNotModel(int seed)
        {
            var rng = new Random(seed);
            var vendors = new[] { "GenuineIntel", "AuthenticAMD", "Qualcomm Technologies Inc", "VendorZ" };
            for (int i = 0; i < 80; i++)
            {
                string vendor = vendors[rng.Next(vendors.Length)];
                bool hybrid = rng.Next(2) == 0;
                bool asym = rng.Next(2) == 0;
                int cores = rng.Next(2, 257);
                var plan = Plan(Device(s =>
                {
                    SetCpu(s, vendor, hybrid, asym, cores);
                    s.Cpu.Name = $"Generated CPU {rng.Next()}";
                    s.Cpu.InstructionArchitecture = rng.Next(2) == 0 ? "X64" : "Arm64";
                }));
                Assert.Equal(vendor == "GenuineIntel" && hybrid ? StrategyVerdict.Recommend : StrategyVerdict.Skip, V(plan, HybridIds[0]));
                Assert.Equal(vendor == "AuthenticAMD" && asym ? StrategyVerdict.Recommend : StrategyVerdict.Skip, V(plan, X3dIds[0]));
            }
        }

        [Fact]
        public void Cpu_UnknownVendorOrInexactTopology_IsIndeterminate()
        {
            var unknownVendor = Plan(Device(s => { SetCpu(s, "", true, false); s.Cpu.Name = "Unbranded CPU"; }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(unknownVendor, HybridIds[0]));
            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, unknownVendor.Get(HybridIds[0]).RestrictionStatus);

            // A provably non-hybrid topology is a definitive Skip even when the vendor is unknown.
            var unknownVendorUniform = Plan(Device(s => { SetCpu(s, "", false, false); s.Cpu.Name = "Unbranded CPU"; }));
            Assert.Equal(StrategyVerdict.Skip, V(unknownVendorUniform, HybridIds[0]));

            var inexact = Plan(Device(s => { SetCpu(s, "GenuineIntel", true, false); s.Cpu.IsTopologyExact = false; }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(inexact, HybridIds[0]));
        }

        // ── GPU / VRAM / drivers ────────────────────────────────────────────

        private static GpuDeviceSnapshot Gpu(uint vendor, double vramGb, string driver, bool discrete = true, bool dxgi = true) => new()
        {
            Name = $"Adapter {vendor:X4}",
            VendorId = dxgi ? vendor : 0,
            PciDeviceId = dxgi ? 0x1234u : 0,
            DeviceId = $"PCI\\VEN_{vendor:X4}&DEV_1234",
            IsDiscrete = discrete,
            VramGb = vramGb,
            DriverVersion = driver,
            IsPrimary = true
        };

        [Fact]
        public void Gpu_VendorAlone_DoesNotJustifyDifferentStrategies_WhenCapabilitiesMatch()
        {
            // NVIDIA, AMD, Intel and an unknown/future vendor with the same WDDM level and VRAM receive the same strategy:
            // the vendor-specific PowerMizer candidate is a source-confirmed regression and stays skipped for every vendor.
            var plans = new uint[] { 0x10DE, 0x1002, 0x8086, 0x7A11 }
                .Select(v => Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(Gpu(v, 8, "31.0.101.5590")); })))
                .ToList();
            Assert.All(plans.Skip(1), p => Assert.Empty(AdaptiveStrategyEngine.DiffVerdicts(plans[0], p)));
            Assert.All(plans, p =>
            {
                Assert.Equal(StrategyVerdict.Skip, V(p, "TUNE_GPU_HAGS"));
                Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, p.Get("TUNE_GPU_HAGS").RestrictionStatus);
                Assert.Equal(StrategyVerdict.Recommend, V(p, "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS"));
                Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, p.Get("TUNE_GPU_NVIDIA_POWERMIZER").RestrictionStatus);
            });
        }

        [Fact]
        public void EliminatedRegressiveCandidates_AreNeverRecommended_OnAnyHardware()
        {
            var rng = new Random(5);
            for (int i = 0; i < 30; i++)
            {
                var plan = Plan(Device(s =>
                {
                    SetCpu(s, rng.Next(2) == 0 ? "AuthenticAMD" : "GenuineIntel", rng.Next(2) == 0, rng.Next(2) == 0);
                    s.Gpus.Clear(); s.Gpus.Add(Gpu(0x10DE, rng.Next(1, 49), "32.0.15.6094"));
                }), (AdaptiveWorkloadClass)rng.Next(4));
                Assert.All(EliminatedGovernedIds, id =>
                {
                    Assert.Equal(StrategyVerdict.Skip, V(plan, id));
                    Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, plan.Get(id).RestrictionStatus);
                });
            }
        }

        [Fact]
        public void Gpu_UnknownVendorWithoutIds_IsIndeterminate()
        {
            var plan = Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(new GpuDeviceSnapshot { Name = "Mystery Adapter", DriverVersion = "31.0.1.1", IsPrimary = true }); }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(plan, "TUNE_GPU_HAGS")); // VRAM not DXGI-reported
        }

        [Fact]
        public void Gpu_VramCapacities_DriveHagsStrategy_AcrossVendors()
        {
            var rng = new Random(99);
            foreach (uint vendor in new uint[] { 0x10DE, 0x1002, 0x8086, 0x2BAD })
            {
                for (int i = 0; i < 25; i++)
                {
                    double vram = Math.Round(rng.NextDouble() * 32, 2);
                    var plan = Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(Gpu(vendor, vram, "32.0.15.6094")); }));
                    var d = plan.Get("TUNE_GPU_HAGS");
                    if ((long)Math.Round(vram * GiB) >= 6 * GiB)
                    {
                        // Phase 6.1: HAGS hardware gate passes >= 6 GB VRAM, then authoritative Ultimate ownership downgrades Recommend -> Skip (INELIGIBLE).
                        Assert.Equal(StrategyVerdict.Skip, d.Verdict);
                        Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, d.RestrictionStatus);
                    }
                    else
                    {
                        Assert.Equal(StrategyVerdict.Skip, d.Verdict);
                        Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, d.RestrictionStatus);
                    }
                }
            }
        }

        [Fact]
        public void Gpu_MissingOrOldDriver_SkipsWithDriverStatus()
        {
            var missing = Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(Gpu(0x10DE, 12, "Unavailable")); })).Get("TUNE_GPU_HAGS");
            Assert.Equal(StrategyVerdict.Skip, missing.Verdict);
            Assert.Equal(OptimizationEligibilityStatus.DRIVER_REQUIREMENT_NOT_MET, missing.RestrictionStatus);

            var oldWddm = Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(Gpu(0x1002, 12, "26.20.1.1")); }));
            Assert.Equal(StrategyVerdict.Skip, V(oldWddm, "TUNE_GPU_HAGS"));
            Assert.Equal(StrategyVerdict.Recommend, V(oldWddm, "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL")); // WDDM 2.6 meets VRR's 2.6+

            var undecodable = Plan(Device(s => { s.Gpus.Clear(); s.Gpus.Add(Gpu(0x1002, 12, "9.18.13.4174")); }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(undecodable, "TUNE_GPU_HAGS"));
        }

        [Fact]
        public void Gpu_AdapterCount_SelectsHybridPreferenceOnlyForMultiGpu()
        {
            var single = Plan(Device());
            var dual = Plan(Device(s => { s.Gpus.Add(Gpu(0x8086, 0.1, "31.0.101.5590", discrete: false)); s.Gpus[1].IsPrimary = false; }));
            Assert.Equal(StrategyVerdict.Skip, V(single, "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE"));
            Assert.Equal(StrategyVerdict.Recommend, V(dual, "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE"));
        }

        // ── Laptop vs desktop, runtime power ────────────────────────────────

        [Fact]
        public void LaptopVsDesktop_SelectDifferentPowerStrategies()
        {
            var desktop = Plan(Device(s => s.BatteryFlagRaw = 128));
            var laptopOnAc = Plan(Device(s => s.BatteryFlagRaw = 1));
            var laptopOnBattery = Plan(Device(s => s.BatteryFlagRaw = 1, new RuntimeConditionsSample { AcLineStatus = 0, BatteryLifePercent = 40, AvailablePhysicalBytes = GiB, MemoryLoadPercent = 50 }));
            var batteryUnknown = Plan(Device(s => s.BatteryFlagRaw = 255));

            Assert.Equal(StrategyVerdict.Recommend, V(desktop, "TUNE_POWER_DISABLE_SLEEP_AC"));
            Assert.Equal(StrategyVerdict.Skip, V(laptopOnAc, "TUNE_POWER_DISABLE_SLEEP_AC"));
            Assert.Equal(StrategyVerdict.Indeterminate, V(batteryUnknown, "TUNE_POWER_DISABLE_SLEEP_AC"));

            Assert.Equal(StrategyVerdict.Recommend, V(laptopOnAc, "TUNE_POWER_PLAN_HIGH_PERFORMANCE"));
            Assert.Equal(StrategyVerdict.Skip, V(laptopOnBattery, "TUNE_POWER_PLAN_HIGH_PERFORMANCE"));
            Assert.Equal(StrategyVerdict.Skip, V(laptopOnBattery, HybridIds[0]));

            var unknownPower = Plan(Device(rt: new RuntimeConditionsSample { AcLineStatus = 255 }));
            Assert.Equal(StrategyVerdict.Indeterminate, V(unknownPower, "TUNE_POWER_PLAN_HIGH_PERFORMANCE"));
        }

        // ── Windows builds ──────────────────────────────────────────────────

        [Theory]
        [InlineData("19045", StrategyVerdict.Skip)]
        [InlineData("22000", StrategyVerdict.Skip)]
        [InlineData("22621", StrategyVerdict.Recommend)]
        [InlineData("26100", StrategyVerdict.Recommend)]
        [InlineData("", StrategyVerdict.Indeterminate)]
        public void WindowsBuild_GatesBuildSpecificStrategies(string build, StrategyVerdict agility)
        {
            var plan = Plan(Device(s => s.Windows.BuildNumber = build));
            var d = plan.Get("TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS");
            Assert.Equal(agility, d.Verdict);
            if (agility == StrategyVerdict.Skip) Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_OS, d.RestrictionStatus);
        }

        [Fact]
        public void UnsupportedOldWindows_SkipsOsFeatureStrategies()
        {
            var plan = Plan(Device(s => { s.Windows.BuildNumber = "17763"; s.Windows.ProductName = "Windows 10 Pro"; s.Windows.DisplayVersion = ""; }));
            Assert.Equal(StrategyVerdict.Skip, V(plan, "TUNE_GPU_HAGS"));
            Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_OS, plan.Get("TUNE_GPU_HAGS").RestrictionStatus);
            Assert.Equal(StrategyVerdict.Skip, V(plan, "TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION"));
        }

        // ── Storage ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData("NVMe SSD", "NVMe", StrategyVerdict.Recommend, StrategyVerdict.Recommend)]
        [InlineData("SATA SSD", "SATA", StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("HDD", "SATA", StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("USB Drive", "USB", StrategyVerdict.Skip, StrategyVerdict.Skip)]
        [InlineData("Fixed Drive", "SCSI", StrategyVerdict.Indeterminate, StrategyVerdict.Indeterminate)]
        public void Storage_Technology_SelectsStorageStrategies(string media, string bus, StrategyVerdict nvme, StrategyVerdict bypassIo)
        {
            var plan = Plan(Device(s => { s.Storage.Devices[0].MediaType = media; s.Storage.Devices[0].InterfaceType = bus; }));
            Assert.Equal(nvme, V(plan, "TUNE_CORE_STORAGE_NVME_IO_BURST_ALIGNMENT"));
            Assert.Equal(bypassIo, V(plan, "TUNE_CORE_STORAGE_BYPASSIO_DIAGNOSTIC_VERIFICATION"));
            Assert.Equal(StrategyVerdict.Skip, V(plan, "TUNE_STORAGE_SSD_PREFETCH_DISABLE")); // eliminated as regressive
        }

        // ── Workloads ───────────────────────────────────────────────────────

        [Fact]
        public void Workloads_SelectDifferentStrategies_WhileHardwareOnlyVerdictsStayIdentical()
        {
            var device = Device();
            var gaming = Plan(device, AdaptiveWorkloadClass.Gaming);
            var editing = Plan(device, AdaptiveWorkloadClass.Editing);
            var rendering = Plan(device, AdaptiveWorkloadClass.Rendering);
            var general = Plan(device, AdaptiveWorkloadClass.General);
            var unified = Plan(device, null);

            // TcpAckFrequency and window-animation aliases never contradict authoritative ownership.
            foreach (var id in new[] { "TUNE_NET_LOW_LATENCY_ACK", "TUNE_CORE_NETWORK_PACKET_PACING_CALIBRATE", "TUNE_CORE_EMULATOR_LOW_PING_TCP", "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS" })
            {
                Assert.All(new[] { gaming, editing, rendering, general, unified }, p =>
                {
                    Assert.Equal(StrategyVerdict.Skip, V(p, id));
                    Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, p.Get(id).RestrictionStatus);
                });
            }

            Assert.Equal(StrategyVerdict.Skip, V(gaming, "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY"));
            Assert.Equal(StrategyVerdict.Recommend, V(editing, "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY"));
            Assert.Equal(StrategyVerdict.Recommend, V(rendering, "TUNE_CREATIVE_RENDER_DISK_IO_PRIORITY"));

            // Phase 5: creative export also requires the authoritative Intel hybrid P/E + AC gate (this device is uniform-core).
            Assert.Equal(StrategyVerdict.Skip, V(editing, "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION"));
            Assert.Equal(StrategyVerdict.Skip, V(general, "TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION"));
            Assert.Equal(StrategyVerdict.Recommend, V(gaming, "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL"));
            Assert.Equal(StrategyVerdict.Skip, V(general, "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL"));

            // Unified does not add workload restrictions beyond the existing gates.
            Assert.All(WorkloadOnlyIds, id => Assert.Equal(StrategyVerdict.Recommend, V(unified, id)));

            // Hardware-only candidates must not vary with the workload.
            foreach (var id in new[] { "TUNE_GPU_HAGS", "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE", HybridIds[0], X3dIds[0], "TUNE_POWER_DISABLE_SLEEP_AC" })
                Assert.Single(new[] { gaming, editing, rendering, general, unified }.Select(p => V(p, id)).Distinct());
        }

        [Theory]
        [InlineData("Gaming", AdaptiveWorkloadClass.Gaming)]
        [InlineData("Emulator", AdaptiveWorkloadClass.Gaming)]
        [InlineData("VideoEditing", AdaptiveWorkloadClass.Editing)]
        [InlineData("Streaming", AdaptiveWorkloadClass.Editing)]
        [InlineData("Rendering", AdaptiveWorkloadClass.Rendering)]
        [InlineData("General", AdaptiveWorkloadClass.General)]
        [InlineData("SomethingNew", AdaptiveWorkloadClass.General)]
        public void Workload_ProfileStrings_MapToClasses(string profile, AdaptiveWorkloadClass expected)
        {
            Assert.Equal(expected, AdaptiveStrategyEngine.MapWorkload(profile));
            Assert.Null(AdaptiveStrategyEngine.MapWorkload("Unified"));
            Assert.Null(AdaptiveStrategyEngine.MapWorkload(null));
        }

        // ── Missing / unknown hardware ──────────────────────────────────────

        [Fact]
        public void MissingHardwareInformation_NeverRecommendsHardwareDependentCandidates()
        {
            var empty = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(null),
                Runtime = UniversalHardwareProfileProvider.BuildRuntime(new RuntimeConditionsSample(), null, Now)
            };
            var legacy = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(new HardwareSnapshot()),
                Runtime = UniversalHardwareProfileProvider.BuildRuntime(new RuntimeConditionsSample(), null, Now)
            };

            foreach (var plan in new[] { Plan(empty), Plan(legacy) })
            {
                var recommended = plan.Decisions.Values.Where(d => d.Verdict == StrategyVerdict.Recommend).Select(d => d.CandidateId).ToList();
                Assert.All(recommended, id => Assert.Contains(id, WorkloadOnlyIds));
                Assert.Equal(StrategyVerdict.Indeterminate, V(plan, "TUNE_GPU_HAGS"));
                Assert.Equal(StrategyVerdict.Indeterminate, V(plan, HybridIds[0]));
            }
        }

        [Fact]
        public void Strategy_NeverInventsValues_AndUngovernedCandidatesPassThrough()
        {
            var plan = Plan(Device());
            Assert.All(plan.Decisions.Values, d => Assert.Equal(AdaptiveStrategyDecision.CatalogValuePolicy, d.ValuePolicy));
            var ungoverned = plan.Get("TUNE_SHELL_MENU_SHOW_DELAY");
            Assert.Equal(StrategyVerdict.NoHardwareDependency, ungoverned.Verdict);
            Assert.False(ungoverned.RestrictsExecution);
        }

        // ── Caching, hardware changes, replanning ───────────────────────────

        private sealed class FakeProfileSource : IAdaptiveHardwareProfileSource
        {
            public AdaptiveDeviceProfile Current { get; set; } = Device();
            public bool Throw { get; set; }
            public int Calls { get; private set; }
            public event Action<AdaptiveDeviceProfile>? HardwareProfileChanged;
            public AdaptiveDeviceProfile GetCurrent(bool forceRefresh = false)
            {
                Calls++;
                if (Throw) throw new InvalidOperationException("Simulated profile failure.");
                return Current;
            }
            public System.Threading.Tasks.Task<AdaptiveDeviceProfile> GetCurrentAsync(bool forceRefresh = false, System.Threading.CancellationToken ct = default) =>
                System.Threading.Tasks.Task.FromResult(GetCurrent(forceRefresh));
            public void Invalidate() { }
            public void Change(AdaptiveDeviceProfile p) { Current = p; HardwareProfileChanged?.Invoke(p); }
        }

        [Fact]
        public void Engine_CachesPlanPerWorkload_UntilProfileChanges()
        {
            var source = new FakeProfileSource();
            var engine = new AdaptiveStrategyEngine(source);
            var a = engine.GetPlan("Gaming");
            var b = engine.GetPlan("Gaming");
            var c = engine.GetPlan("VideoEditing");
            Assert.Same(a, b);
            Assert.NotSame(a, c);
            Assert.Equal(AdaptiveWorkloadClass.Editing, c.Workload);
        }

        [Fact]
        public void HardwareChange_ReplansAndReportsOnlyAffectedCandidates()
        {
            var source = new FakeProfileSource { Current = Device(s => SetCpu(s, "GenuineIntel", hybrid: false, asymmetricL3: false)) };
            var engine = new AdaptiveStrategyEngine(source);
            var events = new List<StrategyChangeSet>();
            engine.StrategyInvalidated += events.Add;

            var before = engine.GetPlan("Gaming");
            Assert.Equal(StrategyVerdict.Skip, V(before, HybridIds[0]));

            // CPU upgrade to a hybrid part: only the hybrid-topology strategies change.
            source.Change(Device(s => SetCpu(s, "GenuineIntel", hybrid: true, asymmetricL3: false), revision: 2));
            var change = Assert.Single(events);
            // Creative export's skip reason changes from hardware to workload (still skipped under Gaming).
            Assert.Equal(HybridIds.Append("TUNE_CORE_CREATIVE_EXPORT_THREAD_COOPERATION").OrderBy(x => x, StringComparer.OrdinalIgnoreCase), change.AffectedCandidateIds);
            Assert.Equal(2, change.ToRevision);
            var after = engine.GetPlan("Gaming");
            Assert.Same(change.Plan, after);
            Assert.Equal(StrategyVerdict.Recommend, V(after, HybridIds[0]));

            // A hardware change that does not alter any verdict (more RAM) re-plans but re-proposes nothing.
            source.Change(Device(s => { SetCpu(s, "GenuineIntel", true, false); s.Memory.InstalledPhysicalGb = 64; s.Memory.UsablePhysicalGb = 63.8; }, revision: 3));
            Assert.Single(events);
            Assert.Equal(3, engine.GetPlan("Gaming").ProfileRevision);
        }

        [Fact]
        public void HardwareChange_ThroughRealProvider_InvalidatesStrategy()
        {
            var snapshot = UniversalAdaptiveHardwareProfileTests.NewAttributedSnapshot(s => s.Gpus[0].DriverVersion = "26.21.14.4250"); // WDDM 2.6
            var provider = new UniversalHardwareProfileProvider(_ => snapshot, () => new SimulatedDeviceAdapter(), new StaticRuntime());
            var engine = new AdaptiveStrategyEngine(provider);
            var events = new List<StrategyChangeSet>();
            engine.StrategyInvalidated += events.Add;

            Assert.Equal(StrategyVerdict.Skip, V(engine.GetPlan("Gaming"), "TUNE_GPU_HAGS"));

            // Driver update replaces the snapshot (snapshot replacement → fresh profile → replanning).
            snapshot = UniversalAdaptiveHardwareProfileTests.NewAttributedSnapshot(s => s.Gpus[0].DriverVersion = "32.0.15.6094");
            var plan = engine.GetPlan("Gaming");

            // Strategy respects Ultimate ownership of HwSchMode (never Recommend), while restriction status reflects the driver change.
            Assert.Equal(StrategyVerdict.Skip, V(plan, "TUNE_GPU_HAGS"));
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, plan.Get("TUNE_GPU_HAGS").RestrictionStatus);
            Assert.Contains(events, e => e.AffectedCandidateIds.Contains("TUNE_GPU_HAGS"));
        }

        private sealed class StaticRuntime : IRuntimeConditionSource
        {
            public RuntimeConditionsSample Sample() => Ac();
        }

        [Fact]
        public void ProfileSourceFailure_FailsClosedForGovernedCandidates()
        {
            var engine = new AdaptiveStrategyEngine(new FakeProfileSource { Throw = true });
            var plan = engine.GetPlan("Gaming");
            Assert.All(AdaptiveStrategyEngine.GovernedCandidateIds, id =>
            {
                Assert.Equal(StrategyVerdict.Indeterminate, V(plan, id));
                Assert.Equal(OptimizationEligibilityStatus.DEFERRED, plan.Get(id).RestrictionStatus);
            });
        }

        [Fact]
        public void IdentityCaches_AreBypassedAfterExplicitInvalidation()
        {
            var svc = new HardwareDetectionService();
            Assert.False(svc.IdentityRefreshPending);
            svc.InvalidateCache();
            Assert.True(svc.IdentityRefreshPending);
        }

        // ── Safety integration: restrict-only gate inside the V4 eligibility engine ──

        private static MemoryPressureDiagnosticsDto Mem() => new() { PhysicalLoadPercent = 30, CommitHeadroomGb = 12, Severity = MemoryPressureSeverity.OptimalBaseline };

        [Fact]
        public void EligibilityEngine_AppliesStrategySkipAndDeferral()
        {
            var engine = new V4EligibilityEngine();
            var plan = Plan(Device(s => SetCpu(s, "AuthenticAMD", false, false)));
            var hw = new HardwareSnapshot { Cpu = new CpuHardwareSnapshot { IsIntel = true, IsHybridCpu = true } }; // legacy gate would pass
            var hybrid = new OptimizationCandidateDto { CandidateId = HybridIds[0], TargetType = "Registry", TargetIdentifier = "x", Category = "CPU" };
            var map = new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase) { [hybrid.CandidateId] = hybrid };

            engine.EvaluateCandidate(hybrid, hw, Mem(), true, "Gaming", map, false, plan);

            Assert.Equal(OptimizationEligibilityStatus.UNSUPPORTED_HARDWARE, hybrid.EligibilityStatus);
            Assert.False(hybrid.IsSelected);
            Assert.False(hybrid.IsActionable);
            Assert.Contains("Adaptive strategy", hybrid.ExclusionExplanation);

            var deferredPlan = Plan(Device(s => { SetCpu(s, "", true, false); s.Cpu.Name = "Unbranded"; }));
            var hybrid2 = new OptimizationCandidateDto { CandidateId = HybridIds[0], TargetType = "Registry", TargetIdentifier = "x", Category = "CPU" };
            engine.EvaluateCandidate(hybrid2, hw, Mem(), true, "Gaming", map, false, deferredPlan);
            Assert.Equal(OptimizationEligibilityStatus.DEFERRED, hybrid2.EligibilityStatus);
            Assert.False(hybrid2.IsActionable);
        }

        [Fact]
        public void EligibilityEngine_RecommendNeverOverridesExistingSafetyOrHardwareGates()
        {
            var engine = new V4EligibilityEngine();
            var recommend = Plan(Device()); // Win11 26100 + capable desktop → DirectX Agility Recommend
            Assert.Equal(StrategyVerdict.Recommend, V(recommend, "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS"));
            Assert.Equal(StrategyVerdict.Skip, V(recommend, "TUNE_GPU_HAGS")); // ownership-denied by Ultimate

            // Existing hardware gate (legacy snapshot says unsupported) still wins over Recommend.
            var hw = new HardwareSnapshot();
            hw.Gpus.Add(new GpuDeviceSnapshot { IsPrimary = true, SupportsHags = false, VramGb = 8 });
            var vrr = new OptimizationCandidateDto { CandidateId = "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS", TargetType = "UserPreference", TargetIdentifier = "x", Category = "Core Optimization" };
            var map = new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase) { [vrr.CandidateId] = vrr };
            vrr.IsProtectedFromOptimization = true;
            engine.EvaluateCandidate(vrr, hw, Mem(), true, "Gaming", map, false, recommend);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, vrr.EligibilityStatus);

            // Protected-by-policy still wins on HAGS too.
            var protectedCand = new OptimizationCandidateDto { CandidateId = "TUNE_GPU_HAGS", IsProtectedFromOptimization = true, TargetType = "Registry", TargetIdentifier = "x", Category = "GPU" };
            engine.EvaluateCandidate(protectedCand, hw, Mem(), true, "Gaming", map, false, recommend);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, protectedCand.EligibilityStatus);

            // DC power gate still wins even when the strategy recommends.
            var power = new OptimizationCandidateDto { CandidateId = "TUNE_POWER_PLAN_HIGH_PERFORMANCE", TargetType = "PowerPlan", TargetIdentifier = "x", Category = "Power" };
            engine.EvaluateCandidate(power, hw, Mem(), isAcPower: false, "Gaming", map, false, recommend);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, power.EligibilityStatus);
        }
    }
}
