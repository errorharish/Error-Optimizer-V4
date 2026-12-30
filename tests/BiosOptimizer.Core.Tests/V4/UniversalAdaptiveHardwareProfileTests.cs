#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Phase 1 Universal Adaptive Hardware Intelligence. Every profile here is generated or mocked in-memory:
    /// no test queries, modifies or benchmarks the host machine.
    /// </summary>
    public sealed class UniversalAdaptiveHardwareProfileTests
    {
        private const double GiB = 1024.0 * 1024.0 * 1024.0;

        // ── Generators ──────────────────────────────────────────────────────

        private static readonly string[] AllSections =
        {
            HardwareDetectionSections.Cpu, HardwareDetectionSections.CpuInstructionSet, HardwareDetectionSections.SystemIdentity,
            HardwareDetectionSections.Memory, HardwareDetectionSections.MemoryModules, HardwareDetectionSections.Gpu,
            HardwareDetectionSections.OperatingSystem, HardwareDetectionSections.Power, HardwareDetectionSections.Storage,
            HardwareDetectionSections.Firmware, HardwareDetectionSections.FirmwareVirtualization, HardwareDetectionSections.Thermal,
            HardwareDetectionSections.Privileges, HardwareDetectionSections.Network
        };

        internal static HardwareSnapshot NewAttributedSnapshot(Action<HardwareSnapshot>? customize = null)
        {
            var diag = new HardwareDetectionDiagnostics();
            foreach (var s in AllSections) diag.MarkCompleted(s);

            var snap = new HardwareSnapshot
            {
                TimestampUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
                Diagnostics = diag,
                Manufacturer = "Generated Vendor",
                Model = "Generated Model",
                BiosVersion = "GEN-1.0",
                AcLineStatusRaw = 1,
                BatteryFlagRaw = 128,
                Cpu = new CpuHardwareSnapshot
                {
                    Name = "Generated Processor",
                    VendorIdentifier = "GenuineIntel",
                    InstructionArchitecture = "X64",
                    LogicalProcessors = 8,
                    PhysicalCores = 4,
                    IsTopologyExact = true,
                    TopologySource = "Simulated",
                    L3CacheSizesBytes = new List<long> { 8L * 1024 * 1024 },
                    InstructionSetProbed = true,
                    InstructionSetExtensions = new List<string> { "SSE2", "AVX2" },
                    BaseFrequencyGhz = 3.0
                },
                Memory = new MemoryHardwareSnapshot
                {
                    InstalledPhysicalGb = 16,
                    UsablePhysicalGb = 15.8,
                    InstalledSource = "SMBIOS",
                    SpeedMhz = 3200,
                    DimmCount = 2,
                    TotalSlots = 2,
                    Modules = new List<MemoryModuleSnapshot>
                    {
                        new() { DeviceLocator = "DIMM0", CapacityBytes = 8L << 30, SpeedMts = 3200, ConfiguredSpeedMts = 3200, SmbiosMemoryType = 0x1A },
                        new() { DeviceLocator = "DIMM1", CapacityBytes = 8L << 30, SpeedMts = 3200, ConfiguredSpeedMts = 3200, SmbiosMemoryType = 0x1A }
                    }
                },
                Windows = new WindowsEnvironmentSnapshot
                {
                    ProductName = "Windows 11 Pro",
                    DisplayVersion = "24H2",
                    BuildNumber = "26100",
                    Ubr = 1000,
                    Edition = "Professional",
                    Architecture = "64-bit (x64)"
                },
                Firmware = new FirmwareHardwareSnapshot { FirmwareTypeRaw = 2, SecureBootRegistryValue = 1, TpmServicePresent = true, VirtualizationFirmwareEnabled = true },
                Thermal = new ThermalHardwareSnapshot { HasThermalSensors = false, UnavailableReason = "Simulated: no sensors." },
                Storage = new StorageHardwareSnapshot
                {
                    Devices = new List<StorageDeviceSnapshot>
                    {
                        new()
                        {
                            VolumeName = "C:\\", IsSystemVolume = true, IsMappedToPhysicalDisk = true, Model = "Generated Disk",
                            InterfaceType = "NVMe", MediaType = "NVMe SSD", PhysicalDiskTotalBytes = 1_000_204_886_016,
                            VolumeTotalBytes = 999_000_000_000, VolumeFreeBytes = 400_000_000_000, SmartStatus = "OK"
                        }
                    }
                }
            };
            snap.Gpus.Add(NewGpu(0x10DE, 0x2684, discrete: true, vramGb: 8, driver: "32.0.15.6094"));
            snap.Gpus[0].IsPrimary = true;
            customize?.Invoke(snap);
            return snap;
        }

        private static GpuDeviceSnapshot NewGpu(uint vendorId, uint deviceId, bool discrete, double vramGb, string driver, bool dxgiMatched = true) => new()
        {
            Name = $"Generated Adapter {vendorId:X4}:{deviceId:X4}",
            VendorId = dxgiMatched ? vendorId : 0,
            PciDeviceId = dxgiMatched ? deviceId : 0,
            DeviceId = $"PCI\\VEN_{vendorId:X4}&DEV_{deviceId:X4}",
            IsDiscrete = discrete,
            VramGb = vramGb,
            SharedVramGb = 7.9,
            DriverVersion = driver,
            DriverDate = string.IsNullOrEmpty(driver) || driver == "Unavailable" ? "Unavailable" : "1-1-2026"
        };

        public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 12).Select(i => new object[] { i * 7919 });

        // ── RAM ─────────────────────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(Seeds))]
        public void Ram_ArbitraryCapacitiesSpeedsAndModuleLayouts_AreNormalizedExactly(int seed)
        {
            var rng = new Random(seed);
            for (int iter = 0; iter < 50; iter++)
            {
                int modules = rng.Next(1, 17);
                long perModule = (long)rng.Next(1, 513) * 256L * 1024 * 1024; // 256 MiB granularity, any count
                int speed = rng.Next(400, 20001);
                int typeCode = new[] { 0x18, 0x1A, 0x1D, 0x1E, 0x22, 0x23 }[rng.Next(6)];
                double installedGb = Math.Round(modules * perModule / GiB, 2);
                double usableGb = Math.Round(installedGb * (0.9 + rng.NextDouble() * 0.0999), 2);
                int slots = modules + rng.Next(0, 3);

                var snap = NewAttributedSnapshot(s =>
                {
                    s.Memory.InstalledPhysicalGb = installedGb;
                    s.Memory.UsablePhysicalGb = usableGb;
                    s.Memory.SpeedMhz = speed;
                    s.Memory.DimmCount = modules;
                    s.Memory.TotalSlots = slots;
                    s.Memory.Modules = Enumerable.Range(0, modules).Select(i => new MemoryModuleSnapshot
                    {
                        DeviceLocator = $"SLOT{i}", CapacityBytes = perModule, SpeedMts = speed, ConfiguredSpeedMts = speed, SmbiosMemoryType = typeCode
                    }).ToList();
                });

                var mem = UniversalHardwareProfileBuilder.Build(snap).Memory;
                Assert.Equal(HardwareFieldStatus.Detected, mem.InstalledBytes.Status);
                Assert.Equal((long)Math.Round(installedGb * GiB), mem.InstalledBytes.Value);
                Assert.Equal((long)Math.Round(usableGb * GiB), mem.UsableBytes.Value);
                Assert.Equal(speed, mem.SpeedMts.Value);
                Assert.Equal(modules, mem.PopulatedModules.Value);
                Assert.Equal(modules, mem.Modules.Count);
                Assert.All(mem.Modules, m => Assert.Equal(perModule, m.CapacityBytes.Value));
                Assert.Equal(typeCode, mem.SmbiosMemoryTypeCode.Value);
                Assert.Equal(HardwareFieldStatus.Detected, mem.Generation.Status);
                Assert.Equal(slots > modules ? HardwareFieldStatus.Detected : HardwareFieldStatus.Unknown, mem.TotalSlots.Status);
                Assert.Equal(HardwareFieldStatus.Unsupported, mem.ActiveChannels.Status);
            }
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(-4.0)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(double.NegativeInfinity)]
        [InlineData(1e12)] // beyond the representable byte range: rejected, never clamped
        public void Ram_InvalidOrBoundaryCapacities_AreUnavailableNotFabricated(double gb)
        {
            var snap = NewAttributedSnapshot(s => { s.Memory.InstalledPhysicalGb = gb; s.Memory.UsablePhysicalGb = gb; });
            var mem = UniversalHardwareProfileBuilder.Build(snap).Memory;
            Assert.Equal(HardwareFieldStatus.Unavailable, mem.InstalledBytes.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, mem.UsableBytes.Status);
            Assert.False(mem.InstalledBytes.TryGetValue(out _));
        }

        [Fact]
        public void Ram_SmallestNonZeroAndVeryLargeCapacities_AreDetected()
        {
            foreach (double gb in new[] { 0.01, 0.5, 3.9, 7.8, 23.4, 96, 1536, 24576 })
            {
                var mem = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
                {
                    s.Memory.InstalledPhysicalGb = gb; s.Memory.UsablePhysicalGb = gb;
                })).Memory;
                Assert.Equal((long)Math.Round(gb * GiB), mem.InstalledBytes.Value);
            }
        }

        [Fact]
        public void Ram_FallbackInconsistentMixedAndFutureTypes_AreNeverGuessed()
        {
            // Installed could not be read: the usable figure must not be substituted.
            var fallback = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Memory.InstalledSource = "UsableFallback")).Memory;
            Assert.Equal(HardwareFieldStatus.Unavailable, fallback.InstalledBytes.Status);
            Assert.Equal(HardwareFieldStatus.Detected, fallback.UsableBytes.Status);

            // Installed below usable is physically inconsistent.
            var inconsistent = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => { s.Memory.InstalledPhysicalGb = 8; s.Memory.UsablePhysicalGb = 16; })).Memory;
            Assert.Equal(HardwareFieldStatus.Unavailable, inconsistent.InstalledBytes.Status);

            // Mixed generations: no single generation is claimed.
            var mixed = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Memory.Modules[1].SmbiosMemoryType = 0x22)).Memory;
            Assert.Equal(HardwareFieldStatus.Unknown, mixed.Generation.Status);

            // A future SMBIOS code is preserved raw but not mapped to a known generation.
            var future = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Memory.Modules.ForEach(m => m.SmbiosMemoryType = 0x40))).Memory;
            Assert.Equal(0x40, future.SmbiosMemoryTypeCode.Value);
            Assert.Equal(HardwareFieldStatus.Unknown, future.Generation.Status);

            // Firmware "Unknown/Other" codes and zero speed.
            var unknown = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Memory.SpeedMhz = 0;
                s.Memory.Modules.ForEach(m => { m.SmbiosMemoryType = 2; m.CapacityBytes = -1; });
            })).Memory;
            Assert.Equal(HardwareFieldStatus.Unavailable, unknown.Generation.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, unknown.SpeedMts.Status);
            Assert.All(unknown.Modules, m => Assert.Equal(HardwareFieldStatus.Unavailable, m.CapacityBytes.Status));

            // No modules reported (VM / soldered memory).
            var none = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => { s.Memory.Modules.Clear(); s.Memory.DimmCount = 0; s.Memory.TotalSlots = 0; })).Memory;
            Assert.Equal(HardwareFieldStatus.Unavailable, none.PopulatedModules.Status);
            Assert.Empty(none.Modules);
        }

        [Fact]
        public void Ram_SmbiosSpecificationCodes_MapToGenerations()
        {
            Assert.Equal(MemoryGenerationKind.Ddr3, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x18));
            Assert.Equal(MemoryGenerationKind.Ddr4, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x1A));
            Assert.Equal(MemoryGenerationKind.Lpddr4, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x1E));
            Assert.Equal(MemoryGenerationKind.Ddr5, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x22));
            Assert.Equal(MemoryGenerationKind.Lpddr5, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x23));
            Assert.Equal(MemoryGenerationKind.Unknown, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(2));
            Assert.Equal(MemoryGenerationKind.Other, UniversalHardwareProfileBuilder.MapSmbiosMemoryType(0x7F));
        }

        // ── CPU ─────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("GenuineIntel", "", CpuVendorKind.Intel)]
        [InlineData("AuthenticAMD", "", CpuVendorKind.Amd)]
        [InlineData("Qualcomm Technologies Inc", "", CpuVendorKind.Qualcomm)]
        [InlineData("HygonGenuine", "", CpuVendorKind.Other)]
        [InlineData("FutureVendorX", "", CpuVendorKind.Other)]
        public void Cpu_Vendors_AreNormalizedFromIdentifier(string vendorId, string name, CpuVendorKind expected)
        {
            var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Cpu.VendorIdentifier = vendorId;
                if (!string.IsNullOrEmpty(name)) s.Cpu.Name = name;
            })).Cpu;
            Assert.Equal(HardwareFieldStatus.Detected, cpu.Vendor.Status);
            Assert.Equal(expected, cpu.Vendor.Value);
        }

        [Theory]
        [InlineData("Intel(R) Generated CPU")]
        [InlineData("AMD Generated CPU")]
        public void Cpu_BrandStringWithoutIdentifier_IsNotEvidence(string brand)
        {
            var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => { s.Cpu.VendorIdentifier = ""; s.Cpu.Name = brand; })).Cpu;
            Assert.Equal(HardwareFieldStatus.Unknown, cpu.Vendor.Status);
            Assert.Equal(brand, cpu.Model.Value);
        }

        [Fact]
        public void Cpu_UnknownVendorWithoutIdentifier_IsUnknownNotGuessed()
        {
            var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => { s.Cpu.VendorIdentifier = ""; s.Cpu.Name = "Prototype Processor 9000"; })).Cpu;
            Assert.Equal(HardwareFieldStatus.Unknown, cpu.Vendor.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, cpu.VendorIdentifier.Status);
        }

        [Theory]
        [InlineData("X64", CpuArchitectureKind.X64)]
        [InlineData("Arm64", CpuArchitectureKind.Arm64)]
        [InlineData("X86", CpuArchitectureKind.X86)]
        [InlineData("Arm", CpuArchitectureKind.Arm)]
        [InlineData("LoongArch64", CpuArchitectureKind.Other)]
        public void Cpu_Architectures_AreNormalized(string raw, CpuArchitectureKind expected)
        {
            var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Cpu.InstructionArchitecture = raw)).Cpu;
            Assert.Equal(expected, cpu.Architecture.Value);
        }

        [Theory]
        [MemberData(nameof(Seeds))]
        public void Cpu_ArbitraryCoreCountsAndHybridTopologies_AreReportedExactly(int seed)
        {
            var rng = new Random(seed);
            for (int iter = 0; iter < 50; iter++)
            {
                int physical = rng.Next(1, 513);
                bool hybrid = physical > 1 && rng.Next(2) == 0;
                int p = hybrid ? rng.Next(1, physical) : 0;
                int e = hybrid ? physical - p : 0;
                bool smt = rng.Next(2) == 0;
                int logical = smt ? physical + (hybrid ? p : physical) : physical;
                int l3Domains = rng.Next(1, 9);
                bool asymmetric = l3Domains > 1 && rng.Next(2) == 0;

                var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
                {
                    s.Cpu.PhysicalCores = physical;
                    s.Cpu.LogicalProcessors = logical;
                    s.Cpu.IsHybridCpu = hybrid;
                    s.Cpu.PerformanceCores = p;
                    s.Cpu.EfficientCores = e;
                    s.Cpu.L3CacheSizesBytes = Enumerable.Range(0, l3Domains).Select(i => (asymmetric && i == 0 ? 96L : 32L) * 1024 * 1024).ToList();
                })).Cpu;

                Assert.Equal(physical, cpu.PhysicalCores.Value);
                Assert.Equal(logical, cpu.LogicalProcessors.Value);
                Assert.Equal(logical > physical, cpu.SimultaneousMultithreading.Value);
                Assert.Equal(hybrid, cpu.IsHybrid.Value);
                Assert.Equal(hybrid ? HardwareFieldStatus.Detected : HardwareFieldStatus.Unsupported, cpu.PerformanceCores.Status);
                if (hybrid) { Assert.Equal(p, cpu.PerformanceCores.Value); Assert.Equal(e, cpu.EfficiencyCores.Value); }
                Assert.Equal(l3Domains, cpu.L3CacheDomains.Value);
                Assert.Equal(asymmetric, cpu.HasAsymmetricL3Cache.Value);
            }
        }

        [Fact]
        public void Cpu_InexactTopologyAndInvalidCounts_AreNotEstimated()
        {
            var cpu = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Cpu.IsTopologyExact = false;
                s.Cpu.LogicalProcessors = 0;
                s.Cpu.L3CacheSizesBytes = new List<long>();
                s.Cpu.BaseFrequencyGhz = double.NaN;
            })).Cpu;
            Assert.Equal(HardwareFieldStatus.Unknown, cpu.PhysicalCores.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, cpu.IsHybrid.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, cpu.LogicalProcessors.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, cpu.L3CacheDomains.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, cpu.BaseFrequencyGhz.Status);
        }

        // ── GPU ─────────────────────────────────────────────────────────────

        [Theory]
        [MemberData(nameof(Seeds))]
        public void Gpu_VendorsPlacementsAndVram_AreDetectedFromAdapterFacts(int seed)
        {
            var rng = new Random(seed);
            var vendors = new (uint Id, GpuVendorKind Kind)[]
            {
                (0x10DE, GpuVendorKind.Nvidia), (0x1002, GpuVendorKind.Amd), (0x8086, GpuVendorKind.Intel),
                (0x5143, GpuVendorKind.Qualcomm), ((uint)rng.Next(0x2000, 0x4FFF), GpuVendorKind.Other)
            };
            for (int iter = 0; iter < 40; iter++)
            {
                int count = rng.Next(1, 5);
                var picks = Enumerable.Range(0, count).Select(_ => vendors[rng.Next(vendors.Length)]).ToList();
                var discreteFlags = picks.Select(_ => rng.Next(2) == 0).ToList();
                var vrams = picks.Select(_ => Math.Round(rng.NextDouble() * 48, 2)).ToList();

                var profile = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
                {
                    s.Gpus.Clear();
                    for (int i = 0; i < count; i++)
                        s.Gpus.Add(NewGpu(picks[i].Id, (uint)rng.Next(1, 0xFFFF), discreteFlags[i], vrams[i], $"{rng.Next(27, 33)}.0.{rng.Next(1, 999)}.{rng.Next(1, 9999)}"));
                }));

                Assert.Equal(count, profile.GpuCount.Value);
                for (int i = 0; i < count; i++)
                {
                    var g = profile.Gpus[i];
                    Assert.Equal(picks[i].Kind, g.Vendor.Value);
                    Assert.Equal(discreteFlags[i] ? GpuPlacementKind.Discrete : GpuPlacementKind.Integrated, g.Placement.Value);
                    Assert.Equal((long)Math.Round(vrams[i] * GiB), g.DedicatedVideoMemoryBytes.Value);
                    Assert.True(g.HasVendorDriver);
                    Assert.Equal(HardwareFieldStatus.Unsupported, g.Architecture.Status);
                    // Hardware scheduling support is never asserted true from prerequisites alone.
                    Assert.False(g.HardwareSchedulingPrerequisitesMet.IsDetected && g.HardwareSchedulingPrerequisitesMet.Value);
                }
            }
        }

        [Fact]
        public void Gpu_MissingDriver_IsUnavailableAndBlocksSchedulingPrerequisite()
        {
            var g = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Gpus.Clear();
                s.Gpus.Add(NewGpu(0x1002, 0x744C, discrete: true, vramGb: 24, driver: "Unavailable"));
            })).Gpus.Single();

            Assert.False(g.HasVendorDriver);
            Assert.Equal(HardwareFieldStatus.Unavailable, g.DriverVersion.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, g.WddmVersion.Status);
            Assert.True(g.HardwareSchedulingPrerequisitesMet.IsDetected);
            Assert.False(g.HardwareSchedulingPrerequisitesMet.Value);
        }

        [Fact]
        public void Gpu_NotMatchedToDxgi_UsesPnpVendorButNeverGuessesPlacementOrVram()
        {
            var g = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Gpus.Clear();
                s.Gpus.Add(NewGpu(0x8086, 0x56A0, discrete: true, vramGb: 16, driver: "31.0.101.5590", dxgiMatched: false));
            })).Gpus.Single();

            Assert.Equal(GpuVendorKind.Intel, g.Vendor.Value);
            Assert.Equal(0x56A0, g.PciDeviceId.Value);
            Assert.Equal(HardwareFieldStatus.Unknown, g.Placement.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, g.DedicatedVideoMemoryBytes.Status);
        }

        [Fact]
        public void Gpu_UnknownVendorWithNoIds_IsUnknown_AndNoAdapters_IsUnavailable()
        {
            var unknown = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Gpus.Clear();
                s.Gpus.Add(new GpuDeviceSnapshot { Name = "Display Adapter", DriverVersion = "Unavailable" });
            }));
            Assert.Equal(HardwareFieldStatus.Unknown, unknown.Gpus[0].Vendor.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, unknown.Gpus[0].Name.Status);

            var none = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Gpus.Clear()));
            Assert.Equal(HardwareFieldStatus.Unavailable, none.GpuCount.Status);
            Assert.Empty(none.Gpus);
        }

        [Theory]
        [InlineData("27.21.14.5671", 2, 7)]
        [InlineData("31.0.101.5590", 3, 1)]
        [InlineData("32.0.15.6094", 3, 2)]
        [InlineData("45.0.1.1", 4, 5)]
        public void Gpu_WddmVersion_IsDecodedFromDriverNumbering(string driver, int major, int minor)
        {
            Assert.True(UniversalHardwareProfileBuilder.TryDecodeWddmVersion(driver, out var v));
            Assert.Equal(new Version(major, minor), v);
        }

        [Theory]
        [InlineData("9.18.13.4174")]
        [InlineData("10.18.10.5161")]
        [InlineData("abc")]
        [InlineData("")]
        [InlineData(null)]
        public void Gpu_NonWddm2DriverNumbering_IsNotDecoded(string? driver)
        {
            Assert.False(UniversalHardwareProfileBuilder.TryDecodeWddmVersion(driver, out _));
        }

        [Fact]
        public void Gpu_OldWddmOrOldBuild_ProvablyFailsSchedulingPrerequisite()
        {
            var oldWddm = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Gpus[0].DriverVersion = "26.21.14.4250")).Gpus[0];
            Assert.False(oldWddm.HardwareSchedulingPrerequisitesMet.Value);
            Assert.True(oldWddm.HardwareSchedulingPrerequisitesMet.IsDetected);

            var oldBuild = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Windows.BuildNumber = "18363")).Gpus[0];
            Assert.True(oldBuild.HardwareSchedulingPrerequisitesMet.IsDetected);
            Assert.False(oldBuild.HardwareSchedulingPrerequisitesMet.Value);
        }

        // ── Storage ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData("NVMe SSD", "NVMe", StorageTechnologyKind.Nvme, true)]
        [InlineData("SATA SSD", "SATA", StorageTechnologyKind.SataSsd, true)]
        [InlineData("HDD", "SATA", StorageTechnologyKind.Hdd, false)]
        [InlineData("USB Drive", "USB", StorageTechnologyKind.UsbAttached, null)]
        [InlineData("Fixed Drive", "SCSI", StorageTechnologyKind.Unknown, null)]
        public void Storage_Technologies_AreNormalized(string media, string bus, StorageTechnologyKind expected, bool? solidState)
        {
            var d = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Storage.Devices[0].MediaType = media;
                s.Storage.Devices[0].InterfaceType = bus;
            })).Storage.Single();

            Assert.Equal(expected == StorageTechnologyKind.Unknown ? HardwareFieldStatus.Unknown : HardwareFieldStatus.Detected, d.Technology.Status);
            if (expected != StorageTechnologyKind.Unknown) Assert.Equal(expected, d.Technology.Value);
            Assert.Equal(solidState.HasValue, d.IsSolidState.IsDetected);
            if (solidState.HasValue) Assert.Equal(solidState.Value, d.IsSolidState.Value);
        }

        [Theory]
        [MemberData(nameof(Seeds))]
        public void Storage_ArbitrarySizesAndVolumeCounts_AreReportedExactly(int seed)
        {
            var rng = new Random(seed);
            int count = rng.Next(1, 12);
            var sizes = Enumerable.Range(0, count).Select(_ => (long)(rng.NextDouble() * 64e12) + 1).ToList(); // up to 64 TB, any value
            var profile = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Storage.Devices = sizes.Select((size, i) => new StorageDeviceSnapshot
                {
                    VolumeName = $"{(char)('C' + i)}:\\", IsSystemVolume = i == 0, IsMappedToPhysicalDisk = true, Model = $"Disk {i}",
                    MediaType = i % 2 == 0 ? "NVMe SSD" : "HDD", InterfaceType = i % 2 == 0 ? "NVMe" : "SATA",
                    PhysicalDiskTotalBytes = size, VolumeTotalBytes = size, VolumeFreeBytes = size / 3, SmartStatus = "OK"
                }).ToList();
            }));

            Assert.Equal(count, profile.StorageDeviceCount.Value);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(sizes[i], profile.Storage[i].DiskCapacityBytes.Value);
                Assert.Equal(sizes[i] / 3, profile.Storage[i].VolumeFreeBytes.Value);
                Assert.Equal(StorageHealthKind.Healthy, profile.Storage[i].Health.Value);
            }
        }

        [Fact]
        public void Storage_UnmappedInvalidAndUnhealthyVolumes_AreReportedHonestly()
        {
            var profile = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Storage.Devices.Add(new StorageDeviceSnapshot { VolumeName = "D:\\", IsMappedToPhysicalDisk = false, Model = "Local Fixed Volume", MediaType = "Fixed Storage", VolumeTotalBytes = 100, VolumeFreeBytes = 500, SmartStatus = "UNKNOWN" });
                s.Storage.Devices.Add(new StorageDeviceSnapshot { VolumeName = "E:\\", IsMappedToPhysicalDisk = true, Model = "Aging Disk", MediaType = "HDD", PhysicalDiskTotalBytes = 0, VolumeTotalBytes = 0, SmartStatus = "PREDICT_FAILURE" });
            }));

            var d = profile.Storage[1];
            Assert.Equal(HardwareFieldStatus.Unknown, d.Technology.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, d.Model.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, d.VolumeFreeBytes.Status); // free > total
            Assert.Equal(HardwareFieldStatus.Unavailable, d.Health.Status);

            var e = profile.Storage[2];
            Assert.Equal(StorageHealthKind.PredictedFailure, e.Health.Value);
            Assert.Equal(HardwareFieldStatus.Unavailable, e.DiskCapacityBytes.Status);
        }

        // ── Unknown / future hardware and partial detection ─────────────────

        [Fact]
        public void PartialDetection_FailedSectionsBecomeUnavailable_MissingSectionsBecomeUnknown()
        {
            var diag = new HardwareDetectionDiagnostics();
            diag.MarkCompleted(HardwareDetectionSections.Cpu);
            diag.MarkFailed(HardwareDetectionSections.Gpu, "Simulated DXGI COMException 0x887A0004");
            diag.MarkFailed(HardwareDetectionSections.MemoryModules, new UnauthorizedAccessException("WMI access denied"));
            var snap = NewAttributedSnapshot(s => s.Diagnostics = diag);

            var profile = UniversalHardwareProfileBuilder.Build(snap);

            Assert.True(profile.IsAttributed);
            Assert.True(profile.IsPartial);
            Assert.Contains(profile.DetectionIssues, i => i.Contains("0x887A0004"));
            Assert.Equal(HardwareFieldStatus.Detected, profile.Cpu.Model.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, profile.GpuCount.Status);
            Assert.Contains("0x887A0004", profile.GpuCount.Note);
            Assert.Equal(HardwareFieldStatus.Unavailable, profile.Memory.Generation.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, profile.Memory.InstalledBytes.Status);   // Memory section never ran
            Assert.Equal(HardwareFieldStatus.Unknown, profile.StorageDeviceCount.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, profile.OperatingSystem.IsSupported.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, profile.Platform.Firmware.Status);
        }

        [Fact]
        public void NullAndEmptySnapshots_NeverThrow()
        {
            var fromNull = UniversalHardwareProfileBuilder.Build(null);
            Assert.True(fromNull.IsPartial);
            Assert.False(string.IsNullOrEmpty(fromNull.Fingerprint));

            var empty = new HardwareSnapshot { Cpu = null!, Memory = null!, Gpus = null!, Storage = null!, Windows = null!, Firmware = null!, Thermal = null!, Diagnostics = new HardwareDetectionDiagnostics() };
            var fromEmpty = UniversalHardwareProfileBuilder.Build(empty);
            Assert.True(fromEmpty.IsPartial);
            Assert.Equal(HardwareFieldStatus.Unknown, fromEmpty.Cpu.Model.Status);
        }

        [Fact]
        public void UnattributedSnapshot_DoesNotTrustFabricatedDefaults()
        {
            // A legacy/mock snapshot keeps HardwareSnapshot's optimistic defaults (Secure Boot "Enabled", TPM "2.0",
            // virtualization true, NVMe true). None of them may surface as Detected.
            var legacy = new HardwareSnapshot();
            var profile = UniversalHardwareProfileBuilder.Build(legacy);

            Assert.False(profile.IsAttributed);
            Assert.True(profile.IsPartial);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.Platform.SecureBootEnabled.Status);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.Platform.TpmPresent.Status);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.Platform.VirtualizationFirmwareEnabled.Status);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.Platform.HasThermalSensors.Status);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.StorageDeviceCount.Status);
            Assert.NotEqual(HardwareFieldStatus.Detected, profile.Cpu.PhysicalCores.Status);
            Assert.Equal(HardwareFieldStatus.Unsupported, profile.Platform.ResizableBarEnabled.Status);
        }

        [Fact]
        public void FutureHardware_IsCarriedThroughWithoutModelLists()
        {
            var profile = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Cpu.Name = "Quantum Lattice QX-99 (2031)";
                s.Cpu.VendorIdentifier = "NewSiliconCo";
                s.Cpu.InstructionArchitecture = "RiscV64";
                s.Cpu.InstructionSetExtensions = new List<string> { "RVV-2.0" };
                s.Gpus.Clear();
                s.Gpus.Add(NewGpu(0x7A11, 0x0001, discrete: true, vramGb: 512, driver: "61.0.1.1"));
                s.Memory.Modules.ForEach(m => m.SmbiosMemoryType = 0x30);
                s.Windows.BuildNumber = "40000";
            }));

            Assert.Equal("Quantum Lattice QX-99 (2031)", profile.Cpu.Model.Value);
            Assert.Equal(CpuVendorKind.Other, profile.Cpu.Vendor.Value);
            Assert.Equal("NewSiliconCo", profile.Cpu.VendorIdentifier.Value);
            Assert.Equal(CpuArchitectureKind.Other, profile.Cpu.Architecture.Value);
            Assert.Contains("RVV-2.0", profile.Cpu.InstructionSetExtensions.Value!);
            Assert.Equal(GpuVendorKind.Other, profile.Gpus[0].Vendor.Value);
            Assert.Equal((long)(512 * GiB), profile.Gpus[0].DedicatedVideoMemoryBytes.Value);
            Assert.Equal(new Version(6, 1), profile.Gpus[0].WddmVersion.Value);
            Assert.Equal(HardwareFieldStatus.Unknown, profile.Memory.Generation.Status);
            Assert.True(profile.OperatingSystem.IsFutureBuild.Value);
        }

        [Fact]
        public void FirmwareAndPlatform_ReportOnlyWhatIsExposed()
        {
            var legacyBios = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Firmware.FirmwareTypeRaw = 1;
                s.Firmware.SecureBootRegistryValue = null;
                s.Firmware.TpmServicePresent = false;
                s.Manufacturer = "To Be Filled By O.E.M.";
                s.BatteryFlagRaw = 255;
            })).Platform;
            Assert.Equal(FirmwareKind.LegacyBios, legacyBios.Firmware.Value);
            Assert.Equal(HardwareFieldStatus.Unsupported, legacyBios.SecureBootEnabled.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, legacyBios.TpmPresent.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, legacyBios.Manufacturer.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, legacyBios.HasSystemBattery.Status);

            var laptop = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.BatteryFlagRaw = 1)).Platform;
            Assert.True(laptop.HasSystemBattery.Value);
            Assert.True(laptop.SecureBootEnabled.Value);
            Assert.Equal(FirmwareKind.Uefi, laptop.Firmware.Value);
        }

        // ── Windows builds ──────────────────────────────────────────────────

        [Theory]
        [InlineData("7601", "Windows 7 Ultimate")]
        [InlineData("9600", "Windows 8.1 Pro")]
        [InlineData("10240", "Windows 10 Pro")]
        public void UnsupportedWindowsBuilds_AreDetectedAsUnsupported_WithoutCrashing(string build, string product)
        {
            var os = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Windows.BuildNumber = build;
                s.Windows.ProductName = product;
                s.Windows.DisplayVersion = "";
            })).OperatingSystem;

            Assert.Equal(int.Parse(build), os.Build.Value);
            Assert.Equal(HardwareFieldStatus.Detected, os.IsSupported.Status);
            Assert.False(os.IsSupported.Value);
            Assert.Equal("Unsupported", os.SupportTier.Value);
            Assert.False(string.IsNullOrWhiteSpace(os.CompatibilityReason));
            Assert.Equal(HardwareFieldStatus.Unavailable, os.DisplayVersion.Status);
        }

        [Fact]
        public void SupportedBuild_ExposesFeatureMatrix_AndUnknownBuildDoesNot()
        {
            var os = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot()).OperatingSystem;
            Assert.True(os.IsSupported.Value);
            Assert.True(os.Features["GameMode"].Value);
            Assert.All(os.Features.Values, f => Assert.Equal(HardwareFieldStatus.Detected, f.Status));

            var unknown = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Windows.BuildNumber = "")).OperatingSystem;
            Assert.Equal(HardwareFieldStatus.Unknown, unknown.IsSupported.Status);
            Assert.Empty(unknown.Features);

            // The V4 device context supplies the build when the snapshot cannot.
            var fromContext = UniversalHardwareProfileBuilder.Build(
                NewAttributedSnapshot(s => s.Windows.BuildNumber = ""),
                new DeviceOsContextSnapshot { BuildNumber = 22631, EditionId = "Core", OsName = "Windows 11 Home" }).OperatingSystem;
            Assert.Equal(22631, fromContext.Build.Value);
            Assert.Equal("UniversalDeviceEligibilityProbe", fromContext.Build.Source);
        }

        // ── Fingerprint, cache invalidation, change detection, failures ─────

        [Fact]
        public void Fingerprint_IgnoresRuntimeValues_ButChangesWithHardwareOrDrivers()
        {
            string baseline = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot()).Fingerprint;
            string runtimeOnly = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s =>
            {
                s.Storage.Devices[0].VolumeFreeBytes = 1;
                s.Memory.AvailablePhysicalGb = 1;
                s.TimestampUtc = s.TimestampUtc.AddHours(3);
            })).Fingerprint;
            string newDriver = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Gpus[0].DriverVersion = "32.0.15.7000")).Fingerprint;
            string moreRam = UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => { s.Memory.InstalledPhysicalGb = 32; s.Memory.UsablePhysicalGb = 31.8; })).Fingerprint;

            Assert.Equal(baseline, runtimeOnly);
            Assert.NotEqual(baseline, newDriver);
            Assert.NotEqual(baseline, moreRam);
        }

        private sealed class FakeSnapshotSource
        {
            public Func<HardwareSnapshot> Factory { get; set; } = () => NewAttributedSnapshot();
            public int Calls { get; private set; }
            public int ForcedCalls { get; private set; }
            public bool Throw { get; set; }
            private HardwareSnapshot? _cached;

            public HardwareSnapshot? Get(bool force)
            {
                Calls++;
                if (force) ForcedCalls++;
                if (Throw) throw new InvalidOperationException("Simulated detection failure.");
                if (force || _cached == null) _cached = Factory();
                return _cached;
            }
        }

        private sealed class FakeChangeSignal : IHardwareChangeSignal
        {
            public string? Token { get; set; } = "token-A";
            public int Calls { get; private set; }
            public string? ComputeToken() { Calls++; return Token; }
        }

        private sealed class FakeRuntimeSource : IRuntimeConditionSource
        {
            public int Calls { get; private set; }
            public Func<RuntimeConditionsSample> Factory { get; set; } = () => new RuntimeConditionsSample
            {
                AcLineStatus = 1, BatteryLifePercent = 255, ActivePowerSchemeId = Guid.Empty.ToString(),
                PowerModeOverlayUnsupported = true, AvailablePhysicalBytes = 4L << 30, MemoryLoadPercent = 40, ProcessorFrequencyLimited = false
            };
            public RuntimeConditionsSample Sample() { Calls++; return Factory(); }
        }

        private static (UniversalHardwareProfileProvider Provider, FakeSnapshotSource Snap, FakeChangeSignal Signal, FakeRuntimeSource Runtime, Func<DateTime, DateTime> Advance, SimulatedDeviceAdapter Adapter)
            NewProvider()
        {
            var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            var snap = new FakeSnapshotSource();
            var signal = new FakeChangeSignal();
            var runtime = new FakeRuntimeSource();
            var adapter = new SimulatedDeviceAdapter();
            var provider = new UniversalHardwareProfileProvider(snap.Get, () => adapter, runtime, signal, () => now,
                runtimeTtl: TimeSpan.FromSeconds(5), changeCheckInterval: TimeSpan.FromSeconds(60));
            return (provider, snap, signal, runtime, delta => now = now.Add(delta - DateTime.MinValue), adapter);
        }

        [Fact]
        public void Provider_CachesProfile_AndDoesNotRepeatQueries()
        {
            var (provider, snap, signal, runtime, advance, _) = NewProvider();

            var first = provider.GetCurrent();
            var second = provider.GetCurrent();
            advance(DateTime.MinValue.AddSeconds(2));
            var third = provider.GetCurrent();

            Assert.Same(first.Hardware, second.Hardware);
            Assert.Same(first.Hardware, third.Hardware);
            Assert.Same(first.Runtime, third.Runtime);
            Assert.Equal(1, provider.HardwareRebuildCount);
            Assert.Equal(0, snap.ForcedCalls);
            Assert.Equal(1, signal.Calls);
            Assert.Equal(1, runtime.Calls);
            Assert.Equal(1, first.Revision);
        }

        [Fact]
        public void Provider_RuntimeConditions_ExpireIndependentlyOfHardware()
        {
            var (provider, _, _, runtime, advance, _) = NewProvider();
            var first = provider.GetCurrent();
            advance(DateTime.MinValue.AddSeconds(6));
            var later = provider.GetCurrent();

            Assert.Same(first.Hardware, later.Hardware);
            Assert.NotSame(first.Runtime, later.Runtime);
            Assert.Equal(2, runtime.Calls);
            Assert.Equal(1, provider.HardwareRebuildCount);
        }

        [Fact]
        public void Provider_HardwareChangeSignal_InvalidatesStaleProfile_AndRaisesEvent()
        {
            var (provider, snap, signal, _, advance, _) = NewProvider();
            AdaptiveDeviceProfile? changed = null;
            provider.HardwareProfileChanged += p => changed = p;

            var before = provider.GetCurrent();

            // Within the check interval a new token is not even computed.
            signal.Token = "token-B";
            snap.Factory = () => NewAttributedSnapshot(s => s.Gpus[0].DriverVersion = "32.0.15.9999");
            advance(DateTime.MinValue.AddSeconds(30));
            Assert.Same(before.Hardware, provider.GetCurrent().Hardware);

            // After the interval the changed token forces a re-detection.
            advance(DateTime.MinValue.AddSeconds(31));
            var after = provider.GetCurrent();

            Assert.Equal(1, snap.ForcedCalls);
            Assert.NotEqual(before.Hardware.Fingerprint, after.Hardware.Fingerprint);
            Assert.Equal("32.0.15.9999", after.Hardware.Gpus[0].DriverVersion.Value);
            Assert.Equal(before.Revision + 1, after.Revision);
            Assert.NotNull(changed);
            Assert.Equal(after.Revision, changed!.Revision);

            // Unchanged token after the next interval: no further detection.
            advance(DateTime.MinValue.AddSeconds(61));
            Assert.Same(after.Hardware, provider.GetCurrent().Hardware);
            Assert.Equal(1, snap.ForcedCalls);
        }

        [Fact]
        public void Provider_InvalidateAndNewSourceSnapshot_TriggerRebuild_WithoutRevisionChurn()
        {
            var (provider, snap, _, _, _, _) = NewProvider();
            var first = provider.GetCurrent();

            provider.Invalidate();
            var second = provider.GetCurrent();
            Assert.Equal(1, snap.ForcedCalls);
            Assert.NotSame(first.Hardware, second.Hardware);
            Assert.Equal(first.Hardware.Fingerprint, second.Hardware.Fingerprint);
            Assert.Equal(first.Revision, second.Revision); // same hardware → same revision

            var third = provider.GetCurrent(forceRefresh: true);
            Assert.Equal(2, snap.ForcedCalls);
            Assert.Equal(first.Revision, third.Revision);
        }

        [Fact]
        public void Provider_DetectionFailures_DegradeGracefully_AndRetry()
        {
            var (provider, snap, _, runtime, _, adapter) = NewProvider();
            snap.Throw = true;
            runtime.Factory = () => throw new InvalidOperationException("Simulated runtime API failure.");

            var failed = provider.GetCurrent();
            Assert.True(failed.Hardware.IsPartial);
            Assert.Equal(HardwareFieldStatus.Unavailable, failed.Runtime.PowerSource.Status);
            Assert.Contains("Simulated runtime API failure", failed.Runtime.PowerSource.Note);
            Assert.Equal(HardwareFieldStatus.Detected, failed.Runtime.IsElevated.Status); // V4 context still available

            snap.Throw = false;
            runtime.Factory = () => new RuntimeConditionsSample { AcLineStatus = 0, BatteryLifePercent = 37 };
            var recovered = provider.GetCurrent();
            Assert.False(recovered.Hardware.IsPartial);
            Assert.Equal(PowerSourceKind.Battery, recovered.Runtime.PowerSource.Value);
            Assert.Equal(37, recovered.Runtime.BatteryPercent.Value);
            Assert.Equal(HardwareFieldStatus.Unavailable, recovered.Runtime.ProcessorFrequencyLimited.Status);
        }

        [Fact]
        public void Provider_AdapterFailure_LeavesSessionContextUnknown()
        {
            var provider = new UniversalHardwareProfileProvider(
                _ => NewAttributedSnapshot(),
                () => throw new UnauthorizedAccessException("Simulated access denied."),
                new FakeRuntimeSource());
            var profile = provider.GetCurrent();
            Assert.Equal(HardwareFieldStatus.Unknown, profile.Runtime.IsElevated.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, profile.Hardware.Platform.IsModernStandby.Status);
            Assert.Equal(HardwareFieldStatus.Detected, profile.Hardware.Cpu.Model.Status);
        }

        [Fact]
        public void RuntimeConditions_MapRawPowerStates()
        {
            var unknownAc = UniversalHardwareProfileProvider.BuildRuntime(new RuntimeConditionsSample { AcLineStatus = 255, BatteryLifePercent = 255 }, null, DateTime.UtcNow);
            Assert.Equal(HardwareFieldStatus.Unknown, unknownAc.PowerSource.Status);
            Assert.Equal(HardwareFieldStatus.Unavailable, unknownAc.BatteryPercent.Status);
            Assert.Equal(HardwareFieldStatus.Unknown, unknownAc.IsElevated.Status);

            var limited = UniversalHardwareProfileProvider.BuildRuntime(new RuntimeConditionsSample { AcLineStatus = 1, ProcessorFrequencyLimited = true, MemoryLoadPercent = 101 }, null, DateTime.UtcNow);
            Assert.Equal(PowerSourceKind.Ac, limited.PowerSource.Value);
            Assert.True(limited.ProcessorFrequencyLimited.Value);
            Assert.Equal(HardwareFieldStatus.Unavailable, limited.MemoryLoadPercent.Status);
        }

        [Fact]
        public void DetectionDiagnostics_TrackLatestOutcomePerSection()
        {
            var d = new HardwareDetectionDiagnostics();
            d.MarkFailed("Gpu", "first failure");
            Assert.False(d.IsCompleted("Gpu"));
            Assert.True(d.TryGetFailure("Gpu", out var r));
            Assert.Equal("first failure", r);
            d.MarkCompleted("gpu");
            Assert.True(d.IsCompleted("Gpu"));
            Assert.False(d.TryGetFailure("Gpu", out _));
            Assert.Empty(d.Failures);
        }

        // ── Separation of concerns: detection never authorizes or executes ──

        [Fact]
        public void Provider_NeverProbesWritesOrServices_OnTheDeviceAdapter()
        {
            var (provider, _, _, _, _, adapter) = NewProvider();
            bool registryProbed = false, serviceProbed = false;
            adapter.RegistryProbeOverride = (_, _, _, _, _) => { registryProbed = true; return new RegistryWriteProbeResult(); };
            adapter.ServiceProbeOverride = _ => { serviceProbed = true; return new ServiceProbeResult(); };

            provider.GetCurrent();
            provider.GetCurrent(forceRefresh: true);

            Assert.False(registryProbed);
            Assert.False(serviceProbed);
        }

        [Fact]
        public void ProfileContracts_AreReadOnlyDataWithoutExecutionSurface()
        {
            var types = new[]
            {
                typeof(AdaptiveDeviceProfile), typeof(UniversalHardwareProfile), typeof(RuntimeConditionsProfile),
                typeof(CpuCapabilityProfile), typeof(GpuCapabilityProfile), typeof(MemoryCapabilityProfile),
                typeof(StorageDeviceProfile), typeof(PlatformFirmwareProfile), typeof(OperatingSystemProfile)
            };
            foreach (var t in types)
            {
                var methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(m => !m.IsSpecialName).ToList();
                Assert.True(methods.Count == 0, $"{t.Name} exposes behavior: {string.Join(", ", methods.Select(m => m.Name))}");
                foreach (var p in t.GetProperties())
                {
                    var setter = p.SetMethod;
                    if (setter == null) continue;
                    bool initOnly = setter.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.FullName == "System.Runtime.CompilerServices.IsExternalInit");
                    Assert.True(initOnly, $"{t.Name}.{p.Name} is mutable after construction.");
                }
            }
        }

        [Fact]
        public void WorkloadRequirements_AreAssessedSeparately_AndUnknownIsIndeterminate()
        {
            var requirement = new WorkloadHardwareRequirement
            {
                Workload = AdaptiveWorkloadClass.Rendering,
                MinimumLogicalProcessors = 8,
                MinimumInstalledMemoryBytes = 16L << 30,
                MinimumDedicatedVideoMemoryBytes = 8L << 30,
                RequiresDiscreteGpu = true,
                RequiresSolidStateSystemVolume = true
            };

            var met = UniversalHardwareProfileBuilder.AssessWorkload(UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot()), requirement);
            Assert.Equal(RequirementOutcome.Met, met.Overall);

            var notMet = UniversalHardwareProfileBuilder.AssessWorkload(UniversalHardwareProfileBuilder.Build(NewAttributedSnapshot(s => s.Gpus[0].IsDiscrete = false)), requirement);
            Assert.Equal(RequirementOutcome.NotMet, notMet.Overall);

            var unknown = UniversalHardwareProfileBuilder.AssessWorkload(UniversalHardwareProfileBuilder.Build(new HardwareSnapshot { Cpu = new CpuHardwareSnapshot { LogicalProcessors = 0 } }), requirement);
            Assert.Equal(RequirementOutcome.Indeterminate, unknown.Overall);
            Assert.DoesNotContain(unknown.Checks, c => c.Outcome == RequirementOutcome.Met && c.Requirement == "SolidStateSystemVolume");
        }
    }

    /// <summary>Verifies the default wiring path through the process-wide V4 probe adapter (shared static → serialized).</summary>
    [Collection("DeviceProbeTests")]
    public sealed class UniversalAdaptiveHardwareProfileProbeWiringTests
    {
        [Fact]
        public void Provider_ReadsSessionContextFromTheSharedV4Probe()
        {
            var sim = new SimulatedDeviceAdapter();
            sim.Context.IsElevated = false;
            sim.Context.IsModernStandby = true;
            sim.Context.HasPendingServicingReboot = true;
            sim.ActiveUserSidValue = null;
            sim.Context.ActiveUserSid = null;
            try
            {
                UniversalDeviceEligibilityProbe.SetAdapter(sim);
                var provider = new UniversalHardwareProfileProvider(
                    _ => UniversalAdaptiveHardwareProfileTests.NewAttributedSnapshot(),
                    () => UniversalDeviceEligibilityProbe.Current,
                    new StaticRuntimeSource());

                var profile = provider.GetCurrent();
                Assert.False(profile.Runtime.IsElevated.Value);
                Assert.False(profile.Runtime.HasActiveUserSession.Value);
                Assert.True(profile.Runtime.HasPendingServicingReboot.Value);
                Assert.True(profile.Hardware.Platform.IsModernStandby.Value);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        private sealed class StaticRuntimeSource : IRuntimeConditionSource
        {
            public RuntimeConditionsSample Sample() => new() { AcLineStatus = 1 };
        }
    }
}
