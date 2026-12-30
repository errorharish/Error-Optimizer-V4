#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Pure normalizer: converts the existing <see cref="HardwareSnapshot"/> (from HardwareDetectionService) and the V4
    /// <see cref="DeviceOsContextSnapshot"/> (from UniversalDeviceEligibilityProbe) into a status-tagged
    /// <see cref="UniversalHardwareProfile"/>. Performs no I/O, never throws for partial or invalid input, never mutates
    /// the system, and never upgrades a model-name inference to a Detected capability.
    /// </summary>
    public static class UniversalHardwareProfileBuilder
    {
        private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
        private const string Unattributed = "Unattributed snapshot";

        /// <summary>Detection sections the normalized profile depends on.</summary>
        private static readonly string[] ProfileSections =
        {
            HardwareDetectionSections.Cpu, HardwareDetectionSections.CpuInstructionSet, HardwareDetectionSections.SystemIdentity,
            HardwareDetectionSections.Memory, HardwareDetectionSections.MemoryModules, HardwareDetectionSections.Gpu,
            HardwareDetectionSections.OperatingSystem, HardwareDetectionSections.Power, HardwareDetectionSections.Storage,
            HardwareDetectionSections.Firmware, HardwareDetectionSections.FirmwareVirtualization, HardwareDetectionSections.Thermal
        };

        public static UniversalHardwareProfile Build(HardwareSnapshot? snapshot, DeviceOsContextSnapshot? osContext = null)
        {
            var issues = new List<string>();
            if (snapshot == null)
            {
                issues.Add("No hardware snapshot was available.");
                return Finish(new UniversalHardwareProfile
                {
                    DetectedAtUtc = DateTime.UtcNow,
                    IsAttributed = false,
                    IsPartial = true,
                    DetectionIssues = issues
                });
            }

            var gate = new SectionGate(snapshot.Diagnostics);
            if (!gate.IsAttributed)
                issues.Add("Snapshot carries no detection provenance; fields that cannot be validated are reported as Unknown.");
            else
            {
                var failures = snapshot.Diagnostics!.Failures;
                foreach (var f in failures)
                    issues.Add($"{f.Key}: {f.Value}");
                foreach (var section in ProfileSections)
                    if (!failures.ContainsKey(section) && !snapshot.Diagnostics.IsCompleted(section))
                        issues.Add($"{section}: detection did not run.");
            }

            CpuCapabilityProfile cpu = Safe(() => BuildCpu(snapshot, gate), new CpuCapabilityProfile(), "Cpu", issues);
            var (gpuCount, gpus) = Safe(() => BuildGpus(snapshot, gate),
                (ProfileField<int>.Unavailable("GPU normalization failed."), (IReadOnlyList<GpuCapabilityProfile>)Array.Empty<GpuCapabilityProfile>()), "Gpu", issues);
            MemoryCapabilityProfile memory = Safe(() => BuildMemory(snapshot, gate), new MemoryCapabilityProfile(), "Memory", issues);
            var (storageCount, storage) = Safe(() => BuildStorage(snapshot, gate),
                (ProfileField<int>.Unavailable("Storage normalization failed."), (IReadOnlyList<StorageDeviceProfile>)Array.Empty<StorageDeviceProfile>()), "Storage", issues);
            PlatformFirmwareProfile platform = Safe(() => BuildPlatform(snapshot, gate, osContext), new PlatformFirmwareProfile(), "Platform", issues);
            OperatingSystemProfile os = Safe(() => BuildOs(snapshot, gate, osContext), new OperatingSystemProfile(), "OperatingSystem", issues);
            NetworkCapabilityProfile network = Safe(() => BuildNetwork(snapshot, gate), new NetworkCapabilityProfile(), "Network", issues);
            PeripheralCapabilityProfile peripherals = Safe(() => BuildPeripherals(snapshot, gate), new PeripheralCapabilityProfile(), "Peripherals", issues);
            ProfileField<DeviceClassificationKind> deviceClass = Safe(() => ClassifyDevice(snapshot, cpu, memory, platform, os, peripherals, gate),
                ProfileField<DeviceClassificationKind>.Unknown("Device classification failed."), "DeviceClassification", issues);

            return Finish(new UniversalHardwareProfile
            {
                DetectedAtUtc = snapshot.TimestampUtc == default ? DateTime.UtcNow : snapshot.TimestampUtc,
                IsAttributed = gate.IsAttributed,
                IsPartial = !gate.IsAttributed || issues.Count > 0,
                DetectionIssues = issues,
                Cpu = cpu,
                GpuCount = gpuCount,
                Gpus = gpus,
                Memory = memory,
                StorageDeviceCount = storageCount,
                Storage = storage,
                Platform = platform,
                OperatingSystem = os,
                DeviceClassification = deviceClass,
                Network = network,
                Peripherals = peripherals
            });
        }

        // ── CPU ─────────────────────────────────────────────────────────────

        private static CpuCapabilityProfile BuildCpu(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.Check(HardwareDetectionSections.Cpu, out var st, out var why))
            {
                return new CpuCapabilityProfile
                {
                    Model = Fail<string>(st, why), Vendor = Fail<CpuVendorKind>(st, why), VendorIdentifier = Fail<string>(st, why),
                    Architecture = Fail<CpuArchitectureKind>(st, why), PhysicalCores = Fail<int>(st, why), LogicalProcessors = Fail<int>(st, why),
                    SimultaneousMultithreading = Fail<bool>(st, why), IsHybrid = Fail<bool>(st, why), PerformanceCores = Fail<int>(st, why),
                    EfficiencyCores = Fail<int>(st, why), L3CacheDomains = Fail<int>(st, why), HasAsymmetricL3Cache = Fail<bool>(st, why),
                    BaseFrequencyGhz = Fail<double>(st, why), InstructionSetExtensions = BuildIsa(snap, gate)
                };
            }

            var c = snap.Cpu ?? new CpuHardwareSnapshot();
            string src = gate.Source("Registry CentralProcessor\\0");

            var model = IsMeaningful(c.Name, "Processor")
                ? ProfileField<string>.Detected(c.Name.Trim(), src)
                : ProfileField<string>.Unavailable("Processor name string not reported.");

            ProfileField<CpuVendorKind> vendor;
            ProfileField<string> vendorId;
            if (!string.IsNullOrWhiteSpace(c.VendorIdentifier))
            {
                vendorId = ProfileField<string>.Detected(c.VendorIdentifier.Trim(), src);
                vendor = ProfileField<CpuVendorKind>.Detected(MapCpuVendor(c.VendorIdentifier), gate.Source("CPUID vendor identifier"));
            }
            else
            {
                vendorId = ProfileField<string>.Unavailable("CPUID vendor identifier not reported.");
                // The brand string is a model name, not authoritative evidence: never infer the vendor from it.
                vendor = ProfileField<CpuVendorKind>.Unknown("CPUID vendor identifier not reported; the processor brand string is not used as evidence.");
            }

            var arch = MapCpuArchitecture(c.InstructionArchitecture);
            var architecture = arch == CpuArchitectureKind.Unknown
                ? ProfileField<CpuArchitectureKind>.Unknown("OS architecture not probed.")
                : ProfileField<CpuArchitectureKind>.Detected(arch, gate.Source("RuntimeInformation.OSArchitecture"));

            var logical = c.LogicalProcessors > 0
                ? ProfileField<int>.Detected(c.LogicalProcessors, gate.Source("Windows logical processor count"))
                : ProfileField<int>.Unavailable($"Invalid logical processor count ({c.LogicalProcessors}).");

            ProfileField<int> physical, pCores, eCores, l3;
            ProfileField<bool> smt, hybrid, asymL3;
            if (c.IsTopologyExact && c.PhysicalCores > 0)
            {
                string tsrc = gate.Source(string.IsNullOrWhiteSpace(c.TopologySource) ? "GetLogicalProcessorInformationEx" : c.TopologySource);
                physical = ProfileField<int>.Detected(c.PhysicalCores, tsrc);
                smt = logical.IsDetected
                    ? ProfileField<bool>.Detected(logical.Value > c.PhysicalCores, tsrc)
                    : ProfileField<bool>.Unknown("Logical processor count unavailable.");
                bool isHybrid = c.IsHybridCpu && c.PerformanceCores > 0 && c.EfficientCores > 0;
                hybrid = ProfileField<bool>.Detected(isHybrid, gate.Source("Processor efficiency classes"));
                if (isHybrid)
                {
                    pCores = ProfileField<int>.Detected(c.PerformanceCores, tsrc);
                    eCores = ProfileField<int>.Detected(c.EfficientCores, tsrc);
                }
                else
                {
                    pCores = ProfileField<int>.Unsupported("Uniform core topology: Windows reports a single efficiency class.");
                    eCores = ProfileField<int>.Unsupported("Uniform core topology: Windows reports a single efficiency class.");
                }
            }
            else
            {
                const string why2 = "Core topology was not read exactly from GetLogicalProcessorInformationEx; estimates are not reported.";
                physical = ProfileField<int>.Unknown(why2);
                smt = ProfileField<bool>.Unknown(why2);
                hybrid = ProfileField<bool>.Unknown(why2);
                pCores = ProfileField<int>.Unknown(why2);
                eCores = ProfileField<int>.Unknown(why2);
            }

            var l3Sizes = (c.L3CacheSizesBytes ?? new List<long>()).Where(x => x > 0).ToList();
            if (l3Sizes.Count > 0)
            {
                l3 = ProfileField<int>.Detected(l3Sizes.Count, gate.Source("Cache relationship (L3)"));
                asymL3 = ProfileField<bool>.Detected(l3Sizes.Distinct().Count() > 1, gate.Source("Cache relationship (L3)"));
            }
            else
            {
                l3 = ProfileField<int>.Unavailable("No L3 cache relationships reported.");
                asymL3 = ProfileField<bool>.Unavailable("No L3 cache relationships reported.");
            }

            var freq = IsFinitePositive(c.BaseFrequencyGhz)
                ? ProfileField<double>.Detected(c.BaseFrequencyGhz, gate.Source("Registry ~MHz (nominal)"))
                : ProfileField<double>.Unavailable("Nominal frequency not reported.");

            return new CpuCapabilityProfile
            {
                Model = model, Vendor = vendor, VendorIdentifier = vendorId, Architecture = architecture,
                PhysicalCores = physical, LogicalProcessors = logical, SimultaneousMultithreading = smt, IsHybrid = hybrid,
                PerformanceCores = pCores, EfficiencyCores = eCores, L3CacheDomains = l3, HasAsymmetricL3Cache = asymL3,
                BaseFrequencyGhz = freq, InstructionSetExtensions = BuildIsa(snap, gate)
            };
        }

        private static ProfileField<IReadOnlyList<string>> BuildIsa(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.Check(HardwareDetectionSections.CpuInstructionSet, out var st, out var why))
                return Fail<IReadOnlyList<string>>(st, why);
            if (snap.Cpu == null || !snap.Cpu.InstructionSetProbed)
                return ProfileField<IReadOnlyList<string>>.Unknown("Instruction-set probe did not run.");
            return ProfileField<IReadOnlyList<string>>.Detected(
                (snap.Cpu.InstructionSetExtensions ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                gate.Source("Runtime hardware intrinsics"));
        }

        internal static CpuVendorKind MapCpuVendor(string raw)
        {
            string v = (raw ?? string.Empty).Trim();
            if (v.Length == 0) return CpuVendorKind.Unknown;
            if (v.Equals("GenuineIntel", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(v, @"\bIntel\b", RegexOptions.IgnoreCase)) return CpuVendorKind.Intel;
            if (v.Equals("AuthenticAMD", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(v, @"\bAMD\b", RegexOptions.IgnoreCase)) return CpuVendorKind.Amd;
            if (v.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)) return CpuVendorKind.Qualcomm;
            return CpuVendorKind.Other;
        }

        internal static CpuArchitectureKind MapCpuArchitecture(string? raw)
        {
            string v = (raw ?? string.Empty).Trim();
            if (v.Length == 0) return CpuArchitectureKind.Unknown;
            if (v.Equals("Arm64", StringComparison.OrdinalIgnoreCase) || v.Equals("AArch64", StringComparison.OrdinalIgnoreCase)) return CpuArchitectureKind.Arm64;
            if (v.Equals("Arm", StringComparison.OrdinalIgnoreCase) || v.Equals("Armv6", StringComparison.OrdinalIgnoreCase)) return CpuArchitectureKind.Arm;
            if (v.Equals("X64", StringComparison.OrdinalIgnoreCase) || v.Equals("AMD64", StringComparison.OrdinalIgnoreCase)) return CpuArchitectureKind.X64;
            if (v.Equals("X86", StringComparison.OrdinalIgnoreCase)) return CpuArchitectureKind.X86;
            return CpuArchitectureKind.Other;
        }

        // ── GPU ─────────────────────────────────────────────────────────────

        private static (ProfileField<int>, IReadOnlyList<GpuCapabilityProfile>) BuildGpus(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.Check(HardwareDetectionSections.Gpu, out var st, out var why))
                return (Fail<int>(st, why), Array.Empty<GpuCapabilityProfile>());

            var list = snap.Gpus ?? new List<GpuDeviceSnapshot>();
            if (list.Count == 0)
            {
                return (ProfileField<int>.Unavailable("No hardware display adapter was enumerated (vendor driver missing, Microsoft Basic Display only, or headless device)."),
                    Array.Empty<GpuCapabilityProfile>());
            }

            int osBuild = snap.Windows?.Build ?? 0;
            bool osBuildKnown = osBuild > 0 && (!gate.IsAttributed || gate.Diagnostics!.IsCompleted(HardwareDetectionSections.OperatingSystem));

            var result = new List<GpuCapabilityProfile>();
            for (int i = 0; i < list.Count; i++)
            {
                var g = list[i];
                if (g == null) continue;
                result.Add(BuildGpu(i, g, gate, osBuildKnown ? osBuild : 0));
            }
            return (ProfileField<int>.Detected(result.Count, gate.Source("Display class registry + DXGI")), result);
        }

        private static GpuCapabilityProfile BuildGpu(int index, GpuDeviceSnapshot g, SectionGate gate, int osBuild)
        {
            bool dxgiMatched = g.VendorId != 0;
            int pciVendor = (int)g.VendorId;
            int pciDevice = (int)g.PciDeviceId;
            string pciSource = "DXGI adapter descriptor";
            if (pciVendor == 0 && TryParsePciId(g.DeviceId, "VEN_", out int venFromId))
            {
                pciVendor = venFromId;
                pciSource = "PnP hardware ID";
                if (TryParsePciId(g.DeviceId, "DEV_", out int devFromId)) pciDevice = devFromId;
            }

            ProfileField<GpuVendorKind> vendor;
            if (pciVendor != 0)
                vendor = ProfileField<GpuVendorKind>.Detected(MapPciVendor(pciVendor), gate.Source(pciSource));
            else
                // Without a PCI vendor ID the snapshot's vendor comes from the adapter name/provider text: not evidence.
                vendor = ProfileField<GpuVendorKind>.Unknown("No PCI vendor ID reported; adapter name and provider text are not used as evidence.");

            var placement = dxgiMatched
                ? ProfileField<GpuPlacementKind>.Detected(g.IsDiscrete ? GpuPlacementKind.Discrete : GpuPlacementKind.Integrated, gate.Source("DXGI adapter memory topology"))
                : ProfileField<GpuPlacementKind>.Unknown("Adapter not matched to a DXGI hardware adapter; name-based placement is not reported.");

            ProfileField<long> vram, shared;
            if (dxgiMatched)
            {
                vram = GbToBytes(g.VramGb, "DXGI DedicatedVideoMemory", gate, allowZero: true);
                shared = GbToBytes(g.SharedVramGb, "DXGI SharedSystemMemory", gate, allowZero: true);
            }
            else
            {
                vram = ProfileField<long>.Unavailable("Dedicated video memory is only reported for DXGI-matched adapters.");
                shared = ProfileField<long>.Unavailable("Shared system memory is only reported for DXGI-matched adapters.");
            }

            bool hasDriver = IsMeaningful(g.DriverVersion, "Unavailable", "Unknown");
            var driver = hasDriver
                ? ProfileField<string>.Detected(g.DriverVersion.Trim(), gate.Source("Display class registry DriverVersion"))
                : ProfileField<string>.Unavailable("No vendor driver version reported (driver missing or Microsoft Basic Display Adapter in use).");
            var driverDate = IsMeaningful(g.DriverDate, "Unavailable", "Unknown")
                ? ProfileField<string>.Detected(g.DriverDate.Trim(), gate.Source("Display class registry DriverDate"))
                : ProfileField<string>.Unavailable("Driver date not reported.");

            ProfileField<Version> wddm = hasDriver && TryDecodeWddmVersion(g.DriverVersion, out var wv)
                ? ProfileField<Version>.Detected(wv, gate.Source("Windows driver version numbering"))
                : ProfileField<Version>.Unknown(hasDriver
                    ? "Driver version does not follow the WDDM 2.0+ numbering scheme."
                    : "No vendor driver; WDDM version unknown.");

            ProfileField<bool> hagsPrereq;
            if (osBuild > 0 && osBuild < 19041)
                hagsPrereq = ProfileField<bool>.Detected(false, gate.Source("OS build"), $"Windows build {osBuild} is below 19041.");
            else if (!hasDriver)
                hagsPrereq = ProfileField<bool>.Detected(false, gate.Source("Display driver"), "No vendor WDDM driver is installed.");
            else if (wddm.IsDetected && wddm.Value! < new Version(2, 7))
                hagsPrereq = ProfileField<bool>.Detected(false, gate.Source("WDDM version"), $"WDDM {wddm.Value} is below 2.7.");
            else
                hagsPrereq = ProfileField<bool>.Unknown("OS and driver prerequisites are not provably missing, but hardware support is not exposed by an OS API.");

            return new GpuCapabilityProfile
            {
                Index = index,
                Name = IsMeaningful(g.Name, "Display Adapter")
                    ? ProfileField<string>.Detected(g.Name.Trim(), gate.Source("Display class registry / DXGI"))
                    : ProfileField<string>.Unavailable("Adapter name not reported."),
                Vendor = vendor,
                PciVendorId = pciVendor != 0 ? ProfileField<int>.Detected(pciVendor, gate.Source(pciSource)) : ProfileField<int>.Unavailable("PCI vendor ID not reported."),
                PciDeviceId = pciDevice != 0 ? ProfileField<int>.Detected(pciDevice, gate.Source(pciSource)) : ProfileField<int>.Unavailable("PCI device ID not reported."),
                Placement = placement,
                DedicatedVideoMemoryBytes = vram,
                SharedSystemMemoryBytes = shared,
                DriverVersion = driver,
                DriverDate = driverDate,
                WddmVersion = wddm,
                Architecture = ProfileField<string>.Unsupported("No OS-level API reports GPU microarchitecture; model-name inference is deliberately not used."),
                HardwareSchedulingPrerequisitesMet = hagsPrereq,
                IsPrimary = g.IsPrimary
            };
        }

        internal static GpuVendorKind MapPciVendor(int vendorId) => vendorId switch
        {
            0x10DE => GpuVendorKind.Nvidia,
            0x1002 or 0x1022 => GpuVendorKind.Amd,
            0x8086 or 0x8087 => GpuVendorKind.Intel,
            0x5143 or 0x17CB or 0x4D4F4351 => GpuVendorKind.Qualcomm,
            0x1414 => GpuVendorKind.Microsoft,
            _ => GpuVendorKind.Other
        };

        internal static bool TryParsePciId(string? hardwareId, string prefix, out int id)
        {
            id = 0;
            if (string.IsNullOrWhiteSpace(hardwareId)) return false;
            var m = Regex.Match(hardwareId, Regex.Escape(prefix) + "([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id != 0;
        }

        /// <summary>
        /// Decodes the WDDM version from a Windows display driver version (first field NN → WDDM N.N, e.g. 31.0.101.5590 → 3.1).
        /// Only fields 20–99 follow the scheme; older or vendor-specific formats return false.
        /// </summary>
        internal static bool TryDecodeWddmVersion(string? driverVersion, out Version version)
        {
            version = new Version(0, 0);
            if (string.IsNullOrWhiteSpace(driverVersion)) return false;
            var first = driverVersion.Trim().Split('.')[0];
            if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out int field)) return false;
            if (field < 20 || field > 99) return false;
            version = new Version(field / 10, field % 10);
            return true;
        }

        // ── Memory ──────────────────────────────────────────────────────────

        private static MemoryCapabilityProfile BuildMemory(HardwareSnapshot snap, SectionGate gate)
        {
            var m = snap.Memory ?? new MemoryHardwareSnapshot();
            ProfileField<long> installed, usable;
            if (gate.Check(HardwareDetectionSections.Memory, out var st, out var why))
            {
                usable = GbToBytes(m.UsablePhysicalGb, "GlobalMemoryStatusEx", gate, allowZero: false);
                if (gate.IsAttributed && !string.Equals(m.InstalledSource, "SMBIOS", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(m.InstalledSource, "WMI", StringComparison.OrdinalIgnoreCase))
                {
                    installed = ProfileField<long>.Unavailable("Firmware did not report installed memory; the usable amount is not substituted.");
                }
                else
                {
                    installed = GbToBytes(m.InstalledPhysicalGb, "GetPhysicallyInstalledSystemMemory (SMBIOS)", gate, allowZero: false);
                    // Consistency: installed can never be meaningfully below usable (allow rounding slack of 1%).
                    if (installed.IsDetected && usable.IsDetected && installed.Value < usable.Value * 0.99)
                        installed = ProfileField<long>.Unavailable($"Installed ({m.InstalledPhysicalGb} GB) is inconsistent with usable ({m.UsablePhysicalGb} GB).");
                }
            }
            else
            {
                installed = Fail<long>(st, why);
                usable = Fail<long>(st, why);
            }

            var modulesSrc = m.Modules ?? new List<MemoryModuleSnapshot>();
            bool modulesOk = gate.Check(HardwareDetectionSections.MemoryModules, out var mst, out var mwhy);
            var modules = modulesOk
                ? modulesSrc.Where(x => x != null).Select(x => BuildModule(x, gate)).ToList()
                : new List<MemoryModuleProfile>();

            ProfileField<int> speed, smbiosCode, populated, slots;
            ProfileField<MemoryGenerationKind> generation;
            if (modulesOk && !gate.IsAttributed && modulesSrc.Count == 0)
            {
                const string legacy = "Unattributed snapshot carries no per-module SMBIOS facts.";
                speed = m.SpeedMhz > 0
                    ? ProfileField<int>.Detected(m.SpeedMhz, gate.Source("SMBIOS Type 17 configured speed"))
                    : ProfileField<int>.Unknown(legacy);
                smbiosCode = ProfileField<int>.Unknown(legacy);
                generation = ProfileField<MemoryGenerationKind>.Unknown(legacy);
                populated = m.DimmCount > 0 ? ProfileField<int>.Detected(m.DimmCount, gate.Source("Win32_PhysicalMemory")) : ProfileField<int>.Unknown(legacy);
                slots = ProfileField<int>.Unknown(legacy);
            }
            else if (!modulesOk)
            {
                speed = Fail<int>(mst, mwhy);
                smbiosCode = Fail<int>(mst, mwhy);
                generation = Fail<MemoryGenerationKind>(mst, mwhy);
                populated = Fail<int>(mst, mwhy);
                slots = Fail<int>(mst, mwhy);
            }
            else
            {
                speed = m.SpeedMhz > 0
                    ? ProfileField<int>.Detected(m.SpeedMhz, gate.Source("SMBIOS Type 17 configured speed"))
                    : ProfileField<int>.Unavailable($"Memory speed not reported or invalid ({m.SpeedMhz}).");

                var codes = modulesSrc.Where(x => x != null && x.SmbiosMemoryType > 2).Select(x => x.SmbiosMemoryType).Distinct().ToList();
                if (codes.Count == 1)
                {
                    smbiosCode = ProfileField<int>.Detected(codes[0], gate.Source("SMBIOS Type 17"));
                    var gen = MapSmbiosMemoryType(codes[0]);
                    generation = gen == MemoryGenerationKind.Other
                        ? ProfileField<MemoryGenerationKind>.Unknown($"SMBIOS memory type code {codes[0]} is not a recognized generation (future or vendor-specific).")
                        : ProfileField<MemoryGenerationKind>.Detected(gen, gate.Source("SMBIOS Type 17"));
                }
                else if (codes.Count > 1)
                {
                    smbiosCode = ProfileField<int>.Unknown($"Modules report mixed SMBIOS memory types ({string.Join(",", codes)}).");
                    generation = ProfileField<MemoryGenerationKind>.Unknown("Modules report mixed memory types.");
                }
                else
                {
                    smbiosCode = ProfileField<int>.Unavailable("Firmware reports memory type as Unknown/Other.");
                    generation = ProfileField<MemoryGenerationKind>.Unavailable("Firmware reports memory type as Unknown/Other.");
                }

                populated = m.DimmCount > 0
                    ? ProfileField<int>.Detected(m.DimmCount, gate.Source("Win32_PhysicalMemory"))
                    : ProfileField<int>.Unavailable("No memory modules reported (common on VMs and some soldered-memory devices).");
                slots = m.TotalSlots > m.DimmCount && m.TotalSlots > 0
                    ? ProfileField<int>.Detected(m.TotalSlots, gate.Source("Win32_PhysicalMemoryArray"))
                    : ProfileField<int>.Unknown("Slot count is not distinguishable from the populated module count.");
            }

            return new MemoryCapabilityProfile
            {
                InstalledBytes = installed,
                UsableBytes = usable,
                SpeedMts = speed,
                Generation = generation,
                SmbiosMemoryTypeCode = smbiosCode,
                PopulatedModules = populated,
                TotalSlots = slots,
                ActiveChannels = ProfileField<int>.Unsupported("Windows does not expose memory channel interleave; module count is not a channel count."),
                Modules = modules
            };
        }

        private static MemoryModuleProfile BuildModule(MemoryModuleSnapshot x, SectionGate gate)
        {
            string src = gate.Source("SMBIOS Type 17");
            var gen = x.SmbiosMemoryType > 2 ? MapSmbiosMemoryType(x.SmbiosMemoryType) : MemoryGenerationKind.Unknown;
            return new MemoryModuleProfile
            {
                Locator = x.DeviceLocator ?? string.Empty,
                CapacityBytes = x.CapacityBytes > 0 ? ProfileField<long>.Detected(x.CapacityBytes, src) : ProfileField<long>.Unavailable($"Invalid module capacity ({x.CapacityBytes})."),
                RatedSpeedMts = x.SpeedMts > 0 ? ProfileField<int>.Detected(x.SpeedMts, src) : ProfileField<int>.Unavailable("Rated speed not reported."),
                ConfiguredSpeedMts = x.ConfiguredSpeedMts > 0 ? ProfileField<int>.Detected(x.ConfiguredSpeedMts, src) : ProfileField<int>.Unavailable("Configured speed not reported."),
                Generation = gen is MemoryGenerationKind.Unknown or MemoryGenerationKind.Other
                    ? ProfileField<MemoryGenerationKind>.Unknown($"SMBIOS memory type code {x.SmbiosMemoryType} not recognized.")
                    : ProfileField<MemoryGenerationKind>.Detected(gen, src)
            };
        }

        /// <summary>SMBIOS 3.x Type 17 "Memory Type" enumeration (specification table, not a model list).</summary>
        internal static MemoryGenerationKind MapSmbiosMemoryType(int code) => code switch
        {
            0x12 => MemoryGenerationKind.Ddr,
            0x13 => MemoryGenerationKind.Ddr2,
            0x18 => MemoryGenerationKind.Ddr3,
            0x1A => MemoryGenerationKind.Ddr4,
            0x1B => MemoryGenerationKind.Lpddr,
            0x1C => MemoryGenerationKind.Lpddr2,
            0x1D => MemoryGenerationKind.Lpddr3,
            0x1E => MemoryGenerationKind.Lpddr4,
            0x1F => MemoryGenerationKind.LogicalNonVolatile,
            0x20 => MemoryGenerationKind.Hbm,
            0x21 => MemoryGenerationKind.Hbm2,
            0x22 => MemoryGenerationKind.Ddr5,
            0x23 => MemoryGenerationKind.Lpddr5,
            0x24 => MemoryGenerationKind.Hbm3,
            _ => code <= 2 ? MemoryGenerationKind.Unknown : MemoryGenerationKind.Other
        };

        // ── Storage ─────────────────────────────────────────────────────────

        private static (ProfileField<int>, IReadOnlyList<StorageDeviceProfile>) BuildStorage(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.Check(HardwareDetectionSections.Storage, out var st, out var why))
                return (Fail<int>(st, why), Array.Empty<StorageDeviceProfile>());

            var devices = snap.Storage?.Devices ?? new List<StorageDeviceSnapshot>();
            if (devices.Count == 0)
            {
                return (gate.IsAttributed
                        ? ProfileField<int>.Unavailable("No fixed volumes were reported by the storage engine.")
                        : ProfileField<int>.Unknown("Snapshot carries no per-device storage facts."),
                    Array.Empty<StorageDeviceProfile>());
            }

            var list = devices.Where(d => d != null).Select(d => BuildStorageDevice(d, gate)).ToList();
            return (ProfileField<int>.Detected(list.Count, gate.Source("StorageEngine fixed volumes")), list);
        }

        private static StorageDeviceProfile BuildStorageDevice(StorageDeviceSnapshot d, SectionGate gate)
        {
            string src = gate.Source("MSFT_PhysicalDisk / Win32_DiskDrive / seek-penalty IOCTL");
            ProfileField<StorageTechnologyKind> tech;
            ProfileField<bool> solid;
            if (!d.IsMappedToPhysicalDisk)
            {
                tech = ProfileField<StorageTechnologyKind>.Unknown("Volume could not be mapped to a physical disk.");
                solid = ProfileField<bool>.Unknown("Volume could not be mapped to a physical disk.");
            }
            else
            {
                var kind = MapStorageTechnology(d.MediaType, d.InterfaceType);
                tech = kind == StorageTechnologyKind.Unknown
                    ? ProfileField<StorageTechnologyKind>.Unknown($"Media/bus type not reported (media '{d.MediaType}', bus '{d.InterfaceType}').")
                    : ProfileField<StorageTechnologyKind>.Detected(kind, src);
                solid = kind switch
                {
                    StorageTechnologyKind.Nvme or StorageTechnologyKind.SataSsd => ProfileField<bool>.Detected(true, src),
                    StorageTechnologyKind.Hdd => ProfileField<bool>.Detected(false, src),
                    _ => ProfileField<bool>.Unknown("Media type of this bus is not reported.")
                };
            }

            var health = (d.SmartStatus ?? string.Empty).Trim().ToUpperInvariant() switch
            {
                "OK" => ProfileField<StorageHealthKind>.Detected(StorageHealthKind.Healthy, gate.Source("Storage health status")),
                "WARNING" => ProfileField<StorageHealthKind>.Detected(StorageHealthKind.Warning, gate.Source("Storage health status")),
                "PREDICT_FAILURE" or "PRED FAIL" => ProfileField<StorageHealthKind>.Detected(StorageHealthKind.PredictedFailure, gate.Source("Storage health status")),
                _ => ProfileField<StorageHealthKind>.Unavailable("Drive does not report health status.")
            };

            return new StorageDeviceProfile
            {
                Volume = d.VolumeName ?? string.Empty,
                IsSystemVolume = d.IsSystemVolume,
                Model = d.IsMappedToPhysicalDisk && !string.IsNullOrWhiteSpace(d.Model)
                    ? ProfileField<string>.Detected(d.Model.Trim(), src)
                    : ProfileField<string>.Unavailable("Physical disk model not reported."),
                Technology = tech,
                IsSolidState = solid,
                DiskCapacityBytes = d.PhysicalDiskTotalBytes > 0
                    ? ProfileField<long>.Detected(d.PhysicalDiskTotalBytes, src)
                    : ProfileField<long>.Unavailable($"Physical disk capacity not reported or invalid ({d.PhysicalDiskTotalBytes})."),
                VolumeCapacityBytes = d.VolumeTotalBytes > 0
                    ? ProfileField<long>.Detected(d.VolumeTotalBytes, gate.Source("DriveInfo"))
                    : ProfileField<long>.Unavailable($"Volume capacity not reported or invalid ({d.VolumeTotalBytes})."),
                VolumeFreeBytes = d.VolumeFreeBytes >= 0 && d.VolumeTotalBytes > 0 && d.VolumeFreeBytes <= d.VolumeTotalBytes
                    ? ProfileField<long>.Detected(d.VolumeFreeBytes, gate.Source("DriveInfo (point-in-time)"))
                    : ProfileField<long>.Unavailable($"Free space not reported or inconsistent ({d.VolumeFreeBytes} of {d.VolumeTotalBytes})."),
                Health = health
            };
        }

        internal static StorageTechnologyKind MapStorageTechnology(string? mediaType, string? interfaceType)
        {
            string media = mediaType ?? string.Empty;
            string bus = interfaceType ?? string.Empty;
            if (media.Contains("NVMe", StringComparison.OrdinalIgnoreCase) || bus.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
                return StorageTechnologyKind.Nvme;
            if (media.Contains("USB", StringComparison.OrdinalIgnoreCase) || bus.Equals("USB", StringComparison.OrdinalIgnoreCase))
                return StorageTechnologyKind.UsbAttached;
            if (media.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                return StorageTechnologyKind.SataSsd;
            if (media.Contains("HDD", StringComparison.OrdinalIgnoreCase))
                return StorageTechnologyKind.Hdd;
            return StorageTechnologyKind.Unknown;
        }

        // ── Platform / firmware ─────────────────────────────────────────────

        private static readonly string[] FirmwarePlaceholders =
        {
            "Unknown", "To Be Filled By O.E.M.", "To be filled by O.E.M.", "System manufacturer", "System Product Name",
            "Default string", "Not Applicable", "None", "OEM", "O.E.M."
        };

        private static PlatformFirmwareProfile BuildPlatform(HardwareSnapshot snap, SectionGate gate, DeviceOsContextSnapshot? os)
        {
            ProfileField<string> mfr, model, bios;
            if (gate.Check(HardwareDetectionSections.SystemIdentity, out var st, out var why))
            {
                string src = gate.Source("SMBIOS (registry BIOS description)");
                mfr = IsMeaningful(snap.Manufacturer, FirmwarePlaceholders) ? ProfileField<string>.Detected(snap.Manufacturer.Trim(), src) : ProfileField<string>.Unavailable("Firmware reports no manufacturer or a placeholder.");
                model = IsMeaningful(snap.Model, FirmwarePlaceholders) ? ProfileField<string>.Detected(snap.Model.Trim(), src) : ProfileField<string>.Unavailable("Firmware reports no model or a placeholder.");
                bios = IsMeaningful(snap.BiosVersion, FirmwarePlaceholders) ? ProfileField<string>.Detected(snap.BiosVersion.Trim(), src) : ProfileField<string>.Unavailable("BIOS version not reported.");
            }
            else
            {
                mfr = Fail<string>(st, why); model = Fail<string>(st, why); bios = Fail<string>(st, why);
            }

            var fw = snap.Firmware ?? new FirmwareHardwareSnapshot();
            ProfileField<FirmwareKind> fwKind;
            ProfileField<bool> secureBoot, tpm;
            if (gate.Check(HardwareDetectionSections.Firmware, out var fst, out var fwhy))
            {
                fwKind = fw.FirmwareTypeRaw switch
                {
                    1 => ProfileField<FirmwareKind>.Detected(FirmwareKind.LegacyBios, gate.Source("GetFirmwareType")),
                    2 => ProfileField<FirmwareKind>.Detected(FirmwareKind.Uefi, gate.Source("GetFirmwareType")),
                    null => ProfileField<FirmwareKind>.Unknown("Firmware type not probed or GetFirmwareType failed."),
                    _ => ProfileField<FirmwareKind>.Unknown($"Unrecognized firmware type code {fw.FirmwareTypeRaw}.")
                };
                secureBoot = fw.SecureBootRegistryValue switch
                {
                    1 => ProfileField<bool>.Detected(true, gate.Source("SecureBoot\\State UEFISecureBootEnabled")),
                    0 => ProfileField<bool>.Detected(false, gate.Source("SecureBoot\\State UEFISecureBootEnabled")),
                    _ when fwKind.IsDetected && fwKind.Value == FirmwareKind.LegacyBios => ProfileField<bool>.Unsupported("Legacy BIOS firmware has no Secure Boot."),
                    _ => ProfileField<bool>.Unknown("Secure Boot state is not exposed.")
                };
                tpm = fw.TpmServicePresent == true
                    ? ProfileField<bool>.Detected(true, gate.Source("TPM WMI service key"), "Presence only; TPM version is not probed.")
                    : ProfileField<bool>.Unknown("TPM WMI service key absent; absence is not proof that no TPM exists.");
            }
            else
            {
                fwKind = Fail<FirmwareKind>(fst, fwhy); secureBoot = Fail<bool>(fst, fwhy); tpm = Fail<bool>(fst, fwhy);
            }

            var virt = gate.Check(HardwareDetectionSections.FirmwareVirtualization, out var vst, out var vwhy)
                ? (gate.IsAttributed
                    ? ProfileField<bool>.Detected(fw.VirtualizationFirmwareEnabled, gate.Source("Win32_Processor.VirtualizationFirmwareEnabled"))
                    : ProfileField<bool>.Unknown("Unattributed snapshot; firmware virtualization default cannot be trusted."))
                : Fail<bool>(vst, vwhy);

            ProfileField<bool> battery = !gate.Check(HardwareDetectionSections.Power, out var pst, out var pwhy)
                ? Fail<bool>(pst, pwhy)
                : snap.BatteryFlagRaw switch
                {
                    null => ProfileField<bool>.Unknown("Battery flag not captured."),
                    255 => ProfileField<bool>.Unknown("Windows reports battery status as unknown."),
                    var f when (f & 128) != 0 => ProfileField<bool>.Detected(false, gate.Source("GetSystemPowerStatus")),
                    _ => ProfileField<bool>.Detected(true, gate.Source("GetSystemPowerStatus"))
                };

            var thermal = !gate.Check(HardwareDetectionSections.Thermal, out var tst, out var twhy)
                ? Fail<bool>(tst, twhy)
                : !gate.IsAttributed
                ? ProfileField<bool>.Unknown("Unattributed snapshot; thermal sensor availability cannot be trusted.")
                : (snap.Thermal != null && snap.Thermal.HasThermalSensors
                    ? ProfileField<bool>.Detected(true, gate.Source(snap.Thermal.ThermalSource))
                    : ProfileField<bool>.Unavailable(string.IsNullOrWhiteSpace(snap.Thermal?.UnavailableReason) ? "No thermal sensors exposed." : snap.Thermal!.UnavailableReason));

            ProfileField<bool> isLaptopField = !gate.Check(HardwareDetectionSections.Power, out var lpst, out var lpwhy)
                ? Fail<bool>(lpst, lpwhy)
                : (!gate.IsAttributed
                    ? ProfileField<bool>.Unknown("Unattributed snapshot; chassis form factor not trusted.")
                    : ProfileField<bool>.Detected(snap.IsLaptop, gate.Source("Win32_SystemEnclosure / Power")));

            return new PlatformFirmwareProfile
            {
                Manufacturer = mfr,
                Model = model,
                BiosVersion = bios,
                Firmware = fwKind,
                SecureBootEnabled = secureBoot,
                TpmPresent = tpm,
                VirtualizationFirmwareEnabled = virt,
                ResizableBarEnabled = ProfileField<bool>.Unsupported("Resizable BAR state is not exposed through OS APIs without vendor driver interfaces; model-based inference is not used."),
                HasSystemBattery = battery,
                IsLaptop = isLaptopField,
                IsModernStandby = os != null
                    ? ProfileField<bool>.Detected(os.IsModernStandby, "UniversalDeviceEligibilityProbe")
                    : ProfileField<bool>.Unknown("No V4 device context supplied."),
                HasThermalSensors = thermal
            };
        }

        // ── Operating system ────────────────────────────────────────────────

        private static OperatingSystemProfile BuildOs(HardwareSnapshot snap, SectionGate gate, DeviceOsContextSnapshot? os)
        {
            var w = snap.Windows ?? new WindowsEnvironmentSnapshot();
            bool sectionOk = gate.Check(HardwareDetectionSections.OperatingSystem, out var st, out var why);
            string src = gate.Source("CanonicalSystemIdentity");

            int build = sectionOk && w.Build > 0 ? w.Build : 0;
            string buildSrc = src;
            if (build <= 0 && os != null && os.BuildNumber > 0)
            {
                build = os.BuildNumber;
                buildSrc = "UniversalDeviceEligibilityProbe";
            }

            string product = sectionOk && !string.IsNullOrWhiteSpace(w.ProductName) ? w.ProductName : (os?.OsName ?? string.Empty);
            string edition = !string.IsNullOrWhiteSpace(os?.EditionId) ? os!.EditionId : (sectionOk ? w.Edition : string.Empty);
            string arch = sectionOk && !string.IsNullOrWhiteSpace(w.Architecture) ? w.Architecture : (os?.Architecture ?? string.Empty);

            ProfileField<int> buildField = build > 0
                ? ProfileField<int>.Detected(build, buildSrc)
                : (sectionOk ? ProfileField<int>.Unavailable("Windows build number not reported.") : Fail<int>(st, why));

            var features = new Dictionary<string, ProfileField<bool>>(StringComparer.OrdinalIgnoreCase);
            ProfileField<bool> supported, future;
            ProfileField<string> tier;
            string reason = string.Empty;
            if (build > 0)
            {
                var report = CanonicalSystemIdentity.EvaluateWindowsCompatibility(
                    product, edition, build, arch, sectionOk ? w.DisplayVersion : null,
                    asOfUtc: snap.TimestampUtc == default ? null : snap.TimestampUtc);
                const string matrix = "CanonicalSystemIdentity build/edition capability matrix";
                supported = ProfileField<bool>.Detected(report.IsSupported, matrix);
                tier = ProfileField<string>.Detected(report.Tier.ToString(), matrix);
                future = ProfileField<bool>.Detected(report.IsFutureBuild, matrix);
                reason = report.VerdictReason;
                void Add(string name, bool value) => features[name] = ProfileField<bool>.Detected(value, matrix);
                Add("CpuSets", report.SupportsCpuSets);
                Add("GameMode", report.SupportsGameMode);
                Add("PowerThrottling", report.SupportsPowerThrottling);
                Add("GpuPreference", report.SupportsGpuPreference);
                Add("UltimatePerformancePlan", report.SupportsUltimatePerformance);
                Add("HardwareAcceleratedGpuScheduling", report.SupportsHags);
                Add("VariableRefreshRate", report.SupportsVariableRefreshRate);
                Add("WindowedOptimizations", report.SupportsWindowedOptimizations);
                Add("EfficiencyMode", report.SupportsEfficiencyMode);
                Add("GlobalTimerResolutionRequests", report.SupportsGlobalTimerRequests);
                Add("BypassIo", report.SupportsBypassIo);
            }
            else
            {
                supported = ProfileField<bool>.Unknown("Windows build unknown; support cannot be evaluated.");
                tier = ProfileField<string>.Unknown("Windows build unknown.");
                future = ProfileField<bool>.Unknown("Windows build unknown.");
            }

            ProfileField<string> Str(string? value, string note) => !string.IsNullOrWhiteSpace(value)
                ? ProfileField<string>.Detected(value.Trim(), src)
                : (sectionOk || os != null ? ProfileField<string>.Unavailable(note) : Fail<string>(st, why));

            return new OperatingSystemProfile
            {
                ProductName = Str(product, "Product name not reported."),
                DisplayVersion = Str(sectionOk ? w.DisplayVersion : null, "Display version not reported (pre-20H2 builds do not expose it)."),
                Build = buildField,
                Revision = sectionOk && w.Ubr > 0 ? ProfileField<int>.Detected(w.Ubr, src) : ProfileField<int>.Unavailable("Update build revision not reported."),
                Edition = Str(edition, "Edition not reported."),
                Architecture = Str(arch, "OS architecture not reported."),
                IsSupported = supported,
                SupportTier = tier,
                CompatibilityReason = reason,
                IsFutureBuild = future,
                Features = features
            };
        }

        // ── Fingerprint ─────────────────────────────────────────────────────

        /// <summary>
        /// Computes a stable identity hash from Detected static fields only (no runtime values such as free space or load).
        /// </summary>
        public static string ComputeFingerprint(UniversalHardwareProfile p)
        {
            var sb = new StringBuilder();
            void F<T>(string k, ProfileField<T> f) => sb.Append(k).Append('=').Append(f.IsDetected ? Convert.ToString(f.Value, CultureInfo.InvariantCulture) : "?" + f.Status).Append(';');

            F("cpu", p.Cpu.Model); F("cpuv", p.Cpu.VendorIdentifier); F("arch", p.Cpu.Architecture);
            F("phys", p.Cpu.PhysicalCores); F("log", p.Cpu.LogicalProcessors); F("p", p.Cpu.PerformanceCores); F("e", p.Cpu.EfficiencyCores);
            F("mem", p.Memory.InstalledBytes); F("memgen", p.Memory.Generation); F("dimms", p.Memory.PopulatedModules);
            foreach (var m in p.Memory.Modules.OrderBy(x => x.Locator, StringComparer.Ordinal)) { sb.Append(m.Locator); F("cap", m.CapacityBytes); F("cfg", m.ConfiguredSpeedMts); }
            F("gpus", p.GpuCount);
            foreach (var g in p.Gpus) { F("gn", g.Name); F("gv", g.PciVendorId); F("gd", g.PciDeviceId); F("drv", g.DriverVersion); F("vram", g.DedicatedVideoMemoryBytes); }
            F("disks", p.StorageDeviceCount);
            foreach (var s in p.Storage.OrderBy(x => x.Volume, StringComparer.OrdinalIgnoreCase)) { sb.Append(s.Volume); F("dm", s.Model); F("dc", s.DiskCapacityBytes); F("dt", s.Technology); }
            F("mfr", p.Platform.Manufacturer); F("model", p.Platform.Model); F("bios", p.Platform.BiosVersion); F("fw", p.Platform.Firmware);
            F("build", p.OperatingSystem.Build); F("ubr", p.OperatingSystem.Revision); F("ed", p.OperatingSystem.Edition); F("osarch", p.OperatingSystem.Architecture);

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash, 0, 16);
        }

        // ── Workload requirements (separate concept; pure comparison, never an execution decision) ──

        public static WorkloadRequirementAssessment AssessWorkload(UniversalHardwareProfile profile, WorkloadHardwareRequirement requirement)
        {
            var checks = new List<RequirementCheck>();
            void Check(string name, RequirementOutcome o, string why) => checks.Add(new RequirementCheck { Requirement = name, Outcome = o, Explanation = why });

            if (requirement.MinimumLogicalProcessors is int minLp)
            {
                if (profile.Cpu.LogicalProcessors.TryGetValue(out int lp))
                    Check("LogicalProcessors", lp >= minLp ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"{lp} detected, {minLp} required.");
                else
                    Check("LogicalProcessors", RequirementOutcome.Indeterminate, profile.Cpu.LogicalProcessors.Note);
            }

            if (requirement.MinimumInstalledMemoryBytes is long minMem)
            {
                if (profile.Memory.InstalledBytes.TryGetValue(out long mem))
                    Check("InstalledMemory", mem >= minMem ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"{mem} bytes detected, {minMem} required.");
                else
                    Check("InstalledMemory", RequirementOutcome.Indeterminate, profile.Memory.InstalledBytes.Note);
            }

            if (requirement.MinimumDedicatedVideoMemoryBytes is long minVram)
            {
                var detected = profile.Gpus.Where(g => g.DedicatedVideoMemoryBytes.IsDetected).Select(g => g.DedicatedVideoMemoryBytes.Value).ToList();
                if (detected.Count > 0)
                    Check("DedicatedVideoMemory", detected.Max() >= minVram ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"{detected.Max()} bytes max detected, {minVram} required.");
                else
                    Check("DedicatedVideoMemory", RequirementOutcome.Indeterminate, "No adapter reports dedicated video memory.");
            }

            if (requirement.RequiresDiscreteGpu)
            {
                if (profile.Gpus.Any(g => g.Placement.IsDetected && g.Placement.Value == GpuPlacementKind.Discrete))
                    Check("DiscreteGpu", RequirementOutcome.Met, "Discrete adapter detected.");
                else if (profile.Gpus.Count > 0 && profile.Gpus.All(g => g.Placement.IsDetected))
                    Check("DiscreteGpu", RequirementOutcome.NotMet, "All detected adapters are integrated.");
                else
                    Check("DiscreteGpu", RequirementOutcome.Indeterminate, "Adapter placement is not fully detected.");
            }

            if (requirement.RequiresSolidStateSystemVolume)
            {
                var sys = profile.Storage.FirstOrDefault(s => s.IsSystemVolume);
                if (sys != null && sys.IsSolidState.TryGetValue(out bool ssd))
                    Check("SolidStateSystemVolume", ssd ? RequirementOutcome.Met : RequirementOutcome.NotMet, $"System volume technology: {sys.Technology.Value}.");
                else
                    Check("SolidStateSystemVolume", RequirementOutcome.Indeterminate, "System volume media type not detected.");
            }

            var overall = checks.Any(c => c.Outcome == RequirementOutcome.NotMet) ? RequirementOutcome.NotMet
                : checks.Any(c => c.Outcome == RequirementOutcome.Indeterminate) ? RequirementOutcome.Indeterminate
                : RequirementOutcome.Met;
            return new WorkloadRequirementAssessment { Workload = requirement.Workload, Checks = checks, Overall = overall };
        }

        // ── Helpers ─────────────────────────────────────────────────────────

        private static NetworkCapabilityProfile BuildNetwork(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.Check(HardwareDetectionSections.Network, out var st, out var why))
            {
                return new NetworkCapabilityProfile
                {
                    ActiveAdapterCount = Fail<int>(st, why),
                    HasPhysicalNic = Fail<bool>(st, why),
                    HasWifi = Fail<bool>(st, why),
                    MaxLinkSpeedMbps = Fail<double>(st, why)
                };
            }

            var net = snap.Network ?? new NetworkHardwareSnapshot();
            string src = gate.Source("NetworkInterface");
            return new NetworkCapabilityProfile
            {
                ActiveAdapterCount = ProfileField<int>.Detected(Math.Max(0, net.ActiveAdapterCount), src),
                HasPhysicalNic = ProfileField<bool>.Detected(net.HasPhysicalNic, src),
                HasWifi = ProfileField<bool>.Detected(net.HasWifi, src),
                MaxLinkSpeedMbps = IsFinitePositive(net.MaxLinkSpeedMbps)
                    ? ProfileField<double>.Detected(net.MaxLinkSpeedMbps, src)
                    : ProfileField<double>.Unavailable("No active adapter link speed reported."),
                AdapterNames = net.AdapterNames?.Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? new List<string>()
            };
        }

        private static PeripheralCapabilityProfile BuildPeripherals(HardwareSnapshot snap, SectionGate gate)
        {
            if (!gate.IsAttributed)
            {
                return new PeripheralCapabilityProfile
                {
                    HasTouchOrDigitizer = ProfileField<bool>.Unknown("Unattributed snapshot; digitizer/touch state not trusted."),
                    HasAudioDevice = ProfileField<bool>.Unknown("Unattributed snapshot; audio endpoint state not trusted.")
                };
            }

            return new PeripheralCapabilityProfile
            {
                HasTouchOrDigitizer = ProfileField<bool>.Detected(snap.HasTouchScreen, gate.Source("GetSystemMetrics(SM_DIGITIZER)")),
                HasAudioDevice = ProfileField<bool>.Detected(snap.HasAudioDevice, gate.Source("waveOutGetNumDevs"))
            };
        }

        private static ProfileField<DeviceClassificationKind> ClassifyDevice(
            HardwareSnapshot snap,
            CpuCapabilityProfile cpu,
            MemoryCapabilityProfile mem,
            PlatformFirmwareProfile platform,
            OperatingSystemProfile os,
            PeripheralCapabilityProfile peripherals,
            SectionGate gate)
        {
            if (!gate.IsAttributed)
                return ProfileField<DeviceClassificationKind>.Unknown("Unattributed snapshot; device classification requires authoritative evidence.");

            string mfr = platform.Manufacturer.IsDetected ? platform.Manufacturer.Value! : (snap.Manufacturer ?? string.Empty);
            string model = platform.Model.IsDetected ? platform.Model.Value! : (snap.Model ?? string.Empty);
            string combined = $"{mfr} {model}".Trim();

            if (combined.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("VBOX", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("QEMU", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Bochs", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Parallels", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Xen", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("KVM", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Virtual Machine", StringComparison.OrdinalIgnoreCase) ||
                (mfr.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) && model.Contains("Virtual", StringComparison.OrdinalIgnoreCase)))
            {
                return ProfileField<DeviceClassificationKind>.Detected(DeviceClassificationKind.VirtualMachine,
                    gate.Source("SMBIOS system identity"), $"Hypervisor/VM platform signature '{combined}'.");
            }

            bool hasBattery = platform.HasSystemBattery.TryGetValue(out bool batVal) && batVal;
            bool isLaptop = platform.IsLaptop.TryGetValue(out bool lapVal) && lapVal;
            bool hasTouch = peripherals.HasTouchOrDigitizer.TryGetValue(out bool touchVal) && touchVal;
            bool looksConvertible = model.Contains("Surface", StringComparison.OrdinalIgnoreCase) ||
                                    model.Contains("Yoga", StringComparison.OrdinalIgnoreCase) ||
                                    model.Contains("Convertible", StringComparison.OrdinalIgnoreCase) ||
                                    model.Contains("2-in-1", StringComparison.OrdinalIgnoreCase) ||
                                    model.Contains("Flip", StringComparison.OrdinalIgnoreCase) ||
                                    model.Contains("Tablet", StringComparison.OrdinalIgnoreCase);

            if ((hasBattery || isLaptop) && (hasTouch || looksConvertible))
            {
                return ProfileField<DeviceClassificationKind>.Detected(DeviceClassificationKind.Hybrid,
                    gate.Source("Win32_SystemEnclosure / Power / Digitizer"), "Portable device with battery and touch/convertible form factor.");
            }

            if (hasBattery || isLaptop)
            {
                return ProfileField<DeviceClassificationKind>.Detected(DeviceClassificationKind.Laptop,
                    gate.Source("Win32_SystemEnclosure / Power"), "Portable system battery or mobile enclosure detected.");
            }

            string edition = os.Edition.IsDetected ? os.Edition.Value! : string.Empty;
            string product = os.ProductName.IsDetected ? os.ProductName.Value! : string.Empty;
            string cpuModel = cpu.Model.IsDetected ? cpu.Model.Value! : string.Empty;
            bool hasWorkstationCues =
                edition.Contains("Workstation", StringComparison.OrdinalIgnoreCase) ||
                product.Contains("Workstation", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("Workstation", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("Precision", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("ThinkStation", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("ZBook", StringComparison.OrdinalIgnoreCase) ||
                model.Contains("ProArt", StringComparison.OrdinalIgnoreCase) ||
                cpuModel.Contains("Xeon", StringComparison.OrdinalIgnoreCase) ||
                cpuModel.Contains("EPYC", StringComparison.OrdinalIgnoreCase) ||
                cpuModel.Contains("Threadripper", StringComparison.OrdinalIgnoreCase) ||
                (cpu.PhysicalCores.TryGetValue(out int phys) && phys >= 16 &&
                 mem.InstalledBytes.TryGetValue(out long bytes) && bytes >= 64L * 1024 * 1024 * 1024);

            if (hasWorkstationCues && platform.HasSystemBattery.IsDetected && !hasBattery)
            {
                return ProfileField<DeviceClassificationKind>.Detected(DeviceClassificationKind.Workstation,
                    gate.Source("SMBIOS / OS Edition / CPU / Memory"), "Workstation platform without battery detected.");
            }

            if (platform.HasSystemBattery.IsDetected && !hasBattery && platform.IsLaptop.IsDetected && !isLaptop)
            {
                return ProfileField<DeviceClassificationKind>.Detected(DeviceClassificationKind.Desktop,
                    gate.Source("Win32_SystemEnclosure / Power"), "AC-powered desktop chassis without system battery.");
            }

            return ProfileField<DeviceClassificationKind>.Unknown("Insufficient chassis/power evidence to classify device definitively.");
        }

        private static UniversalHardwareProfile Finish(UniversalHardwareProfile p) => new()
        {
            SchemaVersion = p.SchemaVersion,
            DetectedAtUtc = p.DetectedAtUtc,
            Fingerprint = ComputeFingerprint(p),
            IsAttributed = p.IsAttributed,
            IsPartial = p.IsPartial,
            DetectionIssues = p.DetectionIssues,
            Cpu = p.Cpu,
            GpuCount = p.GpuCount,
            Gpus = p.Gpus,
            Memory = p.Memory,
            StorageDeviceCount = p.StorageDeviceCount,
            Storage = p.Storage,
            Platform = p.Platform,
            OperatingSystem = p.OperatingSystem,
            DeviceClassification = p.DeviceClassification,
            Network = p.Network,
            Peripherals = p.Peripherals
        };

        private static T Safe<T>(Func<T> build, T fallback, string area, List<string> issues)
        {
            try { return build(); }
            catch (Exception ex)
            {
                issues.Add($"{area}: normalization failed ({ex.GetType().Name}: {ex.Message}).");
                return fallback;
            }
        }

        private static ProfileField<T> Fail<T>(HardwareFieldStatus status, string why) => status switch
        {
            HardwareFieldStatus.Unavailable => ProfileField<T>.Unavailable(why),
            HardwareFieldStatus.Unsupported => ProfileField<T>.Unsupported(why),
            _ => ProfileField<T>.Unknown(why)
        };

        private static ProfileField<long> GbToBytes(double gb, string source, SectionGate gate, bool allowZero)
        {
            if (double.IsNaN(gb) || double.IsInfinity(gb))
                return ProfileField<long>.Unavailable($"Non-finite value reported ({gb}).");
            if (gb < 0 || (!allowZero && gb == 0))
                return ProfileField<long>.Unavailable($"Value not reported or invalid ({gb.ToString(CultureInfo.InvariantCulture)} GB).");
            double bytes = gb * BytesPerGb;
            if (bytes >= long.MaxValue)
                return ProfileField<long>.Unavailable($"Value exceeds the representable range ({gb.ToString(CultureInfo.InvariantCulture)} GB).");
            return ProfileField<long>.Detected((long)Math.Round(bytes), gate.Source(source));
        }

        private static bool IsFinitePositive(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v > 0;

        private static bool IsMeaningful(string? value, params string[] placeholders)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string t = value.Trim();
            return !placeholders.Any(p => t.Equals(p, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class SectionGate
        {
            public HardwareDetectionDiagnostics? Diagnostics { get; }
            public bool IsAttributed => Diagnostics != null;

            public SectionGate(HardwareDetectionDiagnostics? diagnostics) => Diagnostics = diagnostics;

            public string Source(string source) => IsAttributed ? source : $"{Unattributed}: {source}";

            /// <summary>True when values of the section may be read; otherwise the status/reason to propagate.</summary>
            public bool Check(string section, out HardwareFieldStatus status, out string reason)
            {
                status = HardwareFieldStatus.Detected;
                reason = string.Empty;
                if (Diagnostics == null) return true;
                if (Diagnostics.IsCompleted(section)) return true;
                if (Diagnostics.TryGetFailure(section, out var f))
                {
                    status = HardwareFieldStatus.Unavailable;
                    reason = $"{section} detection failed: {f}";
                    return false;
                }
                status = HardwareFieldStatus.Unknown;
                reason = $"{section} detection did not run.";
                return false;
            }
        }
    }
}
