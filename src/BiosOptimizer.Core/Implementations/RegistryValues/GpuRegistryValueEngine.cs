using System;

using System.Collections.Generic;

using System.Diagnostics;

using System.IO;

using System.Linq;

using System.Runtime.InteropServices;

using System.Text.Json;

using System.Text.RegularExpressions;

using System.Threading;

using System.Threading.Tasks;

using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Services;

using Microsoft.Win32;



namespace BiosOptimizer.Core.Implementations.RegistryValues

{

    public enum GpuVendorType

    {

        Nvidia,

        Amd,

        Intel,

        Unknown

    }



    public enum GpuRegistryCategory

    {

        Universal,

        NvidiaSpecific,

        AmdSpecific,

        Diagnostic

    }



    public enum GpuOptimizationRisk

    {

        Safe,

        LowRisk,

        MediumRisk,

        HighRisk,

        DiagnosticOnly,

        Experimental,

        Unsupported

    }



    public class GpuHardwareInfo

    {

        public string Name { get; set; } = "Generic Graphics Adapter";

        public GpuVendorType VendorType { get; set; } = GpuVendorType.Unknown;

        public string VendorName { get; set; } = "Unknown Vendor";

        public string DriverVersion { get; set; } = "Unknown";

        public string DriverDate { get; set; } = "Unknown";

        public string WddmVersion { get; set; } = "WDDM 2.7+";

        public double WddmNumeric { get; set; } = 2.7;

        public string GpuType { get; set; } = "Discrete"; // Discrete, Integrated, Hybrid

        public bool IsPrimary { get; set; } = true;

        public int GpuCount { get; set; } = 1;

        public bool IsLaptop { get; set; } = false;

        public bool IsOnBattery { get; set; } = false;

        public bool IsHybridGraphics { get; set; } = false;

        public string WindowsVersion { get; set; } = "Windows 11 / 10";

        public string WindowsBuild { get; set; } = "Unknown";

        public string AdapterRegistryKeyPath { get; set; } = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000";

        public bool SupportsHags { get; set; } = false;

        public string HagsDiagnosticReason { get; set; } = string.Empty;

    }



    public class GpuRegistryItem

    {

        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;

        public GpuRegistryCategory Category { get; set; } = GpuRegistryCategory.Universal;

        public string CategoryDisplayName => Category switch

        {

            GpuRegistryCategory.Universal => "UNIVERSAL GPU",

            GpuRegistryCategory.NvidiaSpecific => "NVIDIA-SPECIFIC GPU",

            GpuRegistryCategory.AmdSpecific => "AMD-SPECIFIC GPU",

            GpuRegistryCategory.Diagnostic => "DIAGNOSTIC CONFIGURATION",

            _ => "GPU REGISTRY"

        };

        public string SubCategory { get; set; } = "Scheduling";

        public string RegistryPath { get; set; } = string.Empty;

        public string ValueName { get; set; } = string.Empty;

        public RegistryValueKind ValueType { get; set; } = RegistryValueKind.DWord;

        public string Description { get; set; } = string.Empty;

        public GpuOptimizationRisk Risk { get; set; } = GpuOptimizationRisk.LowRisk;

        public string RiskLevel => Risk switch

        {

            GpuOptimizationRisk.Safe => "SAFE",

            GpuOptimizationRisk.LowRisk => "LOW RISK",

            GpuOptimizationRisk.MediumRisk => "MEDIUM RISK",

            GpuOptimizationRisk.HighRisk => "HIGH RISK",

            GpuOptimizationRisk.DiagnosticOnly => "DIAGNOSTIC ONLY",

            GpuOptimizationRisk.Experimental => "EXPERIMENTAL",

            _ => "UNSUPPORTED"

        };

        public bool RequiresRestart { get; set; } = true;

        public bool RequiresAdmin { get; set; } = true;

        public bool AccessDenied { get; set; } = false;

        public string? ReadError { get; set; }

        public string HardwareRequirement { get; set; } = "Any Supported GPU";

        public string DriverRequirement { get; set; } = "WDDM 2.0+ Compatible Driver";

        public string WhyApplicable { get; set; } = string.Empty;

        public string WhyRecommended { get; set; } = string.Empty;



        public string CurrentValueDisplay { get; set; } = "Unknown";

        public object? CurrentValueRaw { get; set; }

        public string TargetValueDisplay { get; set; } = "Unknown";

        public object? TargetValueRaw { get; set; }



        public RegistryValueStatus Status { get; set; } = RegistryValueStatus.Recommended;

        public string StatusText => Status switch

        {

            RegistryValueStatus.AlreadyConfigured => "ALREADY CONFIGURED",

            RegistryValueStatus.Recommended => "APPLICABLE",

            RegistryValueStatus.RequiresRestart => "RESTART REQUIRED",

            RegistryValueStatus.NotApplicable => "NOT APPLICABLE",

            RegistryValueStatus.Failed => "FAILED",

            _ => "VERIFICATION REQUIRED"

        };



        public bool IsApplicable => Status != RegistryValueStatus.NotApplicable && Risk != GpuOptimizationRisk.Unsupported;

        public bool IsHardwareCompatible => Status != RegistryValueStatus.NotApplicable && Risk != GpuOptimizationRisk.Unsupported;

        public bool CanApply => IsApplicable && 

                                (Status == RegistryValueStatus.Recommended || Status == RegistryValueStatus.Failed) && 

                                Risk != GpuOptimizationRisk.DiagnosticOnly && 

                                Risk != GpuOptimizationRisk.Unsupported &&

                                Category != GpuRegistryCategory.Diagnostic;

        public bool HasBackup { get; set; }

        public string VerificationMethod { get; set; } = "Live Windows Registry readback verification";

        public string VerificationStatus { get; set; } = "UNVERIFIED";

        public string RollbackStatus { get; set; } = "AVAILABLE";

    }



    public class GpuRegistrySnapshot

    {

        public string ItemId { get; set; } = string.Empty;

        public string RegistryPath { get; set; } = string.Empty;

        public string ValueName { get; set; } = string.Empty;

        public object? PreviousValueRaw { get; set; }

        public string ValueTypeString { get; set; } = "DWord";

        public bool PreviousExisted { get; set; }

        public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    }



    public class GpuRegistryValueEngine

    {

        private static readonly Lazy<GpuRegistryValueEngine> _lazy = new(() => new GpuRegistryValueEngine());

        public static GpuRegistryValueEngine Instance => _lazy.Value;



        private static string SnapshotDirectory => !string.IsNullOrWhiteSpace(SnapshotDirectoryOverrideForTests)
            ? SnapshotDirectoryOverrideForTests!
            : Path.Combine(
                BiosOptimizer.Core.Common.HostIsolation.LocalAppData,
                "ErrorOptimizer", "GpuRegistry");

        private static string SnapshotFile => Path.Combine(SnapshotDirectory, "GpuRegistrySnapshots.json");

        public static string? SnapshotDirectoryOverrideForTests { get; set; }
        public static Func<RegistryKey, string, string, (bool Handled, object? Value)>? RegistryReadHookForTests { get; set; }
        public static Action<string, string, object?, RegistryValueKind>? RegistryWriteHookForTests { get; set; }

        public static void ResetTestHooks()
        {
            SnapshotDirectoryOverrideForTests = null;
            RegistryReadHookForTests = null;
            RegistryWriteHookForTests = null;
        }



        private GpuHardwareInfo? _cachedHardware;

        private readonly object _lock = new();



        public void InvalidateCache()
        {
            lock (_lock)
            {
                _cachedHardware = null;
            }
        }

        public GpuRegistryValueEngine()

        {
            try
            {
                BiosOptimizer.Core.V4.Architecture.UniversalHardwareProfileProvider.Instance.HardwareProfileChanged += _ => InvalidateCache();
            }
            catch { }

            try

            {

                if (!Directory.Exists(SnapshotDirectory))

                {

                    Directory.CreateDirectory(SnapshotDirectory);

                }

            }

            catch { }

        }



        // ── 1. Real Hardware Detection ──────────────────────────────────────

        public GpuHardwareInfo DetectGpuHardware(bool forceRescan = false)

        {

            lock (_lock)

            {

                if (!forceRescan && _cachedHardware != null)

                {

                    return _cachedHardware;

                }



                var info = new GpuHardwareInfo();



                // Read OS details from Registry

                try
                {
                    var osId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
                    info.WindowsVersion = string.IsNullOrWhiteSpace(osId.EditionAndVersion) ? "Windows" : osId.EditionAndVersion;
                    info.WindowsBuild = string.IsNullOrWhiteSpace(osId.BuildNumber)
                        ? Environment.OSVersion.Version.Build.ToString()
                        : osId.BuildNumber;
                }
                catch
                {
                    info.WindowsVersion = "Windows";
                    info.WindowsBuild = Environment.OSVersion.Version.Build.ToString();
                }



                // Detect Laptop vs Desktop

                try

                {

                    var p = HardwareProfiler.GetQuickProfile(forceRefresh: forceRescan);
                    var chassis = BiosOptimizer.Core.Common.CanonicalSystemIdentity.DetectChassisAndBattery(forceRefresh: forceRescan);
                    info.IsLaptop = chassis.IsLaptop ?? (p.IsBatteryPowered && chassis.HasInternalBattery != false);
                    info.IsOnBattery = p.IsBatteryPowered;

                }

                catch { }



                // Query Video Controller and Class Registry Key

                int detectedCount = 0;

                bool hasNvidia = false;

                bool hasAmd = false;

                bool hasIntel = false;

                string primaryName = "";

                string primaryDriver = "";

                string primaryDriverDate = "";

                string adapterKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000";



                try

                {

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



                            if (string.IsNullOrWhiteSpace(desc) || desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || desc.Contains("Remote", StringComparison.OrdinalIgnoreCase))

                                continue;



                            detectedCount++;



                            if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))

                            {

                                hasNvidia = true;

                                if (string.IsNullOrEmpty(primaryName) || !primaryName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))

                                {

                                    primaryName = desc;

                                    primaryDriver = drvVer;

                                    primaryDriverDate = drvDate;

                                    adapterKey = $@"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{sub}";

                                }

                            }

                            else if (desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || provider.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase))

                            {

                                hasAmd = true;

                                if (string.IsNullOrEmpty(primaryName) || (!primaryName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && !primaryName.Contains("AMD", StringComparison.OrdinalIgnoreCase)))

                                {

                                    primaryName = desc;

                                    primaryDriver = drvVer;

                                    primaryDriverDate = drvDate;

                                    adapterKey = $@"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{sub}";

                                }

                            }

                            else if (desc.Contains("Intel", StringComparison.OrdinalIgnoreCase) || desc.Contains("UHD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Iris", StringComparison.OrdinalIgnoreCase) || desc.Contains("Arc", StringComparison.OrdinalIgnoreCase))

                            {

                                hasIntel = true;

                                if (string.IsNullOrEmpty(primaryName))

                                {

                                    primaryName = desc;

                                    primaryDriver = drvVer;

                                    primaryDriverDate = drvDate;

                                    adapterKey = $@"SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{sub}";

                                }

                            }

                        }

                    }

                }

                catch { }



                if (string.IsNullOrEmpty(primaryName))

                {

                    primaryName = "DirectX Display Adapter";

                    primaryDriver = "Standard Windows Display Driver";

                    primaryDriverDate = DateTime.Now.ToString("yyyy-MM-dd");

                }



                info.Name = primaryName;

                info.DriverVersion = !string.IsNullOrEmpty(primaryDriver) ? primaryDriver : "Standard Driver";

                info.DriverDate = !string.IsNullOrEmpty(primaryDriverDate) ? primaryDriverDate : "Current";

                info.GpuCount = Math.Max(1, detectedCount);

                info.AdapterRegistryKeyPath = adapterKey;



                // Vendor classification

                if (hasNvidia)

                {

                    info.VendorType = GpuVendorType.Nvidia;

                    info.VendorName = "NVIDIA Corporation";

                }

                else if (hasAmd)

                {

                    info.VendorType = GpuVendorType.Amd;

                    info.VendorName = "Advanced Micro Devices (AMD)";

                }

                else if (hasIntel)

                {

                    info.VendorType = GpuVendorType.Intel;

                    info.VendorName = "Intel Corporation";

                }

                else

                {

                    info.VendorType = GpuVendorType.Unknown;

                    info.VendorName = "Standard VGA / Generic Display";

                }



                // Hybrid / Discrete detection

                if (detectedCount > 1 || (hasIntel && (hasNvidia || hasAmd)))

                {

                    info.IsHybridGraphics = true;

                    info.GpuType = "Hybrid (iGPU + dGPU)";

                }

                else if (hasIntel && !hasNvidia && !hasAmd)

                {

                    info.GpuType = "Integrated (iGPU)";

                }

                else

                {

                    info.GpuType = "Discrete (dGPU)";

                }



                // WDDM Version detection from GraphicsDrivers

                double wddm = 2.7;

                string wddmStr = "WDDM 2.7";

                try

                {

                    if (int.TryParse(info.WindowsBuild, out int bNum))
                    {
                        if (bNum >= 26100) { wddm = 3.2; wddmStr = "WDDM 3.2"; }
                        else if (bNum >= 22621) { wddm = 3.1; wddmStr = "WDDM 3.1"; }
                        else if (bNum >= 22000) { wddm = 3.0; wddmStr = "WDDM 3.0"; }
                        else if (bNum >= 19041) { wddm = 2.7; wddmStr = "WDDM 2.7"; }
                        else if (bNum >= 17763) { wddm = 2.5; wddmStr = "WDDM 2.5"; }
                        else if (bNum >= 14393) { wddm = 2.1; wddmStr = "WDDM 2.1"; }
                    }

                }

                catch { }

                info.WddmNumeric = wddm;

                info.WddmVersion = wddmStr;



                // HAGS support evaluation: Windows 10 2004+ (Build 19041+) + WDDM 2.7+ + Modern GPU architecture
                // NVIDIA officially documents HAGS on Pascal (GTX 10-series, Driver 451.48+) and later
                bool isNvidiaPascalOrLater = hasNvidia && (
                    primaryName.Contains("GTX 10", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("1050", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("1060", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("1070", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("1080", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("GT 1030", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("TITAN X", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("TITAN XP", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("QUADRO P", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("TESLA P", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("MX150", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("MX250", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("MX350", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("GTX 16", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("TITAN RTX", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("QUADRO RTX", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RTX A", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A100", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A10", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A40", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A6000", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A16", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("A2", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("H100", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("H200", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("B100", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("B200", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("T400", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("T600", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("T1000", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("L40", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("L4", StringComparison.OrdinalIgnoreCase));

                // AMD: RDNA1, RDNA2, RDNA3, RDNA3.5+ (Adrenalin 20.5.1+)
                bool isAmdRdnaOrLater = hasAmd && (
                    primaryName.Contains("RX 5300", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 5500", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 5600", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 5700", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 6", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 7", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 8", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("RX 9", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("660M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("760M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("880M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("890M", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("PRO W5", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("PRO W6", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("PRO W7", StringComparison.OrdinalIgnoreCase));

                // Intel: Arc (Alchemist / Battlemage) and Core Ultra integrated Xe-LPG (driver 31.0.101.4091+)
                bool isIntelArcOrLater = hasIntel && (
                    primaryName.Contains("Arc", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("Xe-LPG", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("Core Ultra", StringComparison.OrdinalIgnoreCase) ||
                    primaryName.Contains("Graphics A", StringComparison.OrdinalIgnoreCase));

                // Check OS-exposed HwSchMode directly if present
                bool osExposedHwSch = false;
                try
                {
                    using var hKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
                    if (hKey?.GetValue("HwSchMode") != null)
                    {
                        osExposedHwSch = true;
                    }
                }
                catch { }

                int osBuildNumber = 0;
                int.TryParse(info.WindowsBuild, out osBuildNumber);

                bool architectureSupported = isNvidiaPascalOrLater || isAmdRdnaOrLater || isIntelArcOrLater || osExposedHwSch;
                bool osSupported = osBuildNumber >= 19041;
                bool driverSupported = wddm >= 2.7 || osExposedHwSch;

                info.SupportsHags = osSupported && driverSupported && architectureSupported;

                if (info.SupportsHags)
                {
                    info.HagsDiagnosticReason = $"Supported on {info.Name} (WDDM {wddm:F1}, Windows Build {info.WindowsBuild}).";
                }
                else if (!osSupported)
                {
                    info.HagsDiagnosticReason = $"Windows Build {info.WindowsBuild} is unsupported. HAGS requires Windows 10 Version 2004 (Build 19041) or later.";
                }
                else if (!driverSupported)
                {
                    info.HagsDiagnosticReason = $"Current graphics driver reports WDDM {wddm:F1}; WDDM 2.7 or higher is required.";
                }
                else if (hasNvidia)
                {
                    info.HagsDiagnosticReason = $"{info.Name} precedes Pascal architecture (GTX 10-series); NVIDIA hardware scheduling requires Pascal or newer with Driver 451.48+.";
                }
                else if (hasAmd)
                {
                    info.HagsDiagnosticReason = $"{info.Name} precedes RDNA architecture (RX 5000+); AMD drivers require RDNA microarchitecture for HAGS.";
                }
                else if (hasIntel)
                {
                    info.HagsDiagnosticReason = $"{info.Name} lacks hardware scheduler microcode; requires Intel Arc or Xe-LPG architecture with modern drivers.";
                }
                else
                {
                    info.HagsDiagnosticReason = $"Graphics adapter ({info.Name}) does not report hardware-accelerated scheduling capability.";
                }



                _cachedHardware = info;

                return info;

            }

        }



        // ── 2. Adaptive Hardware/Vendor/WDDM/Power GPU Registry Scanner ─────

        public List<GpuRegistryItem> ScanAllGpuOptimizations(string profileName = "Normal", bool forceRescan = false)
        {
            var (envProfile, devCtx) = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance
                .CaptureNormalizedEnvironment(forceRefresh: forceRescan);
            var hw = DetectGpuHardware(forceRescan);
            var snapshots = LoadSnapshots();
            var items = new List<GpuRegistryItem>();

            int.TryParse(hw.WindowsBuild, out int build);
            if (build <= 0) build = devCtx.BuildNumber > 0 ? devCtx.BuildNumber : Environment.OSVersion.Version.Build;

            var primaryGpu = envProfile.Hardware.Gpus.FirstOrDefault(g => g.IsPrimary) ?? envProfile.Hardware.Gpus.FirstOrDefault();
            double vramGb = primaryGpu != null && primaryGpu.DedicatedVideoMemoryBytes.IsDetected
                ? primaryGpu.DedicatedVideoMemoryBytes.Value / (1024.0 * 1024.0 * 1024.0)
                : 0.0;
            bool isVm = envProfile.Hardware.DeviceClassification.IsDetected &&
                        envProfile.Hardware.DeviceClassification.Value == BiosOptimizer.Core.V4.Architecture.DeviceClassificationKind.VirtualMachine;
            bool onBattery = hw.IsOnBattery || !devCtx.IsOnAcPower;

            // 1. HAGS (WDDM 2.7+, Win10 2004+, supported GPU arch, >=6 GB VRAM, non-VM)
            {
                bool vramKnownAndInsufficient = primaryGpu != null && primaryGpu.DedicatedVideoMemoryBytes.IsDetected && vramGb < 6.0;
                bool hagsEligible = !isVm && hw.SupportsHags && !vramKnownAndInsufficient;
                string why = isVm
                    ? "Virtual machine display adapter manages scheduling externally (NO_CHANGE)."
                    : !hw.SupportsHags
                        ? hw.HagsDiagnosticReason
                        : vramKnownAndInsufficient
                            ? $"Dedicated VRAM {vramGb:F1} GB < 6.0 GB minimum required to avoid memory oversubscription (NO_CHANGE)."
                            : hw.HagsDiagnosticReason;

                items.Add(BuildDwordItem(
                    id: "gpu.universal.hags",
                    name: "Hardware-Accelerated GPU Scheduling (HAGS)",
                    displayName: "Hardware-Accelerated GPU Scheduling",
                    category: GpuRegistryCategory.Universal,
                    subCategory: "WDDM Scheduling",
                    regPath: @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                    valueName: "HwSchMode",
                    targetVal: 2,
                    targetDisplay: "2 (Enabled)",
                    risk: GpuOptimizationRisk.LowRisk,
                    requiresRestart: true,
                    hwReq: "Pascal / RDNA1 / Intel Arc+ with >= 6 GB VRAM",
                    drvReq: "WDDM 2.7+ on Windows 10 2004+",
                    eligible: hagsEligible,
                    whyApplicable: why,
                    whyRecommended: "Offloads frame scheduling queues from CPU thread dispatch to dedicated GPU scheduler.",
                    snapshots: snapshots));
            }

            // 2. Windowed Game Optimizations (VRR Optimize Enable on Win11 22H2+ / WDDM 3.0+)
            {
                bool vrrOk = !isVm && build >= 22621 && hw.WddmNumeric >= 3.0;
                items.Add(BuildDwordItem(
                    id: "gpu.universal.vrr_optimization",
                    name: "Optimizations for Windowed Games (Flip Model VRR)",
                    displayName: "Windowed Games Flip-Model VRR Optimization",
                    category: GpuRegistryCategory.Universal,
                    subCategory: "Presentation",
                    regPath: @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                    valueName: "VRROptimizeEnable",
                    targetVal: 1,
                    targetDisplay: "1 (Enabled)",
                    risk: GpuOptimizationRisk.LowRisk,
                    requiresRestart: true,
                    hwReq: "WDDM 3.0+ Display Pipeline",
                    drvReq: "Windows 11 Build 22621+",
                    eligible: vrrOk,
                    whyApplicable: vrrOk
                        ? $"Supported on Windows Build {build} (WDDM {hw.WddmNumeric:F1})."
                        : $"Requires Windows 11 22H2 (Build 22621+) and WDDM 3.0+ (detected Build {build}, WDDM {hw.WddmNumeric:F1}).",
                    whyRecommended: "Enables DXGI independent flip presentation for lower borderless-windowed latency.",
                    snapshots: snapshots));
            }

            // 3. Authoritative MMCSS Tasks\Games (exclusively owned by GpuRegistryValueEngine)
            {
                const string mmcssGamesPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
                bool mmcssKeyExists = KeyExists(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games");
                items.Add(BuildStringItem(
                    id: "gpu.mmcss.scheduling_category",
                    name: "MMCSS Games Scheduling Category",
                    displayName: "MMCSS Games Scheduling Category",
                    category: GpuRegistryCategory.Universal,
                    subCategory: "MMCSS",
                    regPath: mmcssGamesPath,
                    valueName: "Scheduling Category",
                    targetVal: "High",
                    targetDisplay: "High",
                    risk: GpuOptimizationRisk.LowRisk,
                    requiresRestart: false,
                    hwReq: "Any Windows Client GPU",
                    drvReq: "Multimedia Class Scheduler Service",
                    eligible: mmcssKeyExists,
                    whyApplicable: mmcssKeyExists ? "Multimedia SystemProfile Games task key present." : "MMCSS Games task registry key not found.",
                    whyRecommended: "Elevates active 3D game threads cleanly without starving background audio/input.",
                    snapshots: snapshots));

                items.Add(BuildStringItem(
                    id: "gpu.mmcss.sfio_priority",
                    name: "MMCSS Games Storage/IO Priority",
                    displayName: "MMCSS Games SFIO Priority",
                    category: GpuRegistryCategory.Universal,
                    subCategory: "MMCSS",
                    regPath: mmcssGamesPath,
                    valueName: "SFIO Priority",
                    targetVal: "High",
                    targetDisplay: "High",
                    risk: GpuOptimizationRisk.LowRisk,
                    requiresRestart: false,
                    hwReq: "Any Windows Client GPU",
                    drvReq: "Multimedia Class Scheduler Service",
                    eligible: mmcssKeyExists,
                    whyApplicable: mmcssKeyExists ? "Multimedia SystemProfile Games task key present." : "MMCSS Games task registry key not found.",
                    whyRecommended: "Prioritizes asset streaming I/O during active gameplay/rendering.",
                    snapshots: snapshots));
            }

            // 4. NVIDIA Vendor-Specific Adaptive Entries
            // PowerMizerEnable is permanently excluded via HardProtectRegistry because forcing static
            // PowerMizer clocks disrupts NVIDIA boost/thermal headroom and creative GPU scaling.
            if (hw.VendorType == GpuVendorType.Nvidia && !isVm)
            {
                items.Add(BuildDwordItem(
                    id: "gpu.nvidia.powermizer_enable",
                    name: "NVIDIA PowerMizer AC Performance Mode",
                    displayName: "NVIDIA PowerMizer Performance Policy",
                    category: GpuRegistryCategory.NvidiaSpecific,
                    subCategory: "Power Management",
                    regPath: $@"HKLM\{hw.AdapterRegistryKeyPath}",
                    valueName: "PowerMizerEnable",
                    targetVal: 1,
                    targetDisplay: "1 (AC Performance)",
                    risk: GpuOptimizationRisk.Unsupported,
                    requiresRestart: true,
                    hwReq: "NVIDIA Discrete GPU + AC Power",
                    drvReq: "NVIDIA Display Driver",
                    eligible: false,
                    whyApplicable: "[PROTECTED REGRESSIVE TARGET] Overriding NVIDIA PowerMizer clocks disrupts thermal/boost headroom and desktop/creative GPU power scaling.",
                    whyRecommended: "Excluded by SafetyKernel / HardProtectRegistry to preserve NVIDIA dynamic boost scaling.",
                    snapshots: snapshots));
            }

            // 5. AMD Vendor-Specific Adaptive Entries (ULPS only on multi-GPU / Hybrid on AC)
            if (hw.VendorType == GpuVendorType.Amd && !isVm)
            {
                bool ulpsEligible = !onBattery && (hw.IsHybridGraphics || hw.GpuCount > 1) && KeyExists(hw.AdapterRegistryKeyPath);
                items.Add(BuildDwordItem(
                    id: "gpu.amd.enable_ulps",
                    name: "Disable AMD Ultra Low Power State (Multi-GPU/Hybrid AC)",
                    displayName: "AMD ULPS Sleep Suppression (Hybrid/Multi-GPU AC)",
                    category: GpuRegistryCategory.AmdSpecific,
                    subCategory: "Multi-GPU Power",
                    regPath: $@"HKLM\{hw.AdapterRegistryKeyPath}",
                    valueName: "EnableUlps",
                    targetVal: 0,
                    targetDisplay: "0 (Disabled on AC)",
                    risk: GpuOptimizationRisk.MediumRisk,
                    requiresRestart: true,
                    hwReq: "AMD Hybrid/Multi-GPU on AC Power",
                    drvReq: "AMD Adrenalin Driver",
                    eligible: ulpsEligible,
                    whyApplicable: onBattery
                        ? "Suppressed on DC battery to preserve AMD GPU low-power states (NO_CHANGE)."
                        : (ulpsEligible ? "AMD Hybrid/Multi-GPU configuration on AC eligible to avoid dGPU wake stalls." : "Single-GPU desktop configuration does not require ULPS override (NO_CHANGE)."),
                    whyRecommended: "Eliminates secondary Radeon sleep-wake micro-stutters on hybrid laptops/desktops while plugged in.",
                    snapshots: snapshots));
            }

            // 6. Diagnostic TDR Delay (Read-Only informational; never auto-mutates gaming hosts)
            {
                object? tdrCur = ReadRegistryValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "TdrDelay");
                items.Add(new GpuRegistryItem
                {
                    Id = "gpu.diagnostic.tdr_delay",
                    Name = "GPU Timeout Detection & Recovery (TdrDelay)",
                    DisplayName = "GPU Timeout Detection & Recovery (TDR) Threshold",
                    Category = GpuRegistryCategory.Diagnostic,
                    SubCategory = "Reliability Telemetry",
                    RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                    ValueName = "TdrDelay",
                    ValueType = RegistryValueKind.DWord,
                    Description = "Windows GraphicsDrivers watchdog timeout before resetting an unresponsive GPU queue (Default: 2s).",
                    Risk = GpuOptimizationRisk.DiagnosticOnly,
                    RequiresRestart = true,
                    HardwareRequirement = "Any WDDM Display Adapter",
                    DriverRequirement = "WDDM 2.0+",
                    CurrentValueRaw = tdrCur,
                    CurrentValueDisplay = tdrCur != null ? $"{tdrCur}s" : "2s (Windows Default)",
                    TargetValueRaw = 2,
                    TargetValueDisplay = "2s (Diagnostic Read-Only)",
                    Status = RegistryValueStatus.AlreadyConfigured,
                    WhyApplicable = "Diagnostic telemetry only; preserved untouched unless explicitly adjusted for compute rendering.",
                    WhyRecommended = "Microsoft recommends keeping default 2s TDR for desktop/gaming stability.",
                    VerificationStatus = "VERIFIED"
                });
            }

            return items;
        }

        private static bool KeyExists(string hklmSubKey)
        {
            if (RegistryReadHookForTests != null) return true;
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(hklmSubKey, false);
                return k != null;
            }
            catch { return false; }
        }

        private GpuRegistryItem BuildDwordItem(
            string id,
            string name,
            string displayName,
            GpuRegistryCategory category,
            string subCategory,
            string regPath,
            string valueName,
            int targetVal,
            string targetDisplay,
            GpuOptimizationRisk risk,
            bool requiresRestart,
            string hwReq,
            string drvReq,
            bool eligible,
            string whyApplicable,
            string whyRecommended,
            Dictionary<string, GpuRegistrySnapshot> snapshots)
        {
            if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(
                $@"{regPath}\{valueName}",
                targetVal.ToString(),
                out string hardReason))
            {
                eligible = false;
                risk = GpuOptimizationRisk.Unsupported;
                whyApplicable = hardReason;
            }

            string subKey = regPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);
            bool readOk = TryReadRegistryValueDetailed(Registry.LocalMachine, subKey, valueName, out object? raw, out bool accessDenied, out string? readErr);
            int? curInt = readOk && raw != null && int.TryParse(raw.ToString(), out int parsed) ? parsed : null;
            bool already = curInt.HasValue && curInt.Value == targetVal;

            return new GpuRegistryItem
            {
                Id = id,
                Name = name,
                DisplayName = displayName,
                Category = category,
                SubCategory = subCategory,
                RegistryPath = regPath,
                ValueName = valueName,
                ValueType = RegistryValueKind.DWord,
                Risk = risk,
                RequiresRestart = requiresRestart,
                RequiresAdmin = true,
                AccessDenied = accessDenied,
                ReadError = readErr,
                HardwareRequirement = hwReq,
                DriverRequirement = drvReq,
                CurrentValueRaw = raw,
                CurrentValueDisplay = accessDenied
                    ? "Access Denied (Admin Required)"
                    : (curInt.HasValue ? curInt.Value.ToString() : "Not Configured"),
                TargetValueRaw = targetVal,
                TargetValueDisplay = targetDisplay,
                HasBackup = snapshots.ContainsKey(id),
                Status = accessDenied
                    ? RegistryValueStatus.NotApplicable
                    : (!eligible ? RegistryValueStatus.NotApplicable
                        : already ? RegistryValueStatus.AlreadyConfigured
                        : RegistryValueStatus.Recommended),
                WhyApplicable = accessDenied
                    ? $"Registry key access denied ({readErr}). Administrator privileges are required."
                    : whyApplicable,
                WhyRecommended = whyRecommended,
                VerificationStatus = accessDenied ? "ACCESS_DENIED" : (already ? "VERIFIED" : "UNVERIFIED")
            };
        }

        private GpuRegistryItem BuildStringItem(
            string id,
            string name,
            string displayName,
            GpuRegistryCategory category,
            string subCategory,
            string regPath,
            string valueName,
            string targetVal,
            string targetDisplay,
            GpuOptimizationRisk risk,
            bool requiresRestart,
            string hwReq,
            string drvReq,
            bool eligible,
            string whyApplicable,
            string whyRecommended,
            Dictionary<string, GpuRegistrySnapshot> snapshots)
        {
            if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(
                $@"{regPath}\{valueName}",
                targetVal,
                out string hardReason))
            {
                eligible = false;
                risk = GpuOptimizationRisk.Unsupported;
                whyApplicable = hardReason;
            }

            string subKey = regPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);
            bool readOk = TryReadRegistryValueDetailed(Registry.LocalMachine, subKey, valueName, out object? raw, out bool accessDenied, out string? readErr);
            string curStr = readOk ? (raw?.ToString() ?? string.Empty) : string.Empty;
            bool already = readOk && string.Equals(curStr.Trim(), targetVal, StringComparison.OrdinalIgnoreCase);

            return new GpuRegistryItem
            {
                Id = id,
                Name = name,
                DisplayName = displayName,
                Category = category,
                SubCategory = subCategory,
                RegistryPath = regPath,
                ValueName = valueName,
                ValueType = RegistryValueKind.String,
                Risk = risk,
                RequiresRestart = requiresRestart,
                RequiresAdmin = true,
                AccessDenied = accessDenied,
                ReadError = readErr,
                HardwareRequirement = hwReq,
                DriverRequirement = drvReq,
                CurrentValueRaw = raw,
                CurrentValueDisplay = accessDenied
                    ? "Access Denied (Admin Required)"
                    : (string.IsNullOrWhiteSpace(curStr) ? "Not Configured" : curStr),
                TargetValueRaw = targetVal,
                TargetValueDisplay = targetDisplay,
                HasBackup = snapshots.ContainsKey(id),
                Status = accessDenied
                    ? RegistryValueStatus.NotApplicable
                    : (!eligible ? RegistryValueStatus.NotApplicable
                        : already ? RegistryValueStatus.AlreadyConfigured
                        : RegistryValueStatus.Recommended),
                WhyApplicable = accessDenied
                    ? $"Registry key access denied ({readErr}). Administrator privileges are required."
                    : whyApplicable,
                WhyRecommended = whyRecommended,
                VerificationStatus = accessDenied ? "ACCESS_DENIED" : (already ? "VERIFIED" : "UNVERIFIED")
            };
        }

        public GpuRegistryItem? FindOptimization(string idOrAlias, string profile = "Normal")
        {
            if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
            string canonical = idOrAlias.Trim().ToLowerInvariant() switch
            {
                "hags" or "gpu.hags" => "gpu.universal.hags",
                "vrr" => "gpu.universal.vrr_optimization",
                "powermizer" or "gpu.nvidia.powermizer" => "gpu.nvidia.powermizer_enable",
                "ulps" or "gpu.amd.ulps" => "gpu.amd.enable_ulps",
                "tdr" or "tdrdelay" => "gpu.diagnostic.tdr_delay",
                "mmcss" => "gpu.mmcss.scheduling_category",
                _ => idOrAlias.Trim()
            };
            var items = ScanAllGpuOptimizations(profile, forceRescan: true);
            return items.FirstOrDefault(i => i.Id.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                ?? items.FirstOrDefault(i => i.Id.Equals(idOrAlias, StringComparison.OrdinalIgnoreCase));
        }

        public (bool Success, string Message) ApplyOptimization(GpuRegistryItem item)
            => ApplyOptimizationCore(item, acquireLock: true);

        public static readonly string[] AuthoritativeMmcssGamesItemIds = { "gpu.mmcss.scheduling_category", "gpu.mmcss.sfio_priority" };

        public (bool Success, string Message) ApplyAuthoritativeMmcssGames(bool acquireLock = true)
        {
            var items = ScanAllGpuOptimizations("Normal", forceRescan: true);
            var messages = new List<string>();
            bool allOk = true;
            foreach (string id in AuthoritativeMmcssGamesItemIds)
            {
                var item = items.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (item == null) { allOk = false; messages.Add($"{id}: not found"); continue; }
                var (ok, msg) = ApplyOptimizationCore(item, acquireLock);
                allOk &= ok;
                messages.Add($"{id}: {msg}");
            }
            return (allOk, string.Join(" | ", messages));
        }

        public (bool Success, string Message) RestoreAuthoritativeMmcssGames()
        {
            var messages = new List<string>();
            bool allOk = true;
            foreach (string id in AuthoritativeMmcssGamesItemIds)
            {
                var (ok, msg) = RestoreById(id);
                allOk &= ok;
                messages.Add($"{id}: {msg}");
            }
            return (allOk, string.Join(" | ", messages));
        }

        public (bool Success, string Message) RestoreById(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return (false, "Item ID is required.");
            var snapshots = LoadSnapshots();
            if (!snapshots.TryGetValue(id, out var snap))
                return (false, "No previous backup state found for this item.");
            Enum.TryParse<RegistryValueKind>(snap.ValueTypeString, true, out var kind);
            var item = new GpuRegistryItem
            {
                Id = snap.ItemId,
                Name = snap.ItemId,
                DisplayName = snap.ItemId,
                RegistryPath = snap.RegistryPath,
                ValueName = snap.ValueName,
                ValueType = kind == 0 ? RegistryValueKind.DWord : kind
            };
            return RestoreOptimization(item);
        }

        internal (bool Success, string Message) ApplyOptimizationCore(GpuRegistryItem item, bool acquireLock)
        {
            if (item == null) return (false, "Item is null.");
            if (item.Risk == GpuOptimizationRisk.DiagnosticOnly || item.Category == GpuRegistryCategory.Diagnostic)
                return (false, "Diagnostic GPU entry is read-only and cannot be modified (NO_CHANGE).");
            if (item.AccessDenied)
                return (false, string.IsNullOrWhiteSpace(item.ReadError)
                    ? $"Access denied reading {item.RegistryPath}\\{item.ValueName} (REQUIRES_ADMIN)."
                    : $"Access denied reading {item.RegistryPath}\\{item.ValueName}: {item.ReadError}");
            if (!item.IsApplicable)
                return (false, string.IsNullOrWhiteSpace(item.WhyApplicable) ? "Optimization not applicable on current hardware." : item.WhyApplicable);

            string fullTargetPath = $@"{item.RegistryPath}\{item.ValueName}";
            string canTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
                "SetRegistryValue", fullTargetPath);

            if (BiosOptimizer.Core.V4.Safety.SafetyKernel.Instance.IsProtected("SetRegistryValue", fullTargetPath, item.DisplayName))
            {
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "PROTECTED";
                return (false, $"SafetyKernel blocked modification of protected target '{fullTargetPath}'.");
            }

            var (defenderBlocked, defenderReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
            if (defenderBlocked)
            {
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "PROTECTED";
                return (false, string.IsNullOrWhiteSpace(defenderReason) ? $"Target '{canTarget}' is protected by security policy." : defenderReason);
            }

            if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, item.TargetValueRaw?.ToString() ?? "", out string rej))
            {
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "PROTECTED";
                return (false, rej);
            }

            if (!BiosOptimizer.Core.V4.Architecture.GlobalSystemSettingRegistry.Instance.ValidateExecution(
                "GpuRegistryValues",
                canTarget,
                item.TargetValueRaw?.ToString() ?? item.TargetValueDisplay,
                out string registryOwnershipRejection))
            {
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "PROTECTED";
                return (false, registryOwnershipRejection);
            }

            if (RegistryWriteHookForTests == null &&
                !item.RegistryPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
            {
                var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
                if (!probe.IsElevated() && !probe.IsRunningAsSystem())
                {
                    item.Status = RegistryValueStatus.Failed;
                    item.VerificationStatus = "REQUIRES_ADMIN";
                    return (false, $"Administrator privileges are required to modify {fullTargetPath} (REQUIRES_ADMIN).");
                }
            }

            var (envProf, envCtx) = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
            var sel = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.SelectAdaptiveValue(
                envProf,
                envCtx,
                new BiosOptimizer.Core.V4.Architecture.AdaptiveCandidateInput
                {
                    Engine = BiosOptimizer.Core.V4.Architecture.AdaptiveScanEngineKind.GpuValues,
                    CandidateId = item.Id,
                    DisplayName = item.DisplayName,
                    ActionType = "SetRegistryValue",
                    RawTarget = fullTargetPath,
                    CurrentValue = item.CurrentValueRaw?.ToString() ?? item.CurrentValueDisplay,
                    ProposedValue = item.TargetValueRaw?.ToString() ?? item.TargetValueDisplay,
                    RequiresAdmin = item.RequiresAdmin
                },
                canTarget);
            if (!sel.IsValidForExecution)
                return (false, sel.Rationale);

            string effectiveTarget = sel.SelectedValue;
            BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.TargetExecutionLease? lease = null;
            if (acquireLock)
            {
                lease = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(5));
                if (lease == null)
                    return (false, $"Concurrent lock busy for '{canTarget}'.");
            }

            try
            {
                string subKey = item.RegistryPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);
                bool readBeforeOk = TryReadRegistryValueDetailed(Registry.LocalMachine, subKey, item.ValueName, out object? curRaw, out bool readBeforeDenied, out string? readBeforeErr);
                if (!readBeforeOk && readBeforeDenied)
                {
                    item.AccessDenied = true;
                    item.ReadError = readBeforeErr;
                    item.Status = RegistryValueStatus.Failed;
                    item.VerificationStatus = "ACCESS_DENIED";
                    return (false, $"Access denied reading {fullTargetPath}: {readBeforeErr}");
                }

                string curStr = curRaw?.ToString() ?? string.Empty;
                if (string.Equals(curStr.Trim(), effectiveTarget.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    item.Status = RegistryValueStatus.AlreadyConfigured;
                    item.VerificationStatus = "VERIFIED";
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                        canTarget, item.Id, "GpuRegistryValues", "GpuRegistryValues", curStr, effectiveTarget, "SetRegistryValue");
                    return (true, $"Already in optimal state ({curStr}, NO_CHANGE).");
                }

                var snapshots = LoadSnapshots();
                if (!snapshots.ContainsKey(item.Id))
                {
                    snapshots[item.Id] = new GpuRegistrySnapshot
                    {
                        ItemId = item.Id,
                        RegistryPath = item.RegistryPath,
                        ValueName = item.ValueName,
                        PreviousValueRaw = curRaw,
                        ValueTypeString = item.ValueType.ToString(),
                        PreviousExisted = curRaw != null,
                        Timestamp = DateTime.UtcNow
                    };
                    if (!SaveSnapshots(snapshots, out string snapErr))
                    {
                        item.HasBackup = false;
                        item.Status = RegistryValueStatus.Failed;
                        item.VerificationStatus = "BACKUP_FAILED";
                        return (false, $"Pre-optimization backup snapshot failed for {item.DisplayName}: {snapErr}");
                    }
                }

                if (RegistryWriteHookForTests != null)
                {
                    object hookVal = item.ValueType == RegistryValueKind.DWord && int.TryParse(effectiveTarget, out int dw)
                        ? dw
                        : effectiveTarget;
                    RegistryWriteHookForTests(subKey, item.ValueName, hookVal, item.ValueType);
                }
                else
                {
                    using var key = Registry.LocalMachine.CreateSubKey(subKey, true);
                    if (key == null) return (false, $"Unable to open HKLM\\{subKey} for write.");
                    if (item.ValueType == RegistryValueKind.DWord && int.TryParse(effectiveTarget, out int dw))
                        key.SetValue(item.ValueName, dw, RegistryValueKind.DWord);
                    else
                        key.SetValue(item.ValueName, effectiveTarget, item.ValueType);
                    key.Flush();
                }

                // Readback verification runs on all real writes AND whenever a test provides RegistryReadHookForTests alongside RegistryWriteHookForTests
                if (RegistryWriteHookForTests == null || RegistryReadHookForTests != null)
                {
                    bool readAfterOk = TryReadRegistryValueDetailed(Registry.LocalMachine, subKey, item.ValueName, out object? after, out bool readAfterDenied, out string? readAfterErr);
                    if (!readAfterOk && readAfterDenied)
                    {
                        item.Status = RegistryValueStatus.Failed;
                        item.VerificationStatus = "VERIFICATION_FAILED";
                        return (false, $"Readback access denied for {item.ValueName}: {readAfterErr}");
                    }
                    if (after == null || !string.Equals(after.ToString()?.Trim(), effectiveTarget.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        item.Status = RegistryValueStatus.Failed;
                        item.VerificationStatus = "VERIFICATION_FAILED";
                        return (false, $"Readback mismatch for {item.ValueName}: got '{after ?? "null"}', expected '{effectiveTarget}'.");
                    }
                }

                item.HasBackup = true;
                item.CurrentValueRaw = effectiveTarget;
                item.CurrentValueDisplay = effectiveTarget;
                item.Status = item.RequiresRestart ? RegistryValueStatus.RequiresRestart : RegistryValueStatus.AlreadyConfigured;
                item.VerificationStatus = "VERIFIED";
                BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordApplied(
                    canTarget, item.Id, "GpuRegistryValues", "GpuRegistryValues", curStr, effectiveTarget, verified: true, rollbackAvailable: true, transactionId: "GPU-" + item.Id, operation: "SetRegistryValue");

                try
                {
                    BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(
                        BiosOptimizer.Core.V4.Architecture.AdaptiveScanEngineKind.GpuValues,
                        new[]
                        {
                            new BiosOptimizer.Core.V4.Architecture.AdaptiveCandidateInput
                            {
                                Engine = BiosOptimizer.Core.V4.Architecture.AdaptiveScanEngineKind.GpuValues,
                                CandidateId = item.Id,
                                DisplayName = item.DisplayName,
                                ActionType = "SetRegistryValue",
                                RawTarget = fullTargetPath,
                                CurrentValue = effectiveTarget,
                                ProposedValue = effectiveTarget,
                                RequiresAdmin = item.RequiresAdmin,
                                HardwareOsCompatible = true,
                                Applicable = true
                            }
                        });
                }
                catch { }

                return (true, $"Applied and verified {item.DisplayName} ({effectiveTarget}).");
            }
            catch (UnauthorizedAccessException uaEx)
            {
                item.AccessDenied = true;
                item.ReadError = uaEx.Message;
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "ACCESS_DENIED";
                return (false, $"Access denied applying {item.DisplayName} (REQUIRES_ADMIN): {uaEx.Message}");
            }
            catch (System.Security.SecurityException secEx)
            {
                item.AccessDenied = true;
                item.ReadError = secEx.Message;
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "ACCESS_DENIED";
                return (false, $"Security policy blocked {item.DisplayName} (REQUIRES_ADMIN): {secEx.Message}");
            }
            catch (Exception ex)
            {
                item.Status = RegistryValueStatus.Failed;
                item.VerificationStatus = "FAILED";
                return (false, ex.Message);
            }
            finally
            {
                lease?.Dispose();
            }
        }

        public (bool Success, string Message) RestoreOptimization(GpuRegistryItem item)

        {

            if (item == null) return (false, "Item is null.");



            try

            {

                var snapshots = LoadSnapshots();

                if (!snapshots.TryGetValue(item.Id, out var snap))

                {

                    return (false, "No previous backup state found for this item.");

                }



                bool isHkcuTarget = item.RegistryPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase);
                string subKey = isHkcuTarget
                    ? item.RegistryPath.Substring(5)
                    : item.RegistryPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);

                RegistryKey hiveRoot = Registry.LocalMachine;
                string effectiveSubKey = subKey;
                if (isHkcuTarget)
                {
                    var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
                    if (probe.IsRunningAsSystem())
                    {
                        string? sid = probe.ResolveActiveUserSid(out string sidErr);
                        if (string.IsNullOrWhiteSpace(sid))
                            return (false, $"Cannot restore HKCU GPU setting from Session 0: {(string.IsNullOrWhiteSpace(sidErr) ? "no active user SID" : sidErr)}");
                        hiveRoot = Registry.Users;
                        effectiveSubKey = $@"{sid}\{subKey}";
                    }
                    else
                    {
                        hiveRoot = Registry.CurrentUser;
                    }
                }

                string lockTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
                    "SetRegistryValue", $@"{item.RegistryPath}\{item.ValueName}");
                using var targetLease = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(lockTarget, TimeSpan.FromSeconds(5));
                if (targetLease == null)
                {
                    return (false, $"Execution lock timeout for rollback target '{lockTarget}'.");
                }

                if (item.Id == "gpu.universal.per_app_discrete_gpu" && RegistryWriteHookForTests == null)
                {
                    using var prefKey = hiveRoot.OpenSubKey(effectiveSubKey, true);
                    if (prefKey == null) return (false, $"Unable to open registry subkey: {subKey}");
                    string prevJson = snap.PreviousValueRaw is JsonElement je ? (je.GetString() ?? "{}") : snap.PreviousValueRaw?.ToString() ?? "{}";
                    var prevMap = JsonSerializer.Deserialize<Dictionary<string, string?>>(prevJson) ?? new Dictionary<string, string?>();
                    foreach (var kv in prevMap)
                    {
                        if (kv.Value == null)
                            prefKey.DeleteValue(kv.Key, false);
                        else
                            prefKey.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                    }
                    prefKey.Flush();
                    item.Status = RegistryValueStatus.Recommended;
                    item.VerificationStatus = "ROLLED BACK";
                    return (true, $"Successfully rolled back {item.DisplayName} to original preferences.");
                }

                if (RegistryWriteHookForTests != null)
                {
                    if (snap.PreviousExisted && snap.PreviousValueRaw != null)
                    {
                        if (item.ValueType == RegistryValueKind.DWord)
                        {
                            int val = snap.PreviousValueRaw is JsonElement je && je.ValueKind == JsonValueKind.Number
                                ? (je.TryGetInt32(out int ji) ? ji : (je.TryGetUInt32(out uint ju) ? unchecked((int)ju) : Convert.ToInt32(je.ToString())))
                                : (snap.PreviousValueRaw is int i ? i : (snap.PreviousValueRaw is uint u ? (int)u : Convert.ToInt32(snap.PreviousValueRaw.ToString())));
                            RegistryWriteHookForTests(subKey, item.ValueName, val, RegistryValueKind.DWord);
                        }
                        else
                        {
                            string strVal = snap.PreviousValueRaw is JsonElement je ? (je.GetString() ?? je.ToString()) : snap.PreviousValueRaw.ToString() ?? "";
                            RegistryWriteHookForTests(subKey, item.ValueName, strVal, RegistryValueKind.String);
                        }
                    }
                    else
                    {
                        RegistryWriteHookForTests(subKey, item.ValueName, null, item.ValueType);
                    }
                }
                else
                {
                    using (var key = hiveRoot.OpenSubKey(effectiveSubKey, true))

                {

                    if (key == null) return (false, $"Unable to open registry subkey: {subKey}");



                    if (snap.PreviousExisted && snap.PreviousValueRaw != null)

                    {

                        if (item.ValueType == RegistryValueKind.DWord)

                        {

                            int val = 0;

                            if (snap.PreviousValueRaw is JsonElement je && (je.ValueKind == JsonValueKind.Number))

                            {

                                val = je.TryGetInt32(out int ji) ? ji : (je.TryGetUInt32(out uint ju) ? unchecked((int)ju) : Convert.ToInt32(je.ToString()));

                            }

                            else if (snap.PreviousValueRaw is int i)

                            {

                                val = i;

                            }

                            else if (snap.PreviousValueRaw is uint u)

                            {

                                val = (int)u;

                            }

                            else

                            {

                                val = Convert.ToInt32(snap.PreviousValueRaw.ToString());

                            }

                            key.SetValue(item.ValueName, val, RegistryValueKind.DWord);
                            if (item.ValueName.Equals("VRROptimization", StringComparison.OrdinalIgnoreCase))
                                key.SetValue("VRROptimizeEnable", val, RegistryValueKind.DWord);

                        }

                        else

                        {

                            string strVal = snap.PreviousValueRaw is JsonElement je ? (je.GetString() ?? je.ToString()) : snap.PreviousValueRaw.ToString() ?? "";

                            key.SetValue(item.ValueName, strVal, RegistryValueKind.String);

                        }

                    }

                    else

                    {

                        key.DeleteValue(item.ValueName, false);
                        if (item.ValueName.Equals("VRROptimization", StringComparison.OrdinalIgnoreCase))
                            key.DeleteValue("VRROptimizeEnable", false);

                    }

                    key.Flush();

                }
                }

                object? cur = ReadRegistryValue(hiveRoot, effectiveSubKey, item.ValueName);

                bool restoredMatches;

                if (!snap.PreviousExisted || snap.PreviousValueRaw == null)

                {

                    restoredMatches = cur == null;

                }

                else if (item.ValueType == RegistryValueKind.DWord)

                {

                    int expectedInt = snap.PreviousValueRaw is JsonElement je && je.ValueKind == JsonValueKind.Number

                        ? (je.TryGetInt32(out int ji) ? ji : (je.TryGetUInt32(out uint ju) ? unchecked((int)ju) : Convert.ToInt32(je.ToString())))

                        : snap.PreviousValueRaw is uint u ? (int)u : Convert.ToInt32(snap.PreviousValueRaw.ToString());

                    int actualInt = cur is int ci ? ci : (cur is uint cu ? (int)cu : -1);

                    restoredMatches = cur != null && actualInt == expectedInt;

                }

                else

                {

                    string expectedStr = snap.PreviousValueRaw is JsonElement je

                        ? (je.GetString() ?? je.ToString())

                        : snap.PreviousValueRaw.ToString() ?? "";

                    restoredMatches = string.Equals(cur?.ToString(), expectedStr, StringComparison.OrdinalIgnoreCase);

                }



                if (!restoredMatches)

                {

                    item.VerificationStatus = "FAILED";

                    return (false, $"Restore verification failed for {item.DisplayName}: read back '{cur ?? "Not Set"}' instead of expected baseline.");

                }



                snapshots.Remove(item.Id);

                if (!SaveSnapshots(snapshots, out string restoreSnapErr))
                {
                    item.VerificationStatus = "FAILED";
                    return (false, $"Restored value, but updating snapshot store failed: {restoreSnapErr}");
                }

                item.CurrentValueRaw = cur;

                item.CurrentValueDisplay = cur != null ? cur.ToString()! : "Not Set";

                item.Status = RegistryValueStatus.Recommended;

                item.VerificationStatus = "RESTORED";

                item.HasBackup = false;

                try
                {
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordRollback(
                        lockTarget,
                        item.CurrentValueDisplay);
                }
                catch { }

                if (item.Id == "gpu.nvidia.telemetry")
                {
                    try
                    {
                        BackupManager.Instance.RestoreByOwner("AntiGravity.GpuRegistry.gpu.nvidia.telemetry.optin");
                    }
                    catch { }
                    try
                    {
                        var psi = new ProcessStartInfo("sc.exe", "start NvTelemetryContainer")
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false
                        };
                        using var p = Process.Start(psi);
                        p?.WaitForExit(3000);
                    }
                    catch { }
                }

                return (true, $"Successfully restored previous state for {item.DisplayName}.");

            }

            catch (Exception ex)

            {

                return (false, $"Restore failed: {ex.Message}");

            }

        }



        public (bool Success, string Message) ResetToDefault(GpuRegistryItem item)

        {

            if (item == null) return (false, "Item is null.");



            try

            {

                string subKey = item.RegistryPath.Replace(@"HKLM\", "");

                using (var key = Registry.LocalMachine.OpenSubKey(subKey, true))

                {

                    if (key != null)

                    {

                        try { key.DeleteValue(item.ValueName, false); } catch { }

                        key.Flush();

                    }

                }



                object? cur = ReadRegistryValue(Registry.LocalMachine, subKey, item.ValueName);

                item.CurrentValueRaw = cur;

                item.CurrentValueDisplay = "Windows Default";

                item.Status = RegistryValueStatus.Recommended;

                item.VerificationStatus = "RESET";



                return (true, $"Successfully reset {item.DisplayName} to Windows Default.");

            }

            catch (Exception ex)

            {

                return (false, $"Reset failed: {ex.Message}");

            }

        }



        // ── Unified Parity Pipeline (Plan + Batch Execution) ────────────────

        private static EligibilityState MapGpuItemEligibility(GpuRegistryItem item, bool isElevated)
        {
            if (item.AccessDenied)
                return EligibilityState.REQUIRES_ADMIN;

            if (item.Risk == GpuOptimizationRisk.DiagnosticOnly || item.Category == GpuRegistryCategory.Diagnostic)
                return EligibilityState.READ_ONLY_AUDIT;

            if (!item.IsApplicable)
            {
                string why = item.WhyApplicable ?? string.Empty;
                if (why.Contains("PROTECTED REGRESSIVE", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("PROTECTED_BY_POLICY", StringComparison.OrdinalIgnoreCase))
                    return EligibilityState.PROTECTED_BY_POLICY;
                if (why.Contains("driver", StringComparison.OrdinalIgnoreCase) && why.Contains("require", StringComparison.OrdinalIgnoreCase))
                    return EligibilityState.DRIVER_REQUIREMENT_NOT_MET;
                if (why.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("RDNA", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("WDDM", StringComparison.OrdinalIgnoreCase) ||
                    why.Contains("hardware", StringComparison.OrdinalIgnoreCase))
                    return EligibilityState.UNSUPPORTED_HARDWARE;
                return EligibilityState.NOT_APPLICABLE;
            }

            if (item.Status == RegistryValueStatus.AlreadyConfigured || item.Status == RegistryValueStatus.RequiresRestart)
                return EligibilityState.ALREADY_OPTIMIZED;

            if (!isElevated && RegistryWriteHookForTests == null && !item.RegistryPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
                return EligibilityState.REQUIRES_ADMIN;

            return EligibilityState.ELIGIBLE;
        }

        private static string MapGpuRiskLevel(GpuOptimizationRisk risk) => risk switch
        {
            GpuOptimizationRisk.Safe => "Safe",
            GpuOptimizationRisk.LowRisk => "Low",
            GpuOptimizationRisk.MediumRisk => "Medium",
            GpuOptimizationRisk.HighRisk => "High",
            GpuOptimizationRisk.DiagnosticOnly => "Safe",
            GpuOptimizationRisk.Experimental => "High",
            _ => "Low"
        };

        private static string MapGpuCategoryLabel(GpuRegistryCategory category) => category switch
        {
            GpuRegistryCategory.Universal => "Universal GPU",
            GpuRegistryCategory.NvidiaSpecific => "NVIDIA GPU",
            GpuRegistryCategory.AmdSpecific => "AMD GPU",
            GpuRegistryCategory.Diagnostic => "Diagnostic Telemetry",
            _ => "GPU Registry"
        };

        public UniversalOptimizationPlanDto EvaluateGpuOptimizationPlan(string profile = "Normal", bool forceRescan = true)
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "GpuRegistryValues",
                ModuleTitle = "GPU Registry Values"
            };

            try
            {
                var hw = DetectGpuHardware(forceRescan);
                var gpuItems = ScanAllGpuOptimizations(profile, forceRescan);
                bool isElevated = RegistryWriteHookForTests != null ||
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated() ||
                                  BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem();
                var (envProf, envCtx) = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: false);

                plan.HardwareSummary = $"{hw.Name} ({hw.VendorName} · {hw.WddmVersion} · Driver {hw.DriverVersion})";

                foreach (var item in gpuItems)
                {
                    var st = MapGpuItemEligibility(item, isElevated);
                    string targetPath = $@"{item.RegistryPath}\{item.ValueName}";
                    string reason = st switch
                    {
                        EligibilityState.ALREADY_OPTIMIZED => string.IsNullOrWhiteSpace(item.CurrentValueDisplay) ? "Already in optimal state" : $"Verified optimal ({item.CurrentValueDisplay})",
                        EligibilityState.READ_ONLY_AUDIT => string.IsNullOrWhiteSpace(item.WhyApplicable) ? "Read-only diagnostic GPU telemetry" : item.WhyApplicable,
                        EligibilityState.REQUIRES_ADMIN => string.IsNullOrWhiteSpace(item.WhyApplicable) ? "Administrator privileges required for HKLM GPU registry modification" : item.WhyApplicable,
                        EligibilityState.ELIGIBLE => string.IsNullOrWhiteSpace(item.WhyRecommended) ? item.WhyApplicable : item.WhyRecommended,
                        _ => string.IsNullOrWhiteSpace(item.WhyApplicable) ? "Not applicable to current GPU/OS configuration" : item.WhyApplicable
                    };

                    if (st == EligibilityState.ELIGIBLE)
                    {
                        string canTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", targetPath);
                        string desiredRaw = item.TargetValueRaw?.ToString() ?? item.TargetValueDisplay;
                        var (defenderBlocked, defenderReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);

                        if (BiosOptimizer.Core.V4.Safety.SafetyKernel.Instance.IsProtected("SetRegistryValue", targetPath, item.DisplayName))
                        {
                            st = EligibilityState.PROTECTED_BY_POLICY;
                            reason = $"SafetyKernel blocked modification of protected target '{targetPath}'.";
                        }
                        else if (defenderBlocked)
                        {
                            st = EligibilityState.PROTECTED_BY_POLICY;
                            reason = string.IsNullOrWhiteSpace(defenderReason) ? "Blocked by Defender security policy." : defenderReason;
                        }
                        else if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, desiredRaw, out string hardRej))
                        {
                            st = EligibilityState.PROTECTED_BY_POLICY;
                            reason = hardRej;
                        }
                        else if (!BiosOptimizer.Core.V4.Architecture.GlobalSystemSettingRegistry.Instance.ValidateExecution("GpuRegistryValues", canTarget, desiredRaw, out string ownRej))
                        {
                            st = EligibilityState.PROTECTED_BY_POLICY;
                            reason = ownRej;
                        }
                        else
                        {
                            var adaptiveSel = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.SelectAdaptiveValue(
                                envProf,
                                envCtx,
                                new BiosOptimizer.Core.V4.Architecture.AdaptiveCandidateInput
                                {
                                    Engine = BiosOptimizer.Core.V4.Architecture.AdaptiveScanEngineKind.GpuValues,
                                    CandidateId = item.Id,
                                    DisplayName = item.DisplayName,
                                    ActionType = "SetRegistryValue",
                                    RawTarget = targetPath,
                                    CurrentValue = item.CurrentValueRaw?.ToString() ?? item.CurrentValueDisplay,
                                    ProposedValue = desiredRaw,
                                    RequiresAdmin = item.RequiresAdmin
                                },
                                canTarget);
                            if (!adaptiveSel.IsValidForExecution)
                            {
                                st = EligibilityState.UNSUPPORTED_HARDWARE;
                                reason = adaptiveSel.Rationale;
                            }
                        }
                    }

                    var dto = new UniversalOptimizationItemDto
                    {
                        Id = item.Id,
                        Name = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName,
                        Category = MapGpuCategoryLabel(item.Category),
                        Subcategory = item.SubCategory,
                        Description = string.IsNullOrWhiteSpace(item.WhyRecommended) ? item.Description : item.WhyRecommended,
                        Risk = MapGpuRiskLevel(item.Risk),
                        Action = item.Category == GpuRegistryCategory.Diagnostic ? "AuditOnly" : "SetRegistryValue",
                        Target = targetPath,
                        ValueType = item.ValueType == RegistryValueKind.String ? "REG_SZ" : "REG_DWORD",
                        CurrentValue = item.CurrentValueDisplay,
                        TargetValue = item.TargetValueRaw?.ToString() ?? item.TargetValueDisplay,
                        EligibilityState = st,
                        Reason = reason,
                        IsApplied = item.HasBackup && st == EligibilityState.ALREADY_OPTIMIZED,
                        RequiresAdmin = item.RequiresAdmin,
                        RequiresRestart = item.RequiresRestart,
                        IsReversible = item.Category != GpuRegistryCategory.Diagnostic,
                        Scope = "WINDOWS",
                        ExecutionType = item.Category == GpuRegistryCategory.Diagnostic ? "READ_ONLY_AUDIT" : "WINDOWS_AUTOMATIC",
                        CpuRequirements = "Universal",
                        GpuRequirements = item.HardwareRequirement,
                        SupportedOs = item.DriverRequirement
                    };

                    if (dto.EligibilityState == EligibilityState.ELIGIBLE)
                    {
                        plan.Items.Add(dto);
                    }
                    else
                    {
                        plan.ExcludedItems.Add(dto);
                    }
                }

                plan.EligibleCount = plan.Items.Count;
                plan.AlreadyOptimizedCount = plan.ExcludedItems.Count(i =>
                    i.EligibilityState == EligibilityState.ALREADY_OPTIMIZED ||
                    i.EligibilityState == EligibilityState.ALREADY_OPTIMAL);
                plan.IneligibleCount = plan.ExcludedItems.Count(i =>
                    i.EligibilityState != EligibilityState.ALREADY_OPTIMIZED &&
                    i.EligibilityState != EligibilityState.ALREADY_OPTIMAL);
                plan.TotalCatalogCount = gpuItems.Count;
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"GPU registry scan failed: {ex.Message}";
            }

            return plan;
        }

        public async Task<UniversalExecutionResultDto> ExecuteGpuPlanAsync(
            HashSet<string>? selectedItemIds,
            bool dryRun = false,
            IBackupManager? backupManager = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            const string normalizedModule = "GpuRegistryValues";
            var res = new UniversalExecutionResultDto
            {
                ModuleId = normalizedModule,
                ModuleTitle = "GPU Registry Values"
            };

            if (!dryRun)
            {
                BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
            }

            var rawGpuItems = ScanAllGpuOptimizations("Normal", forceRescan: true);
            var rawById = rawGpuItems.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var freshPlan = EvaluateGpuOptimizationPlan("Normal", forceRescan: false);

            res.TotalCatalogCount = freshPlan.TotalCatalogCount;
            res.EligibleCount = freshPlan.EligibleCount;
            if (selectedItemIds != null)
            {
                res.SubmittedIds.AddRange(selectedItemIds);
            }

            bool hasExplicitSelection = selectedItemIds != null && selectedItemIds.Count > 0;
            var selectedSet = hasExplicitSelection
                ? new HashSet<string>(selectedItemIds!, StringComparer.OrdinalIgnoreCase)
                : null;

            var allPlanItems = freshPlan.Items.Concat(freshPlan.ExcludedItems).ToList();
            var idMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            var nameMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            var targetMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in allPlanItems)
            {
                if (!string.IsNullOrEmpty(p.Id)) idMap[p.Id] = p;
                if (!string.IsNullOrEmpty(p.Name)) nameMap[p.Name] = p;
                if (!string.IsNullOrEmpty(p.Target)) targetMap[p.Target] = p;
            }

            var resolvedRequestedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selectedItemIds != null)
            {
                foreach (var qId in selectedItemIds)
                {
                    if (idMap.TryGetValue(qId, out var matched) ||
                        nameMap.TryGetValue(qId, out matched) ||
                        targetMap.TryGetValue(qId, out matched))
                    {
                        resolvedRequestedIds.Add(matched.Id);
                        res.ResolvedIds.Add(matched.Id);
                    }
                    else
                    {
                        res.RejectedIds.Add(qId);
                        res.RejectionReasons[qId] = $"Identifier '{qId}' not present in authoritative GPU registry catalog.";
                    }
                }
            }

            var itemsToExecute = new List<UniversalOptimizationItemDto>();
            foreach (var item in allPlanItems)
            {
                bool isRequested = selectedSet == null ||
                                   resolvedRequestedIds.Contains(item.Id) ||
                                   selectedSet.Contains(item.Id) ||
                                   selectedSet.Contains(item.Name);

                if (item.EligibilityState == EligibilityState.ELIGIBLE)
                {
                    if (isRequested)
                    {
                        res.ResolvedIds.Add(item.Id);
                        item.SelectionState = SelectionState.SELECTED;
                        itemsToExecute.Add(item);
                    }
                    else
                    {
                        item.SelectionState = SelectionState.USER_EXCLUDED;
                        item.FinalResult = FinalResultState.SKIPPED_BY_USER;
                        item.Reason = "Excluded by user selection";
                        res.ExcludedOperations.Add(item);
                        res.ExcludedCount++;
                    }
                }
                else if (isRequested)
                {
                    if (selectedSet != null)
                    {
                        res.RejectedIds.Add(item.Id);
                        res.RejectionReasons[item.Id] = string.IsNullOrWhiteSpace(item.Reason)
                            ? "Item is not eligible for execution on this configuration"
                            : item.Reason;
                    }
                    res.ExcludedOperations.Add(item);
                    if (item.EligibilityState is EligibilityState.ALREADY_OPTIMIZED or EligibilityState.ALREADY_OPTIMAL)
                        res.AlreadyOptimizedCount++;
                    else if (item.EligibilityState == EligibilityState.PROTECTED_BY_POLICY)
                        res.ProtectedCount++;
                    else if (item.EligibilityState is EligibilityState.REQUIRES_ADMIN or EligibilityState.REQUIRES_ELEVATION)
                        res.RequiresAdminCount++;
                    else if (item.EligibilityState is EligibilityState.UNSUPPORTED or EligibilityState.NOT_APPLICABLE or EligibilityState.UNSUPPORTED_HARDWARE or EligibilityState.UNSUPPORTED_OS or EligibilityState.DRIVER_REQUIREMENT_NOT_MET)
                        res.UnsupportedCount++;
                    else if (item.EligibilityState == EligibilityState.READ_ONLY_AUDIT)
                        res.AuditCount++;
                    else
                        res.IneligibleCount++;
                }
            }

            res.AttemptedIds = itemsToExecute.Select(i => i.Id).ToList();
            res.SelectedCount = itemsToExecute.Count;

            if (itemsToExecute.Count == 0)
            {
                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;
                if (res.AuditCount > 0 && res.AlreadyOptimizedCount == 0 && res.ProtectedCount == 0 && res.UnsupportedCount == 0 && res.RequiresAdminCount == 0)
                {
                    res.Success = true;
                    res.Status = "NO_ACTIONABLE_OPTIMIZATIONS";
                    res.Message = "NO ACTIONABLE OPTIMIZATIONS • Read-only diagnostic telemetry audited without mutations";
                    return res;
                }
                if (res.AlreadyOptimizedCount > 0 && res.RequiresAdminCount == 0)
                {
                    res.Success = true;
                    res.Status = "ALREADY_OPTIMAL";
                    res.SelectedCount = 0;
                    res.AttemptedCount = 0;
                    res.ExcludedCount = 0;
                    res.Message = $"All {res.AlreadyOptimizedCount} applicable GPU registry optimization(s) are already in their desired optimal state.";
                    return res;
                }
                if (res.RequiresAdminCount > 0)
                {
                    res.Success = false;
                    res.Status = "REQUIRES_ADMIN";
                    res.Message = "Administrator privileges required for HKLM GPU registry optimization.";
                    res.Error = $"{res.RequiresAdminCount} GPU registry optimization(s) require Administrator elevation (run as Administrator or connect the Windows service).";
                    return res;
                }

                res.Success = false;
                res.Status = "NO_ELIGIBLE_OPERATIONS";
                res.Message = "No eligible GPU registry optimizations for this hardware/OS.";
                res.Error = res.RejectionReasons.Count > 0
                    ? string.Join("; ", res.RejectionReasons.Values.Take(2))
                    : $"Scanned {res.TotalCatalogCount} GPU registry entries: {res.UnsupportedCount} unsupported, {res.ProtectedCount} protected, {res.AuditCount} diagnostic.";
                return res;
            }

            // Phase A.5: Shared Authoritative Gating (Defender, SafetyKernel, Ownership, GlobalAppliedState)
            var validatedItems = new List<UniversalOptimizationItemDto>();
            foreach (var item in itemsToExecute)
            {
                string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                string canTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", rawTarget);

                if (BiosOptimizer.Core.V4.Safety.SafetyKernel.Instance.IsProtected("SetRegistryValue", rawTarget, item.Name))
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = $"SafetyKernel blocked modification of protected target '{rawTarget}'.";
                    res.ProtectedCount++;
                    continue;
                }

                var (isBlockedByDefender, defenderReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
                if (isBlockedByDefender)
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = defenderReason;
                    res.ProtectedCount++;
                    continue;
                }

                if (!BiosOptimizer.Core.V4.Architecture.GlobalSystemSettingRegistry.Instance.ValidateExecution(normalizedModule, canTarget, item.TargetValue, out string regRejection))
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = regRejection;
                    res.IneligibleCount++;
                    continue;
                }

                if (!BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.CanExecute(normalizedModule, canTarget, item.TargetValue, out string gapRej))
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = gapRej;
                    if (gapRej.Contains("already optimal", StringComparison.OrdinalIgnoreCase))
                        res.AlreadyOptimizedCount++;
                    else if (gapRej.Contains("protected", StringComparison.OrdinalIgnoreCase))
                        res.ProtectedCount++;
                    else
                        res.IneligibleCount++;
                    continue;
                }

                validatedItems.Add(item);
            }

            itemsToExecute = validatedItems;
            res.AttemptedIds = itemsToExecute.Select(i => i.Id).ToList();
            res.SelectedCount = itemsToExecute.Count;

            if (itemsToExecute.Count == 0)
            {
                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;
                bool cleanOptimal = res.AlreadyOptimizedCount > 0 && res.ProtectedCount == 0 && res.RequiresAdminCount == 0 && res.IneligibleCount == 0;
                res.Success = cleanOptimal;
                res.Status = cleanOptimal ? "ALREADY_OPTIMAL" : "NO_ELIGIBLE_OPERATIONS";
                res.Message = cleanOptimal
                    ? $"All {res.AlreadyOptimizedCount} operations are already in their desired optimal state."
                    : (res.RejectionReasons.Count > 0 ? string.Join("; ", res.RejectionReasons.Values.Take(2)) : "No eligible GPU registry optimizations remain.");
                res.Error = res.Success ? null : res.Message;
                return res;
            }

            // Phase B: Verified Pre-Execution Backup Fail-Closed Gate
            if (!dryRun)
            {
                try
                {
                    // Probe snapshot storage writability before mutating anything
                    Directory.CreateDirectory(SnapshotDirectory);
                    string probeFile = Path.Combine(SnapshotDirectory, $".gpu_probe_{Guid.NewGuid():N}.tmp");
                    File.WriteAllText(probeFile, "ok");
                    File.Delete(probeFile);

                    if (RegistryWriteHookForTests == null)
                    {
                        var mgr = backupManager ?? new BackupManager();
                        var tx = mgr.CreateApplicationSnapshot(
                            "Pre-GpuRegistryValues Optimization Backup",
                            $"Automatic snapshot before executing {itemsToExecute.Count} GPU registry optimization(s)");
                        res.TransactionId = tx.TransactionId;
                    }
                    else
                    {
                        res.TransactionId = $"GPU-TX-{Guid.NewGuid():N}"[..16];
                    }
                }
                catch (Exception bkEx)
                {
                    sw.Stop();
                    res.DurationMs = sw.ElapsedMilliseconds;
                    res.Success = false;
                    res.Status = "FAILED";
                    res.AbortedBeforeExecutionCount = itemsToExecute.Count;
                    res.NotExecutedCount = itemsToExecute.Count;
                    res.SkippedCount = res.ExcludedCount + res.IneligibleCount + res.NotExecutedCount;
                    res.Error = $"Pre-optimization backup failed: {bkEx.Message}";
                    res.Message = "OPTIMIZATION FAILED • Backup could not be verified";
                    return res;
                }
            }

            // Phase C: Acquire Sorted Coordinator Locks & Execute + Verify Readback
            res.AttemptedCount = itemsToExecute.Count;
            res.ExecutionAttempts = itemsToExecute.Count;

            var heldLeases = new List<BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.TargetExecutionLease>();
            if (!dryRun)
            {
                var orderedTargets = itemsToExecute
                    .Select(it => BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
                        "SetRegistryValue",
                        !string.IsNullOrEmpty(it.Target) ? it.Target : it.Id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var lockTarget in orderedTargets)
                {
                    var lease = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(lockTarget, TimeSpan.FromSeconds(5));
                    if (lease == null)
                    {
                        foreach (var l in heldLeases) l.Dispose();
                        sw.Stop();
                        res.DurationMs = sw.ElapsedMilliseconds;
                        res.Success = false;
                        res.Status = "FAILED";
                        res.AggregateState = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.Failed;
                        res.Error = $"Concurrent optimization is mutating shared target '{lockTarget}'. Aborting overlapping execution.";
                        res.Message = res.Error;
                        return res;
                    }
                    heldLeases.Add(lease);
                }
            }

            try
            {
                foreach (var item in itemsToExecute)
                {
                    ct.ThrowIfCancellationRequested();
                    string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                    string canTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", rawTarget);
                    string beforeValue = item.CurrentValue;
                    string postObserved = item.CurrentValue;

                    if (dryRun)
                    {
                        item.ExecutionState = ExecutionState.VERIFIED;
                        item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                        item.Reason = "Dry-run validated.";
                        postObserved = item.TargetValue;
                    }
                    else if (rawById.TryGetValue(item.Id, out var gpuItem))
                    {
                        var (ok, msg) = ApplyOptimizationCore(gpuItem, acquireLock: false);
                        postObserved = gpuItem.CurrentValueDisplay;

                        if (ok && msg.Contains("Already in optimal state", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                            item.Reason = msg;
                        }
                        else if (ok && string.Equals(gpuItem.VerificationStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.VERIFIED;
                            item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                            item.Reason = msg;
                            item.IsApplied = true;
                            if (gpuItem.RequiresRestart) res.RequiresRestartCount++;
                        }
                        else if (ok)
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.UNVERIFIED;
                            item.Reason = msg;
                        }
                        else if (string.Equals(gpuItem.VerificationStatus, "PROTECTED", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.ABORTED;
                            item.FinalResult = FinalResultState.PROTECTED;
                            item.Reason = msg;
                        }
                        else if (string.Equals(gpuItem.VerificationStatus, "REQUIRES_ADMIN", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(gpuItem.VerificationStatus, "ACCESS_DENIED", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.REQUIRES_ADMIN;
                            item.Reason = msg;
                        }
                        else
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.FAILED;
                            item.Reason = msg;
                        }
                    }
                    else
                    {
                        item.ExecutionState = ExecutionState.FAILED;
                        item.FinalResult = FinalResultState.FAILED;
                        item.Reason = $"GPU registry item '{item.Id}' was not found during execution rescan.";
                    }

                    res.OperationRecords.Add(BiosOptimizer.Core.V4.Architecture.ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        item.Reason,
                        beforeValue,
                        "SetRegistryValue",
                        postObserved,
                        item.FinalResult is FinalResultState.APPLIED_AND_VERIFIED or FinalResultState.ALREADY_OPTIMIZED,
                        item.Reason,
                        BiosOptimizer.Core.V4.Architecture.ExecutionDiagnosticFormatter.ExtractNativeErrorCode(item.Reason),
                        item.FinalResult is FinalResultState.FAILED or FinalResultState.REQUIRES_ADMIN ? item.Reason : string.Empty,
                        item.FinalResult.ToString(),
                        sw.ElapsedMilliseconds,
                        requiresReboot: item.RequiresRestart,
                        runtimeBehaviorActive: !item.RequiresRestart && item.FinalResult == FinalResultState.APPLIED_AND_VERIFIED));

                    res.Operations.Add(item);
                }
            }
            finally
            {
                foreach (var l in heldLeases) l.Dispose();
            }

            await Task.CompletedTask.ConfigureAwait(false);
            sw.Stop();
            res.DurationMs = sw.ElapsedMilliseconds;

            // Phase D: Mutually-Exclusive Counts & Aggregate Outcome
            res.VerifiedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.APPLIED_AND_VERIFIED);
            res.AlreadyOptimizedCount += res.Operations.Count(o => o.FinalResult == FinalResultState.ALREADY_OPTIMIZED);
            res.ProtectedCount += res.Operations.Count(o => o.FinalResult == FinalResultState.PROTECTED);
            res.UnsupportedCount += res.Operations.Count(o => o.FinalResult == FinalResultState.UNSUPPORTED);
            res.FailedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.FAILED || o.FinalResult == FinalResultState.REQUIRES_ADMIN);
            res.UnverifiedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.UNVERIFIED);
            res.AppliedCount = res.VerifiedCount + res.UnverifiedCount;
            res.SkippedCount = res.ExcludedCount + res.IneligibleCount + res.ProtectedCount + res.UnsupportedCount + res.AuditCount;
            res.NotExecutedCount = Math.Max(0, res.SelectedCount - res.AttemptedCount);
            res.AggregateState = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.ComputeAggregateState(
                res.VerifiedCount,
                res.AlreadyOptimizedCount,
                res.FailedCount,
                res.RequiresRestartCount,
                rejectedCount: res.RejectedIds.Count(id =>
                    !res.RejectionReasons.TryGetValue(id, out var rr) ||
                    !rr.Contains("already", StringComparison.OrdinalIgnoreCase)),
                res.UnverifiedCount);

            int successfulOps = res.VerifiedCount + res.AlreadyOptimizedCount;
            bool allOptimal = res.Operations.Count > 0 && res.FailedCount == 0 && res.UnverifiedCount == 0 && res.VerifiedCount == 0 && (res.AlreadyOptimizedCount > 0 || res.ProtectedCount > 0);
            if (allOptimal)
            {
                res.Success = true;
                res.Status = "ALREADY_OPTIMAL";
                res.Message = $"All {res.AlreadyOptimizedCount} operations are already in their desired optimal state.";
            }
            else if (res.FailedCount == 0 && res.UnverifiedCount == 0 && (successfulOps + res.ProtectedCount + res.UnsupportedCount >= res.SelectedCount))
            {
                res.Success = true;
                res.Status = "SUCCESS";
                res.Message = res.VerifiedCount > 0
                    ? $"{res.VerifiedCount} OF {res.SelectedCount} ELIGIBLE OPERATIONS VERIFIED" + (res.RequiresRestartCount > 0 ? $" • {res.RequiresRestartCount} REQUIRES REBOOT" : "")
                    : $"All {res.AlreadyOptimizedCount} operations are already optimal";
            }
            else if (successfulOps > 0)
            {
                res.Success = false;
                res.Status = "PARTIAL";
                res.Message = $"{res.VerifiedCount} VERIFIED • {res.FailedCount} FAILED • {res.ProtectedCount} PROTECTED";
                res.Error = string.Join("; ", res.Operations.Where(o => o.FinalResult is FinalResultState.FAILED or FinalResultState.REQUIRES_ADMIN).Select(o => o.Reason).Take(2));
            }
            else
            {
                res.Success = false;
                res.Status = "FAILED";
                res.Message = $"{res.FailedCount} FAILED • 0 VERIFIED";
                res.Error = string.Join("; ", res.Operations.Where(o => o.FinalResult is FinalResultState.FAILED or FinalResultState.REQUIRES_ADMIN).Select(o => o.Reason).Take(2));
            }

            if (!dryRun)
            {
                foreach (var failOp in res.Operations.Where(o => o.FinalResult is FinalResultState.FAILED or FinalResultState.UNVERIFIED or FinalResultState.REQUIRES_ADMIN))
                {
                    string failTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", failOp.Target);
                    BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.Instance.RecordPartialFailure(
                        failTarget, failOp.Id, normalizedModule, failOp.CurrentValue ?? string.Empty, failOp.TargetValue ?? string.Empty, failOp.Reason, "SetRegistryValue");
                }
            }

            return res;
        }

        // ── Helper Methods ──────────────────────────────────────────────────

        private object? ReadRegistryValue(RegistryKey root, string subKey, string valName)
        {
            TryReadRegistryValueDetailed(root, subKey, valName, out object? val, out _, out _);
            return val;
        }

        private static bool TryReadRegistryValueDetailed(
            RegistryKey root,
            string subKey,
            string valName,
            out object? value,
            out bool accessDenied,
            out string? error)
        {
            value = null;
            accessDenied = false;
            error = null;

            if (RegistryReadHookForTests != null)
            {
                try
                {
                    var (handled, hookedVal) = RegistryReadHookForTests(root, subKey, valName);
                    if (handled)
                    {
                        value = hookedVal;
                        return true;
                    }
                }
                catch (UnauthorizedAccessException uaEx)
                {
                    accessDenied = true;
                    error = uaEx.Message;
                    return false;
                }
                catch (System.Security.SecurityException secEx)
                {
                    accessDenied = true;
                    error = secEx.Message;
                    return false;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            try
            {
                using var key = root.OpenSubKey(subKey);
                value = key?.GetValue(valName);
                return true;
            }
            catch (UnauthorizedAccessException uaEx)
            {
                accessDenied = true;
                error = uaEx.Message;
                return false;
            }
            catch (System.Security.SecurityException secEx)
            {
                accessDenied = true;
                error = secEx.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }



        private Dictionary<string, GpuRegistrySnapshot> LoadSnapshots()

        {

            try

            {

                if (File.Exists(SnapshotFile))

                {

                    string json = File.ReadAllText(SnapshotFile);

                    var dict = JsonSerializer.Deserialize<Dictionary<string, GpuRegistrySnapshot>>(json);

                    if (dict != null) return dict;

                }

            }

            catch { }

            return new Dictionary<string, GpuRegistrySnapshot>(StringComparer.OrdinalIgnoreCase);

        }



        private bool SaveSnapshots(Dictionary<string, GpuRegistrySnapshot> snapshots, out string error)
        {
            error = string.Empty;
            try
            {
                Directory.CreateDirectory(SnapshotDirectory);
                string json = JsonSerializer.Serialize(snapshots, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SnapshotFile, json);
                if (!File.Exists(SnapshotFile) || new FileInfo(SnapshotFile).Length == 0)
                {
                    error = "Snapshot file failed readback verification.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

    }

}

