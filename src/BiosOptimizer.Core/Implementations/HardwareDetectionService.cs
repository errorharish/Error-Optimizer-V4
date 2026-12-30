#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations
{
    public class HardwareDetectionService : IHardwareDetectionService
    {
        private static readonly Lazy<HardwareDetectionService> _instance = new(() => new HardwareDetectionService());
        public static HardwareDetectionService Instance => _instance.Value;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;

            public MEMORYSTATUSEX()
            {
                dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public UIntPtr CommitTotal;
            public UIntPtr CommitLimit;
            public UIntPtr CommitPeak;
            public UIntPtr PhysicalTotal;
            public UIntPtr PhysicalAvailable;
            public UIntPtr SystemCache;
            public UIntPtr KernelTotal;
            public UIntPtr KernelPaged;
            public UIntPtr KernelNonpaged;
            public UIntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out long totalMemoryInKilobytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformationEx(
            int relationshipType,
            IntPtr buffer,
            ref int returnedLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFirmwareType(out int firmwareType);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
        private const int SM_DIGITIZER = 94;
        private const int SM_MAXIMUMTOUCHES = 95;

        [DllImport("winmm.dll")]
        private static extern int waveOutGetNumDevs();

        private const int RelationProcessorCore = 0;
        private const int RelationCache = 2;

        private HardwareSnapshot? _cachedSnapshot;
        private bool _identityRefreshPending;
        private readonly object _lock = new();
        public event Action<HardwareSnapshot>? HardwareChanged;

        /// <summary>
        /// True after <see cref="InvalidateCache"/> until the next live detection, which then bypasses the
        /// CanonicalSystemIdentity OS-identity and CPU-topology caches instead of reusing values up to 10 minutes old.
        /// </summary>
        internal bool IdentityRefreshPending
        {
            get { lock (_lock) return _identityRefreshPending; }
        }

        public void InvalidateCache()
        {
            lock (_lock)
            {
                _cachedSnapshot = null;
                _identityRefreshPending = true;
            }
        }

        public HardwareSnapshot GetSnapshot(bool forceRefresh = false)
        {
            lock (_lock)
            {
                if (!forceRefresh && _cachedSnapshot != null)
                {
                    return _cachedSnapshot;
                }

                // Explicit invalidation or a forced refresh must yield fresh OS identity and CPU topology.
                var snapshot = DetectLiveHardware(refreshIdentity: forceRefresh || _identityRefreshPending);
                _identityRefreshPending = false;
                _cachedSnapshot = snapshot;
                HardwareChanged?.Invoke(snapshot);
                return snapshot;
            }
        }

        public void SetMockSnapshot(HardwareSnapshot? snapshot)
        {
            lock (_lock)
            {
                _cachedSnapshot = snapshot;
                if (snapshot != null)
                {
                    HardwareChanged?.Invoke(snapshot);
                }
            }
        }

        public Task<HardwareSnapshot> GetSnapshotAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            return Task.Run(() => GetSnapshot(forceRefresh), ct);
        }

        private HardwareSnapshot DetectLiveHardware(bool refreshIdentity = false)
        {
            var diag = new HardwareDetectionDiagnostics();
            var snap = new HardwareSnapshot
            {
                TimestampUtc = DateTime.UtcNow,
                MachineName = Environment.MachineName,
                Diagnostics = diag
            };

            // 1. CPU Detection
            try
            {
                using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if (cpuKey != null)
                {
                    string? name = cpuKey.GetValue("ProcessorNameString") as string;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        snap.Cpu.Name = name.Trim();
                    }
                    snap.Cpu.VendorIdentifier = cpuKey.GetValue("VendorIdentifier")?.ToString()?.Trim() ?? string.Empty;
                    object? mhz = cpuKey.GetValue("~MHz");
                    if (mhz != null && double.TryParse(mhz.ToString(), out double mhzVal))
                    {
                        snap.Cpu.BaseFrequencyGhz = Math.Round(mhzVal / 1000.0, 2);
                    }
                }
                snap.Cpu.LogicalProcessors = Environment.ProcessorCount;
                snap.Cpu.Architecture = Environment.Is64BitOperatingSystem ? "64-bit (x64)" : "32-bit (x86)";
                snap.Cpu.InstructionArchitecture = RuntimeInformation.OSArchitecture.ToString();

                snap.Cpu.IsIntel = snap.Cpu.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase);
                snap.Cpu.IsAmd = snap.Cpu.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || snap.Cpu.Name.Contains("Ryzen", StringComparison.OrdinalIgnoreCase);
                snap.Cpu.Vendor = snap.Cpu.IsIntel ? "Intel" : (snap.Cpu.IsAmd ? "AMD" : "Unknown");
                snap.Cpu.GenerationHint = DetectCpuGenerationHint(snap.Cpu.Name);
                snap.Cpu.IsAmd3DVcache = snap.Cpu.Name.Contains("X3D", StringComparison.OrdinalIgnoreCase);
                snap.Cpu.IsAmdRyzenAi = snap.Cpu.Name.Contains("Ryzen AI", StringComparison.OrdinalIgnoreCase) || snap.Cpu.Name.Contains("AI 9", StringComparison.OrdinalIgnoreCase);

                // Detect true physical core, P/E-core, L3 cache, and scheduling capabilities
                DetectProcessorTopology(snap.Cpu, refreshIdentity);

                // Windows Thread Director and CPU Sets capability detection (using canonical build)
                int canonicalBuild = CanonicalSystemIdentity.GetWindowsIdentity(forceRefresh: refreshIdentity).Build;
                snap.Cpu.SupportsCpuSets = canonicalBuild >= 14393;
                snap.Cpu.HasThreadDirectorSupport = snap.Cpu.IsIntel && snap.Cpu.IsHybridCpu && canonicalBuild >= 22000;
                diag.MarkCompleted(HardwareDetectionSections.Cpu);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Cpu, ex); }

            try
            {
                snap.Cpu.InstructionSetExtensions = ProbeInstructionSetExtensions();
                snap.Cpu.InstructionSetProbed = true;
                diag.MarkCompleted(HardwareDetectionSections.CpuInstructionSet);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.CpuInstructionSet, ex); }

            // 2. System Manufacturer & Model (from BIOS registry)
            try
            {
                using var biosKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                if (biosKey != null)
                {
                    snap.Manufacturer = biosKey.GetValue("SystemManufacturer")?.ToString()?.Trim() ?? "Unknown";
                    snap.Model = biosKey.GetValue("SystemProductName")?.ToString()?.Trim() ?? "Unknown";
                    snap.Motherboard = biosKey.GetValue("BaseBoardProduct")?.ToString()?.Trim() ?? snap.Model;
                    snap.BiosVersion = biosKey.GetValue("BIOSVersion")?.ToString()?.Trim() ?? "";
                    diag.MarkCompleted(HardwareDetectionSections.SystemIdentity);
                }
                else
                {
                    diag.MarkFailed(HardwareDetectionSections.SystemIdentity, "BIOS description registry key is not exposed.");
                }
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.SystemIdentity, ex); }

            // 3. RAM Detection (Exact SMBIOS Installed vs Kernel Usable Physical vs Hardware Reserved vs Commit)
            try
            {
                var mem = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(mem))
                {
                    snap.Memory.UsablePhysicalGb = Math.Round((double)mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 2);
                    snap.Memory.AvailablePhysicalGb = Math.Round((double)mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 2);
                    snap.Memory.UsedPhysicalGb = Math.Round(Math.Max(0, mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0), 2);
                    snap.Memory.LoadPercentage = mem.dwMemoryLoad;
                }

                var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
                if (GetPerformanceInfo(out pi, pi.cb) && pi.CommitLimit.ToUInt64() > 0 && pi.PageSize.ToUInt64() > 0)
                {
                    double pageBytes = pi.PageSize.ToUInt64();
                    double usedBytes = pi.CommitTotal.ToUInt64() * pageBytes;
                    double limitBytes = pi.CommitLimit.ToUInt64() * pageBytes;
                    snap.Memory.CommitUsedGb = Math.Round(usedBytes / (1024.0 * 1024.0 * 1024.0), 2);
                    snap.Memory.CommitLimitGb = Math.Round(limitBytes / (1024.0 * 1024.0 * 1024.0), 2);
                    snap.Memory.CommitPercentage = Math.Round(Math.Clamp((usedBytes / limitBytes) * 100.0, 0.0, 100.0), 1);
                }

                double? installedGb = DetectInstalledRamGb();
                snap.Memory.InstalledPhysicalGb = (installedGb.HasValue && installedGb.Value > 0)
                    ? Math.Round(installedGb.Value, 2)
                    : snap.Memory.UsablePhysicalGb;
                snap.Memory.InstalledSource = (installedGb.HasValue && installedGb.Value > 0) ? "SMBIOS" : "UsableFallback";
                snap.Memory.HardwareReservedGb = Math.Max(0, Math.Round(snap.Memory.InstalledPhysicalGb - snap.Memory.UsablePhysicalGb, 2));
                diag.MarkCompleted(HardwareDetectionSections.Memory);

                PopulateSmbiosMemoryDetails(snap.Memory, diag);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Memory, ex); }

            // 4. GPU Detection (DXGI 64-bit Hardware Adapters merged with Registry Display Class Metadata)
            try
            {
                var dxgiAdapters = DxgiGpuReader.EnumerateAdapters();
                using var classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (classKey != null)
                {
                    var subKeys = classKey.GetSubKeyNames().Where(s => Regex.IsMatch(s, @"^\d{4}$")).OrderBy(s => s);
                    foreach (var sub in subKeys)
                    {
                        using var devKey = classKey.OpenSubKey(sub);
                        if (devKey == null) continue;

                        string desc = devKey.GetValue("DriverDesc")?.ToString() ?? devKey.GetValue("Device Description")?.ToString() ?? "";
                        string provider = devKey.GetValue("ProviderName")?.ToString() ?? "";
                        string drvVer = devKey.GetValue("DriverVersion")?.ToString() ?? "";
                        string drvDate = devKey.GetValue("DriverDate")?.ToString() ?? "";
                        string matchId = devKey.GetValue("MatchingDeviceId")?.ToString() ?? "";

                        if (string.IsNullOrWhiteSpace(desc) || 
                            desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || 
                            desc.Contains("Remote", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("spacedesk", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Parsec", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var matchedDxgi = dxgiAdapters.FirstOrDefault(a =>
                            (!string.IsNullOrEmpty(matchId) &&
                             matchId.Contains($"VEN_{a.VendorId:X4}", StringComparison.OrdinalIgnoreCase) &&
                             matchId.Contains($"DEV_{a.DeviceId:X4}", StringComparison.OrdinalIgnoreCase)) ||
                            string.Equals(a.Description, desc.Trim(), StringComparison.OrdinalIgnoreCase));

                        var gpu = new GpuDeviceSnapshot
                        {
                            Name = desc.Trim(),
                            DriverVersion = string.IsNullOrWhiteSpace(drvVer) ? "Unavailable" : drvVer,
                            DriverDate = string.IsNullOrWhiteSpace(drvDate) ? "Unavailable" : drvDate,
                            DeviceId = matchId,
                            VendorId = matchedDxgi?.VendorId ?? 0,
                            PciDeviceId = matchedDxgi?.DeviceId ?? 0,
                            VramGb = matchedDxgi?.DedicatedVramTotalGb ?? 0,
                            SharedVramGb = matchedDxgi != null && matchedDxgi.SharedSystemMemoryBytes > 0
                                ? Math.Round(matchedDxgi.SharedSystemMemoryBytes / (1024.0 * 1024.0 * 1024.0), 2)
                                : 0,
                            VramFormatted = matchedDxgi?.DedicatedVramFormatted ?? "Unavailable",
                            RegistryClassKey = $@"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{sub}"
                        };

                        string matchUpper = matchId.ToUpperInvariant();
                        if (matchUpper.Contains("VEN_10DE") || desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                        {
                            gpu.Vendor = DetectedGpuVendor.Nvidia;
                            gpu.VendorName = "NVIDIA";
                            gpu.IsDiscrete = matchedDxgi?.IsDedicatedGpu ?? true;
                        }
                        else if (matchUpper.Contains("VEN_1002") || desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || provider.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase))
                        {
                            gpu.Vendor = DetectedGpuVendor.Amd;
                            gpu.VendorName = "AMD";
                            gpu.IsDiscrete = matchedDxgi?.IsDedicatedGpu ?? (!desc.Contains("Graphics", StringComparison.OrdinalIgnoreCase) || desc.Contains("RX", StringComparison.OrdinalIgnoreCase) || desc.Contains("PRO", StringComparison.OrdinalIgnoreCase));
                        }
                        else if (matchUpper.Contains("VEN_8086") || desc.Contains("Intel", StringComparison.OrdinalIgnoreCase) || provider.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                        {
                            gpu.Vendor = DetectedGpuVendor.Intel;
                            gpu.VendorName = "Intel";
                            gpu.IsDiscrete = matchedDxgi?.IsDedicatedGpu ?? desc.Contains("Arc", StringComparison.OrdinalIgnoreCase);
                        }

                        snap.Gpus.Add(gpu);
                    }
                }

                // Include any physical DXGI adapters missing from registry Class enumeration
                foreach (var a in dxgiAdapters)
                {
                    if (!snap.Gpus.Exists(g =>
                        (g.VendorId != 0 && g.VendorId == a.VendorId && g.PciDeviceId == a.DeviceId) ||
                        string.Equals(g.Name, a.Description, StringComparison.OrdinalIgnoreCase)))
                    {
                        snap.Gpus.Add(new GpuDeviceSnapshot
                        {
                            Name = a.Description,
                            VendorId = a.VendorId,
                            PciDeviceId = a.DeviceId,
                            Vendor = a.VendorId switch { 0x10DE => DetectedGpuVendor.Nvidia, 0x1002 => DetectedGpuVendor.Amd, 0x8086 => DetectedGpuVendor.Intel, _ => DetectedGpuVendor.Unknown },
                            VendorName = a.VendorId switch { 0x10DE => "NVIDIA", 0x1002 => "AMD", 0x8086 => "Intel", _ => "Unknown" },
                            VramGb = a.DedicatedVramTotalGb,
                            SharedVramGb = a.SharedSystemMemoryBytes > 0 ? Math.Round(a.SharedSystemMemoryBytes / (1024.0 * 1024.0 * 1024.0), 2) : 0,
                            VramFormatted = a.DedicatedVramFormatted,
                            IsDiscrete = a.IsDedicatedGpu
                        });
                    }
                }

                // Determine primary GPU (prefer discrete NVIDIA/AMD/Arc, or first detected)
                if (snap.Gpus.Count > 0)
                {
                    var dgpu = snap.Gpus.Find(g => g.IsDiscrete) ?? snap.Gpus[0];
                    dgpu.IsPrimary = true;
                }
                diag.MarkCompleted(HardwareDetectionSections.Gpu);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Gpu, ex); }

            // 5. Operating System (Canonical Single-Source Windows Identity)
            try
            {
                var osId = CanonicalSystemIdentity.GetWindowsIdentity();
                var osCompat = CanonicalSystemIdentity.EvaluateWindowsCompatibility(osId);
                snap.Windows.OsFamily = osId.OsFamily;
                snap.Windows.ProductName = osId.ProductName;
                snap.Windows.DisplayVersion = osId.DisplayVersion;
                snap.Windows.BuildNumber = osId.BuildNumber;
                snap.Windows.Ubr = osId.Ubr;
                snap.Windows.Edition = osId.Edition;
                snap.Windows.Architecture = osId.Architecture;
                snap.Windows.Language = osId.Language;
                snap.Windows.SourcesUsed = osId.SourcesUsed;
                snap.Windows.DiscrepancyDetected = osId.DiscrepancyDetected;
                snap.Windows.DiscrepancyNote = osId.DiscrepancyNote;
                snap.Windows.IsSupportedWindows = osCompat.IsSupported;
                snap.Windows.CompatibilityTier = osCompat.Tier.ToString();
                snap.Windows.CompatibilityReason = osCompat.VerdictReason;
                snap.Windows.SupportsHags = osCompat.SupportsHags;
                snap.Windows.SupportsWindowedOptimizations = osCompat.SupportsWindowedOptimizations;
                snap.Windows.SupportsBypassIo = osCompat.SupportsBypassIo;

                int osBuildNum = osId.Build > 0 ? osId.Build : Environment.OSVersion.Version.Build;
                foreach (var g in snap.Gpus)
                {
                    g.SupportsHags = IsHagsCapableGpu(g, osBuildNum);
                    g.IsNvidiaRtx = g.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase);
                    g.IsAmdRadeonRx = g.Name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase);
                    g.IsIntelArc = g.Name.Contains("Arc", StringComparison.OrdinalIgnoreCase);
                    g.SupportsDirectX12Ultimate = g.IsNvidiaRtx || (g.IsAmdRadeonRx && (g.Name.Contains("6") || g.Name.Contains("7") || g.Name.Contains("8") || g.Name.Contains("9"))) || g.IsIntelArc;
                    g.SupportsVrr = g.IsDiscrete && (g.Vendor == DetectedGpuVendor.Nvidia || g.Vendor == DetectedGpuVendor.Amd || g.IsIntelArc);
                }
                diag.MarkCompleted(HardwareDetectionSections.OperatingSystem);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.OperatingSystem, ex); }

            // 6. Power & Battery Status
            try
            {
                if (GetSystemPowerStatus(out var pwr))
                {
                    snap.IsOnBattery = pwr.ACLineStatus == 0;
                    snap.BatteryPercentage = pwr.BatteryLifePercent <= 100 ? pwr.BatteryLifePercent : 100;
                    var chassis = BiosOptimizer.Core.Common.CanonicalSystemIdentity.DetectChassisAndBattery();
                    bool rawBatteryPresent = pwr.BatteryFlag != 128 && pwr.BatteryFlag != 255;
                    snap.IsLaptop = chassis.IsLaptop ?? (rawBatteryPresent && chassis.HasInternalBattery != false);
                    snap.AcLineStatusRaw = pwr.ACLineStatus;
                    snap.BatteryFlagRaw = pwr.BatteryFlag;
                    diag.MarkCompleted(HardwareDetectionSections.Power);
                }
                else
                {
                    diag.MarkFailed(HardwareDetectionSections.Power, $"GetSystemPowerStatus failed (Win32 error {Marshal.GetLastWin32Error()}).");
                }
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Power, ex); }

            // 7. Storage Hardware Capabilities (NVMe, SATA SSD, HDD, TRIM)
            snap.Storage.HasNvmeDrive = false;
            snap.Storage.HasSataSsd = false;
            snap.Storage.HasHdd = false;
            snap.Storage.SystemDriveIsNvme = false;
            snap.Storage.IsTrimEnabled = false;
            snap.Storage.SystemDriveType = "Fixed Storage";
            snap.Storage.PrimaryDriveInterface = "Unknown";
            try
            {
                var storageEngine = new BiosOptimizer.Core.Implementations.Storage.StorageEngine();
                var physicalDrives = storageEngine.GetDrives();
                var storageDiag = storageEngine.EvaluateStoragePerformanceAndPaging();

                bool anyNvme = physicalDrives.Any(d => d.MediaType.Contains("NVMe", StringComparison.OrdinalIgnoreCase));
                bool anySataSsd = physicalDrives.Any(d => d.MediaType.Contains("SSD", StringComparison.OrdinalIgnoreCase) && !d.MediaType.Contains("NVMe", StringComparison.OrdinalIgnoreCase));
                bool anyHdd = physicalDrives.Any(d => d.MediaType.Contains("HDD", StringComparison.OrdinalIgnoreCase) || d.MediaType.Contains("Fixed hard disk", StringComparison.OrdinalIgnoreCase));
                var sysDrive = physicalDrives.FirstOrDefault(d => d.IsSystemDrive);

                string sysType = sysDrive?.MediaType ?? storageDiag.SystemDriveType;
                bool sysIsNvme = sysType.Contains("NVMe", StringComparison.OrdinalIgnoreCase);
                bool sysIsSsd = sysIsNvme || sysType.Contains("SSD", StringComparison.OrdinalIgnoreCase);

                snap.Storage.HasNvmeDrive = anyNvme || sysIsNvme;
                snap.Storage.HasSataSsd = anySataSsd || (storageDiag.HasNvmeOrSsd && !sysIsNvme);
                snap.Storage.HasHdd = anyHdd || storageDiag.HasSlowHdd;
                snap.Storage.SystemDriveIsNvme = sysIsNvme;
                snap.Storage.SystemDriveType = sysType;
                snap.Storage.IsTrimEnabled = storageDiag.IsTrimEnabled;
                snap.Storage.PrimaryDriveInterface = sysIsNvme ? "NVMe / PCIe" : (sysIsSsd ? "SATA SSD" : (snap.Storage.HasHdd ? "SATA HDD" : "Unknown"));
                snap.Storage.Devices = physicalDrives.Select(d => new StorageDeviceSnapshot
                {
                    VolumeName = d.Name,
                    DriveFormat = d.DriveFormat,
                    IsSystemVolume = d.IsSystemDrive,
                    IsMappedToPhysicalDisk = d.PhysicalDiskIndex.HasValue,
                    Model = d.Model,
                    InterfaceType = d.InterfaceType,
                    MediaType = d.MediaType,
                    PhysicalDiskTotalBytes = d.PhysicalDiskTotalBytes,
                    VolumeTotalBytes = d.TotalBytes,
                    VolumeFreeBytes = d.AvailableFreeBytes,
                    SmartStatus = d.SmartStatus
                }).ToList();
                diag.MarkCompleted(HardwareDetectionSections.Storage);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Storage, ex); }

            // 8. Firmware & BIOS Intelligence (UEFI, Secure Boot, TPM, Virtualization, Resizable BAR, OEM)
            snap.Firmware.IsUefi = false;
            snap.Firmware.ResizableBarSupported = false;
            snap.Firmware.Above4GDecodingEnabled = false;
            try
            {
                using var secKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
                int? sbState = secKey?.GetValue("UEFISecureBootEnabled") as int?;
                snap.Firmware.SecureBootRegistryValue = sbState;
                snap.Firmware.IsUefi = sbState.HasValue;
                snap.Firmware.SecureBootState = (sbState == 1) ? "Enabled" : (sbState == 0 ? "Disabled" : "Unsupported");

                using var tpmKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\TPM\WMI");
                snap.Firmware.TpmVersion = (tpmKey != null) ? "2.0" : "None";
                snap.Firmware.TpmServicePresent = tpmKey != null;

                try
                {
                    if (GetFirmwareType(out int fwType))
                        snap.Firmware.FirmwareTypeRaw = fwType;
                }
                catch { }

                snap.Firmware.ResizableBarSupported = snap.Gpus.Exists(g => g.IsDiscrete && (g.IsNvidiaRtx || g.IsAmdRadeonRx || g.IsIntelArc));
                snap.Firmware.Above4GDecodingEnabled = snap.Firmware.ResizableBarSupported;

                try
                {
                    using var hvSearcher = new System.Management.ManagementObjectSearcher("SELECT VirtualizationFirmwareEnabled FROM Win32_Processor");
                    foreach (System.Management.ManagementObject obj in hvSearcher.Get())
                    {
                        if (obj["VirtualizationFirmwareEnabled"] is bool virt)
                        {
                            snap.Firmware.VirtualizationFirmwareEnabled = virt;
                            diag.MarkCompleted(HardwareDetectionSections.FirmwareVirtualization);
                            break;
                        }
                    }
                    if (!diag.IsCompleted(HardwareDetectionSections.FirmwareVirtualization))
                        diag.MarkFailed(HardwareDetectionSections.FirmwareVirtualization, "Win32_Processor did not report VirtualizationFirmwareEnabled.");
                }
                catch (Exception ex)
                {
                    snap.Firmware.VirtualizationFirmwareEnabled = false;
                    diag.MarkFailed(HardwareDetectionSections.FirmwareVirtualization, ex);
                }

                try
                {
                    using var dgKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard");
                    snap.Firmware.IommuDmaProtectionEnabled = dgKey != null &&
                        Convert.ToInt32(dgKey.GetValue("EnableVirtualizationBasedSecurity", 0)) == 1;
                }
                catch
                {
                    snap.Firmware.IommuDmaProtectionEnabled = false;
                }

                string mf = (snap.Manufacturer + " " + snap.Motherboard).ToUpperInvariant();
                if (mf.Contains("ASUS")) snap.Firmware.OemVendor = "ASUS";
                else if (mf.Contains("MSI") || mf.Contains("MICRO-STAR")) snap.Firmware.OemVendor = "MSI";
                else if (mf.Contains("GIGABYTE") || mf.Contains("AORUS")) snap.Firmware.OemVendor = "Gigabyte / AORUS";
                else if (mf.Contains("DELL") || mf.Contains("ALIENWARE")) snap.Firmware.OemVendor = "Dell / Alienware";
                else if (mf.Contains("HP") || mf.Contains("HEWLETT")) snap.Firmware.OemVendor = "HP";
                else if (mf.Contains("LENOVO") || mf.Contains("LEGION")) snap.Firmware.OemVendor = "Lenovo / Legion";
                else if (mf.Contains("ASROCK")) snap.Firmware.OemVendor = "ASRock";
                else snap.Firmware.OemVendor = !string.IsNullOrWhiteSpace(snap.Manufacturer) && snap.Manufacturer != "Unknown" ? snap.Manufacturer : "Universal";
                diag.MarkCompleted(HardwareDetectionSections.Firmware);
            }
            catch (Exception ex) { diag.MarkFailed(HardwareDetectionSections.Firmware, ex); }

            // 6. Peripheral Hardware Detection (Touchscreen and Audio Components)
            try
            {
                int digitizer = GetSystemMetrics(SM_DIGITIZER);
                int touches = GetSystemMetrics(SM_MAXIMUMTOUCHES);
                snap.HasTouchScreen = (digitizer & 0x07) != 0 || touches > 0;
            }
            catch
            {
                snap.HasTouchScreen = false;
            }

            try
            {
                if (waveOutGetNumDevs() > 0)
                {
                    snap.HasAudioDevice = true;
                }
                else
                {
                    using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}");
                    snap.HasAudioDevice = k != null && k.SubKeyCount > 0;
                }
            }
            catch
            {
                snap.HasAudioDevice = false;
            }

            // 10. Network Adapters & Driver Capabilities
            DetectNetworkCapabilities(snap.Network);
            diag.MarkCompleted(HardwareDetectionSections.Network);

            // 11. Thermal & Sensor Availability
            DetectThermalAvailability(snap.Thermal);
            diag.MarkCompleted(HardwareDetectionSections.Thermal);

            // 12. Privileges, Session & Platform API Availability
            DetectPrivilegeCapabilities(snap.Privileges);
            diag.MarkCompleted(HardwareDetectionSections.Privileges);

            return snap;
        }

        /// <summary>
        /// Capability-based instruction-set probe using the runtime's hardware intrinsics support flags.
        /// Reports only what the processor and OS actually expose to this process; never inferred from model names.
        /// </summary>
        internal static List<string> ProbeInstructionSetExtensions()
        {
            var list = new List<string>();
            if (System.Runtime.Intrinsics.X86.Sse2.IsSupported) list.Add("SSE2");
            if (System.Runtime.Intrinsics.X86.Sse3.IsSupported) list.Add("SSE3");
            if (System.Runtime.Intrinsics.X86.Ssse3.IsSupported) list.Add("SSSE3");
            if (System.Runtime.Intrinsics.X86.Sse41.IsSupported) list.Add("SSE4.1");
            if (System.Runtime.Intrinsics.X86.Sse42.IsSupported) list.Add("SSE4.2");
            if (System.Runtime.Intrinsics.X86.Popcnt.IsSupported) list.Add("POPCNT");
            if (System.Runtime.Intrinsics.X86.Aes.IsSupported) list.Add("AES-NI");
            if (System.Runtime.Intrinsics.X86.Pclmulqdq.IsSupported) list.Add("PCLMULQDQ");
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported) list.Add("AVX");
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) list.Add("AVX2");
            if (System.Runtime.Intrinsics.X86.Fma.IsSupported) list.Add("FMA3");
            if (System.Runtime.Intrinsics.X86.Bmi1.IsSupported) list.Add("BMI1");
            if (System.Runtime.Intrinsics.X86.Bmi2.IsSupported) list.Add("BMI2");
            if (System.Runtime.Intrinsics.X86.Lzcnt.IsSupported) list.Add("LZCNT");
            if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported) list.Add("AVX-512F");
            if (System.Runtime.Intrinsics.X86.Avx512BW.IsSupported) list.Add("AVX-512BW");
            if (System.Runtime.Intrinsics.X86.Avx512Vbmi.IsSupported) list.Add("AVX-512VBMI");
            if (System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported) list.Add("ARM-AdvSIMD");
            if (System.Runtime.Intrinsics.Arm.Aes.IsSupported) list.Add("ARM-AES");
            if (System.Runtime.Intrinsics.Arm.Crc32.IsSupported) list.Add("ARM-CRC32");
            if (System.Runtime.Intrinsics.Arm.Sha256.IsSupported) list.Add("ARM-SHA256");
            if (System.Runtime.Intrinsics.Arm.Dp.IsSupported) list.Add("ARM-DotProd");
            if (System.Runtime.Intrinsics.Arm.Rdm.IsSupported) list.Add("ARM-RDM");
            return list;
        }

        private static string DetectCpuGenerationHint(string cpuName)
        {
            if (string.IsNullOrWhiteSpace(cpuName)) return "";
            if (cpuName.Contains("Core Ultra", StringComparison.OrdinalIgnoreCase)) return "Intel Core Ultra (Arrow/Meteor/Lunar Lake)";
            if (Regex.IsMatch(cpuName, @"i[3579]-14\d{3}", RegexOptions.IgnoreCase)) return "Intel 14th Gen (Raptor Lake Refresh)";
            if (Regex.IsMatch(cpuName, @"i[3579]-13\d{3}", RegexOptions.IgnoreCase)) return "Intel 13th Gen (Raptor Lake)";
            if (Regex.IsMatch(cpuName, @"i[3579]-12\d{3}", RegexOptions.IgnoreCase)) return "Intel 12th Gen (Alder Lake)";
            if (Regex.IsMatch(cpuName, @"i[3579]-1[01]\d{3}", RegexOptions.IgnoreCase)) return "Intel 10th/11th Gen";
            if (cpuName.Contains("Ryzen AI", StringComparison.OrdinalIgnoreCase)) return "AMD Ryzen AI (Strix/Hawk Point)";
            if (Regex.IsMatch(cpuName, @"Ryzen\s+[3579]\s+9\d{3}", RegexOptions.IgnoreCase)) return "AMD Zen 5 (Ryzen 9000)";
            if (Regex.IsMatch(cpuName, @"Ryzen\s+[3579]\s+7\d{3}", RegexOptions.IgnoreCase)) return "AMD Zen 4 (Ryzen 7000)";
            if (Regex.IsMatch(cpuName, @"Ryzen\s+[3579]\s+5\d{3}", RegexOptions.IgnoreCase)) return "AMD Zen 3 (Ryzen 5000)";
            return "";
        }

        private static void DetectNetworkCapabilities(NetworkHardwareSnapshot net)
        {
            try
            {
                var ifaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .ToList();

                net.ActiveAdapterCount = ifaces.Count;
                foreach (var iface in ifaces)
                {
                    if (!string.IsNullOrWhiteSpace(iface.Description))
                        net.AdapterNames.Add(iface.Description);
                    else if (!string.IsNullOrWhiteSpace(iface.Name))
                        net.AdapterNames.Add(iface.Name);

                    if (iface.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        net.HasWifi = true;
                    else if (iface.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                             iface.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                             iface.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT)
                        net.HasPhysicalNic = true;

                    if (iface.Speed > 0)
                    {
                        double mbps = iface.Speed / 1_000_000.0;
                        if (mbps > net.MaxLinkSpeedMbps)
                            net.MaxLinkSpeedMbps = Math.Round(mbps, 1);
                    }
                }

                using var nicClass = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e962-e325-11ce-bfc1-08002be10318}");
                if (nicClass != null)
                {
                    foreach (var sub in nicClass.GetSubKeyNames().Where(s => Regex.IsMatch(s, @"^\d{4}$")))
                    {
                        using var subKey = nicClass.OpenSubKey(sub);
                        if (subKey == null) continue;
                        if (subKey.GetValue("*RSS") != null) net.HasRssSupport = true;
                        if (subKey.GetValue("*InterruptModeration") != null) net.HasInterruptModerationSupport = true;
                    }
                }
            }
            catch { }
        }

        private static void DetectThermalAvailability(ThermalHardwareSnapshot thermal)
        {
            int count = 0;
            var sources = new List<string>();
            try
            {
                using var acpi = new System.Management.ManagementObjectSearcher(@"root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                int acpiCount = acpi.Get().Count;
                if (acpiCount > 0)
                {
                    count += acpiCount;
                    sources.Add("ACPI ThermalZone");
                }
            }
            catch { }

            try
            {
                using var nvme = new System.Management.ManagementObjectSearcher(@"root\microsoft\windows\storage", "SELECT Temperature FROM MSFT_StorageReliabilityCounter");
                foreach (System.Management.ManagementObject obj in nvme.Get())
                {
                    if (obj["Temperature"] != null && Convert.ToInt32(obj["Temperature"]) > 0)
                    {
                        count++;
                        if (!sources.Contains("Storage Reliability")) sources.Add("Storage Reliability");
                    }
                }
            }
            catch { }

            thermal.SensorCount = count;
            thermal.HasThermalSensors = count > 0;
            thermal.ThermalSource = sources.Count > 0 ? string.Join(", ", sources) : "Unavailable";
            thermal.UnavailableReason = count > 0 ? "" : "No WMI ACPI or storage thermal sensors exposed (common on desktop OEMs/VMs without vendor driver).";
        }

        private static void DetectPrivilegeCapabilities(PrivilegeCapabilitiesSnapshot priv)
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(id);
                priv.IsRunningAsSystem = id.IsSystem;
                priv.IsElevated = id.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator);
                priv.IsSession0 = Process.GetCurrentProcess().SessionId == 0;
            }
            catch { }

            try
            {
                using var hklmCheck = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\BiosOptimizer", true);
                priv.CanWriteHklm = hklmCheck != null || priv.IsElevated;
            }
            catch
            {
                priv.CanWriteHklm = priv.IsElevated;
            }

            priv.CanConfigureServices = priv.IsElevated;
            priv.PowerCfgAvailable = File.Exists(Path.Combine(Environment.SystemDirectory, "powercfg.exe"));

            try
            {
                using var wmi = new System.Management.ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem");
                priv.WmiAvailable = wmi.Get().Count > 0;
            }
            catch
            {
                priv.WmiAvailable = false;
            }
        }

        internal static int? DetectPhysicalCoreCount()
        {
            var cpu = new CpuHardwareSnapshot();
            DetectProcessorTopology(cpu);
            return cpu.PhysicalCores > 0 ? cpu.PhysicalCores : null;
        }

        private static void DetectProcessorTopology(CpuHardwareSnapshot cpu, bool forceRefresh = false)
        {
            var topo = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetCpuTopology(forceRefresh);
            cpu.PhysicalCores = topo.PhysicalCores;
            cpu.LogicalProcessors = topo.LogicalProcessors;
            cpu.PerformanceCores = topo.PerformanceCores;
            cpu.EfficientCores = topo.EfficientCores;
            cpu.IsHybridCpu = topo.IsHybridCpu;
            cpu.PerformanceCoreAffinityMask = topo.PerformanceCoreAffinityMask;
            cpu.EfficientCoreAffinityMask = topo.EfficientCoreAffinityMask;
            cpu.L3CacheInstanceCount = topo.L3CacheInstanceCount > 0 ? topo.L3CacheInstanceCount : 1;
            cpu.L3CacheSizesBytes = topo.L3CacheSizesBytes;
            cpu.IsTopologyExact = topo.IsTopologyExact;
            cpu.TopologySource = topo.TopologySource;
            cpu.IsDualCcdAmd3DVcache = cpu.IsAmd && cpu.IsAmd3DVcache && topo.L3CacheSizesBytes.Count >= 2 && topo.L3CacheSizesBytes.Distinct().Count() > 1;
        }

        internal static double? DetectInstalledRamGb()
        {
            try
            {
                if (GetPhysicallyInstalledSystemMemory(out long memKb) && memKb > 0)
                {
                    double gb = memKb / (1024.0 * 1024.0);
                    return Math.Round(gb, 1);
                }
            }
            catch { }

            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT Capacity FROM Win32_PhysicalMemory");
                ulong totalBytes = 0;
                foreach (var obj in searcher.Get())
                {
                    if (ulong.TryParse(obj["Capacity"]?.ToString(), out ulong cap))
                        totalBytes += cap;
                }
                if (totalBytes > 0)
                    return Math.Round(totalBytes / (1024.0 * 1024.0 * 1024.0), 1);
            }
            catch { }

            return null;
        }

        private static void PopulateSmbiosMemoryDetails(MemoryHardwareSnapshot mem, HardwareDetectionDiagnostics? diag = null)
        {
            try
            {
                int dimmCount = 0;
                int maxSpeed = 0;
                string memType = "Unknown";
                var modules = new List<MemoryModuleSnapshot>();
                using (var searcher = new System.Management.ManagementObjectSearcher("SELECT Capacity, DeviceLocator, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory"))
                {
                    foreach (var obj in searcher.Get())
                    {
                        dimmCount++;
                        int.TryParse(obj["ConfiguredClockSpeed"]?.ToString(), out int spd);
                        int.TryParse(obj["Speed"]?.ToString(), out int ratedSpd);
                        int configuredSpd = spd;
                        if (spd <= 0) spd = ratedSpd;
                        if (spd > maxSpeed) maxSpeed = spd;

                        int.TryParse(obj["SMBIOSMemoryType"]?.ToString(), out int smbios);
                        long.TryParse(obj["Capacity"]?.ToString(), out long capacity);
                        modules.Add(new MemoryModuleSnapshot
                        {
                            DeviceLocator = obj["DeviceLocator"]?.ToString()?.Trim() ?? string.Empty,
                            CapacityBytes = capacity,
                            SpeedMts = ratedSpd,
                            ConfiguredSpeedMts = configuredSpd,
                            SmbiosMemoryType = smbios
                        });
                        if (smbios == 34) memType = "DDR5";
                        else if (smbios == 30) memType = "LPDDR5";
                        else if (smbios == 26) memType = "DDR4";
                        else if (smbios == 24) memType = "DDR3";
                    }
                }

                int totalSlots = 0;
                try
                {
                    using var arrSearcher = new System.Management.ManagementObjectSearcher("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray");
                    foreach (var obj in arrSearcher.Get())
                    {
                        if (int.TryParse(obj["MemoryDevices"]?.ToString(), out int devCount))
                            totalSlots += devCount;
                    }
                }
                catch { }

                mem.Modules = modules;
                mem.DimmCount = dimmCount;
                mem.TotalSlots = totalSlots > 0 ? totalSlots : dimmCount;
                mem.SpeedMhz = maxSpeed;
                mem.MemoryType = memType;
                mem.ChannelMode = dimmCount switch
                {
                    >= 4 => "Quad Channel",
                    >= 2 => "Dual Channel",
                    1 => "Single Channel",
                    _ => "Unknown"
                };

                string speedPart = maxSpeed > 0 ? $"{memType}-{maxSpeed}" : memType;
                mem.SpecFormatted = dimmCount > 0 && memType != "Unknown"
                    ? $"{speedPart} ({dimmCount} DIMM{(dimmCount == 1 ? "" : "s")})"
                    : memType != "Unknown" ? speedPart : "System Memory";
                diag?.MarkCompleted(HardwareDetectionSections.MemoryModules);
            }
            catch (Exception ex) { diag?.MarkFailed(HardwareDetectionSections.MemoryModules, ex); }
        }

        private static bool IsHagsCapableGpu(GpuDeviceSnapshot gpu, int osBuild)
        {
            if (osBuild < 19041)
            {
                gpu.HagsDiagnosticReason = $"Windows build {osBuild} is below minimum requirement 19041 (Windows 10 2004+)";
                return false;
            }

            // Direct OS-level evidence: if HwSchMode is exposed in GraphicsDrivers registry on a discrete GPU host, driver and OS support it
            if (gpu.IsDiscrete)
            {
                try
                {
                    using var hagsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
                    if (hagsKey?.GetValue("HwSchMode") != null)
                    {
                        gpu.HagsDiagnosticReason = "Supported (OS-exposed HwSchMode scheduling interface present)";
                        return true;
                    }
                }
                catch { }
            }

            string name = (gpu.Name ?? "").ToUpperInvariant();

            // NVIDIA: Pascal (GTX 10-series) and later microarchitectures officially support HAGS (Driver 451.48+, WDDM 2.7+)
            if (gpu.Vendor == DetectedGpuVendor.Nvidia || name.Contains("NVIDIA"))
            {
                bool isPrePascal = name.Contains("GTX 9") || name.Contains("GTX 8") || name.Contains("GTX 7") ||
                                   name.Contains("GTX 6") || name.Contains("GTX 5") || name.Contains("GTX 4") ||
                                   name.Contains("GT 7") || name.Contains("GT 6") || name.Contains("QUADRO K") ||
                                   name.Contains("QUADRO M");

                if (isPrePascal)
                {
                    gpu.HagsDiagnosticReason = "NVIDIA Maxwell or earlier GPU detected; HAGS requires Pascal (GTX 10-series) or newer";
                    return false;
                }

                bool isPascalOrNewer = name.Contains("GTX 10") || name.Contains("1050") || name.Contains("1060") ||
                       name.Contains("1070") || name.Contains("1080") || name.Contains("GT 1030") ||
                       name.Contains("TITAN X") || name.Contains("TITAN XP") || name.Contains("QUADRO P") ||
                       name.Contains("TESLA P") || name.Contains("MX150") || name.Contains("MX250") ||
                       name.Contains("MX350") || name.Contains("RTX") || name.Contains("GTX 16") ||
                       name.Contains("TITAN RTX") || name.Contains("QUADRO RTX") || name.Contains("RTX A") ||
                       name.Contains("A100") || name.Contains("A10") || name.Contains("A40") ||
                       name.Contains("A6000") || name.Contains("A16") || name.Contains("A2") ||
                       name.Contains("H100") || name.Contains("H200") || name.Contains("B100") ||
                       name.Contains("B200") || name.Contains("T400") || name.Contains("T600") ||
                       name.Contains("T1000") || name.Contains("L40") || name.Contains("L4");

                if (isPascalOrNewer)
                {
                    gpu.HagsDiagnosticReason = "NVIDIA Pascal or newer GPU detected (requires Driver 451.48+ and WDDM 2.7+)";
                    return true;
                }

                gpu.HagsDiagnosticReason = "NVIDIA legacy architecture detected; HAGS requires Pascal or newer";
                return false;
            }

            // AMD: RDNA1, RDNA2, RDNA3, RDNA3.5+ architectures officially support HAGS (Adrenalin 20.5.1+, WDDM 2.7+)
            if (gpu.Vendor == DetectedGpuVendor.Amd || name.Contains("AMD") || name.Contains("RADEON"))
            {
                bool isPreRdna = name.Contains("RX 5") && !name.Contains("RX 5600") && !name.Contains("RX 5700") && !name.Contains("RX 5500") && !name.Contains("RX 5300");
                if (isPreRdna || name.Contains("RX 4") || name.Contains("R9") || name.Contains("R7") || name.Contains("HD 7") || name.Contains("VEGA"))
                {
                    gpu.HagsDiagnosticReason = "AMD Polaris, Vega, or older GCN architecture detected; HAGS requires RDNA 1 or newer (RX 5000+)";
                    return false;
                }

                bool isRdna = name.Contains("RX 5300") || name.Contains("RX 5500") || name.Contains("RX 5600") ||
                       name.Contains("RX 5700") || name.Contains("RX 6") || name.Contains("RX 7") ||
                       name.Contains("RX 8") || name.Contains("RX 9") || name.Contains("680M") || name.Contains("660M") ||
                       name.Contains("780M") || name.Contains("760M") || name.Contains("880M") ||
                       name.Contains("890M") || name.Contains("8050S") || name.Contains("8060S") ||
                       name.Contains("PRO W5") || name.Contains("PRO W6") ||
                       name.Contains("PRO W7");

                if (isRdna)
                {
                    gpu.HagsDiagnosticReason = "AMD RDNA architecture detected (requires Adrenalin 20.5.1+ and WDDM 2.7+)";
                    return true;
                }

                gpu.HagsDiagnosticReason = "AMD legacy architecture detected; HAGS requires RDNA (RX 5000 series or newer)";
                return false;
            }

            // Intel: Arc (Alchemist / Battlemage) and Core Ultra integrated Xe-LPG (driver 31.0.101.4091+, WDDM 3.0+)
            if (gpu.Vendor == DetectedGpuVendor.Intel || name.Contains("INTEL"))
            {
                bool isArcOrXeLpg = name.Contains("ARC") || name.Contains("XE-LPG") || name.Contains("XE2") || name.Contains("CORE ULTRA") || name.Contains("GRAPHICS A") || name.Contains("GRAPHICS B");
                if (isArcOrXeLpg)
                {
                    gpu.HagsDiagnosticReason = "Intel Arc or Core Ultra Xe-LPG architecture detected (requires driver 31.0.101.4091+ and WDDM 3.0+)";
                    return true;
                }

                gpu.HagsDiagnosticReason = "Intel UHD or Iris Xe architecture detected; HAGS requires Intel Arc (Alchemist/Battlemage) or Core Ultra Xe-LPG";
                return false;
            }

            gpu.HagsDiagnosticReason = "GPU vendor or architecture does not support hardware-accelerated GPU scheduling";
            return false;
        }
    }
}
