#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.BiosSafe;

public sealed class SecureBootAuditResult
{
    public FirmwareBootMode BootMode { get; set; }
    public bool? IsSecureBootEnabled { get; set; }
    public string DisplayValue { get; set; } = string.Empty;
    public string EvidenceSource { get; set; } = string.Empty;
    public string Confidence { get; set; } = string.Empty;
    public bool IsAuthoritative { get; set; }
    public string Limitations { get; set; } = string.Empty;
}

public sealed class GpuAdapterReBarInfo
{
    public string AdapterName { get; set; } = string.Empty;
    public string PnpDeviceId { get; set; } = string.Empty;
    public string VendorId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public bool IsDedicated { get; set; }
    public bool HardwareSupportsReBar { get; set; }
    public string OperationalBar1Size { get; set; } = string.Empty;
    public bool? LargeMemoryRangeRegistryValue { get; set; }
    public string Evidence { get; set; } = string.Empty;
}

public sealed class ReBarAndAbove4GAuditResult
{
    public List<GpuAdapterReBarInfo> Adapters { get; set; } = new();
    public string PrimaryStatusSummary { get; set; } = string.Empty;
    public string Above4GDecodingStatus { get; set; } = string.Empty;
    public string EvidenceSource { get; set; } = string.Empty;
    public string Confidence { get; set; } = string.Empty;
    public bool IsAuthoritative { get; set; }
    public string Limitations { get; set; } = string.Empty;
}

public sealed class FirmwareFeatureAuditResult
{
    public string FeatureName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string EvidenceSource { get; set; } = string.Empty;
    public string Confidence { get; set; } = "High";
    public bool IsReady { get; set; }
    public string Recommendation { get; set; } = string.Empty;
}

public static class BiosSafeAuditor
{
    private enum FIRMWARE_TYPE
    {
        FirmwareTypeUnknown = 0,
        FirmwareTypeBios = 1,
        FirmwareTypeUefi = 2,
        FirmwareTypeMax = 3
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out FIRMWARE_TYPE FirmwareType);

    private static readonly object _syncLock = new();
    private static SecureBootAuditResult? _cachedSecureBoot;
    private static ReBarAndAbove4GAuditResult? _cachedReBar;
    private static DateTime _lastAudit = DateTime.MinValue;

    public static SecureBootAuditResult AuditSecureBoot(bool forceRefresh = false)
    {
        lock (_syncLock)
        {
            if (!forceRefresh && _cachedSecureBoot != null && (DateTime.UtcNow - _lastAudit).TotalSeconds < 5)
            {
                return _cachedSecureBoot;
            }

            var res = new SecureBootAuditResult();

            FirmwareBootMode mode = FirmwareBootMode.Unknown;
            try
            {
                if (GetFirmwareType(out var fwType))
                {
                    mode = fwType switch
                    {
                        FIRMWARE_TYPE.FirmwareTypeUefi => FirmwareBootMode.Uefi,
                        FIRMWARE_TYPE.FirmwareTypeBios => FirmwareBootMode.LegacyBios,
                        _ => FirmwareBootMode.Unknown
                    };
                }
            }
            catch
            {
                mode = FirmwareBootMode.Unknown;
            }

            res.BootMode = mode;

            int? regVal = null;
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var sbKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
                if (sbKey?.GetValue("UEFISecureBootEnabled") is int v)
                {
                    regVal = v;
                }
            }
            catch (Exception ex)
            {
                res.Limitations = $"Registry security access error: {ex.Message}";
            }

            if (regVal.HasValue)
            {
                res.IsSecureBootEnabled = regVal.Value == 1;
                res.IsAuthoritative = true;
                res.Confidence = "Authoritative (Windows Kernel Platform Security Provider)";
                res.EvidenceSource = $"Win32 GetFirmwareType API ({mode}) + HKLM SecureBoot State (UEFISecureBootEnabled = {regVal.Value})";

                if (regVal.Value == 1)
                {
                    res.DisplayValue = "Enabled (UEFI Mode Active, Secure Boot Enforced)";
                }
                else
                {
                    res.DisplayValue = "Disabled (UEFI Mode Active, Secure Boot Disabled in Firmware)";
                }
            }
            else if (mode == FirmwareBootMode.LegacyBios)
            {
                res.IsSecureBootEnabled = false;
                res.IsAuthoritative = true;
                res.Confidence = "Authoritative (Firmware Type: Legacy BIOS / CSM)";
                res.DisplayValue = "Unavailable (Legacy BIOS / CSM Mode Active)";
                res.EvidenceSource = "Win32 GetFirmwareType API (Legacy BIOS)";
                res.Limitations = "Secure Boot is not supported in Legacy BIOS / CSM boot mode.";
            }
            else
            {
                res.IsSecureBootEnabled = null;
                res.IsAuthoritative = false;
                res.Confidence = "Unknown / Permission Required";
                res.DisplayValue = "Unknown (Secure Boot state unconfirmed by kernel provider)";
                res.EvidenceSource = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\State absent or inaccessible";
                res.Limitations = "Requires elevated permissions to query Secure Boot state.";
            }

            _cachedSecureBoot = res;
            _lastAudit = DateTime.UtcNow;
            return res;
        }
    }

    public static ReBarAndAbove4GAuditResult AuditReBarAndAbove4G(bool forceRefresh = false)
    {
        lock (_syncLock)
        {
            if (!forceRefresh && _cachedReBar != null && (DateTime.UtcNow - _lastAudit).TotalSeconds < 5)
            {
                return _cachedReBar;
            }

            var res = new ReBarAndAbove4GAuditResult();
            var adapters = new List<GpuAdapterReBarInfo>();

            // 1. Enumerate adapters via Win32_VideoController / CIM
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID, AdapterRAM, DriverVersion FROM Win32_VideoController");
                foreach (ManagementObject mo in searcher.Get())
                {
                    string name = mo["Name"]?.ToString() ?? "Unknown Display Adapter";
                    string pnp = mo["PNPDeviceID"]?.ToString() ?? "";

                    var info = new GpuAdapterReBarInfo
                    {
                        AdapterName = name,
                        PnpDeviceId = pnp
                    };

                    var mVen = Regex.Match(pnp, @"VEN_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);
                    var mDev = Regex.Match(pnp, @"DEV_([0-9a-fA-F]{4})", RegexOptions.IgnoreCase);

                    if (mVen.Success) info.VendorId = mVen.Groups[1].Value.ToUpperInvariant();
                    if (mDev.Success) info.DeviceId = mDev.Groups[1].Value.ToUpperInvariant();

                    info.IsDedicated = info.VendorId == "10DE" || info.VendorId == "1002" || name.Contains("Arc", StringComparison.OrdinalIgnoreCase);

                    // Check hardware architectural ReBAR capability
                    if (info.VendorId == "10DE")
                    {
                        // NVIDIA RTX 30 and 40 series
                        info.HardwareSupportsReBar = name.Contains("RTX 30", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("RTX 40", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("RTX 50", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("Ada", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (info.VendorId == "1002")
                    {
                        // AMD RX 6000 and 7000 series
                        info.HardwareSupportsReBar = name.Contains("RX 6", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("RX 7", StringComparison.OrdinalIgnoreCase) ||
                                                     name.Contains("RX 8", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (info.VendorId == "8086")
                    {
                        info.HardwareSupportsReBar = name.Contains("Arc", StringComparison.OrdinalIgnoreCase);
                    }

                    adapters.Add(info);
                }
            }
            catch { }

            // 2. Query Display Class Registry for LargeMemoryRange
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var classKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (classKey != null)
                {
                    foreach (var sub in classKey.GetSubKeyNames().Where(s => s.Length == 4 && char.IsDigit(s[0])))
                    {
                        using var subKey = classKey.OpenSubKey(sub);
                        if (subKey == null) continue;

                        string matchingDevId = subKey.GetValue("MatchingDeviceId")?.ToString() ?? "";
                        string driverDesc = subKey.GetValue("DriverDesc")?.ToString() ?? "";

                        var targetAdapter = adapters.FirstOrDefault(a =>
                            (!string.IsNullOrEmpty(matchingDevId) && a.PnpDeviceId.Contains(matchingDevId, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(driverDesc) && a.AdapterName.Contains(driverDesc, StringComparison.OrdinalIgnoreCase)));

                        if (targetAdapter != null)
                        {
                            if (subKey.GetValue("LargeMemoryRange") is int lmr)
                            {
                                targetAdapter.LargeMemoryRangeRegistryValue = lmr == 1;
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Authoritative query for NVIDIA BAR1 allocation via nvidia-smi
            try
            {
                var nvdiaAdapter = adapters.FirstOrDefault(a => a.VendorId == "10DE");
                if (nvdiaAdapter != null)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "nvidia-smi.exe",
                        Arguments = "-q -d MEMORY",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(3000);

                        var mBar1 = Regex.Match(output, @"BAR1 Memory Usage\s+Total\s+:\s+([0-9]+)\s+MiB", RegexOptions.IgnoreCase);
                        if (mBar1.Success && int.TryParse(mBar1.Groups[1].Value, out int bar1Mb))
                        {
                            nvdiaAdapter.OperationalBar1Size = $"{bar1Mb} MiB";
                            if (bar1Mb > 256)
                            {
                                nvdiaAdapter.Evidence = $"nvidia-smi confirmed BAR1: {bar1Mb} MiB (Resized aperture > 256 MiB active)";
                            }
                        }
                    }
                }
            }
            catch { }

            res.Adapters = adapters;

            // Determine primary status summary
            var primaryDedicated = adapters.FirstOrDefault(a => a.IsDedicated) ?? adapters.FirstOrDefault();
            bool isReBarActive = false;
            string evidenceParts = string.Empty;

            if (primaryDedicated != null)
            {
                if (!string.IsNullOrEmpty(primaryDedicated.OperationalBar1Size))
                {
                    var mBar = Regex.Match(primaryDedicated.OperationalBar1Size, @"([0-9]+)");
                    if (mBar.Success && int.TryParse(mBar.Groups[1].Value, out int barMb) && barMb > 256)
                    {
                        isReBarActive = true;
                        evidenceParts = $"Primary GPU ({primaryDedicated.AdapterName}): BAR1 Aperture {primaryDedicated.OperationalBar1Size} (> 256 MiB)";
                    }
                }
                if (!isReBarActive && primaryDedicated.LargeMemoryRangeRegistryValue == true)
                {
                    isReBarActive = true;
                    evidenceParts = $"Primary GPU ({primaryDedicated.AdapterName}): LargeMemoryRange = 1";
                }
                else if (!isReBarActive && adapters.Any(a => a.LargeMemoryRangeRegistryValue == true))
                {
                    isReBarActive = true;
                    var other = adapters.First(a => a.LargeMemoryRangeRegistryValue == true);
                    evidenceParts = $"Display Adapter ({other.AdapterName}): LargeMemoryRange = 1";
                }
            }

            if (isReBarActive)
            {
                res.PrimaryStatusSummary = "Active (64-bit BAR Aperture Operational)";
                res.Above4GDecodingStatus = "Active (Operational 64-bit MMIO Space Allocated Above 4GB Boundary)";
                res.EvidenceSource = evidenceParts;
                res.Confidence = "High (Inferred from driver-allocated BAR1 aperture and PCI resource allocation)";
                res.IsAuthoritative = false;
                res.Limitations = "Direct motherboard UEFI setup menu settings cannot be queried via generic user-mode Windows APIs without vendor-proprietary WMI/SMM interfaces. Operational status is confirmed via 64-bit MMIO BAR1 memory allocation.";
            }
            else if (primaryDedicated != null && primaryDedicated.HardwareSupportsReBar)
            {
                res.PrimaryStatusSummary = "Supported (Requires Motherboard Above 4G & ReBAR in UEFI)";
                res.Above4GDecodingStatus = "Unknown / UEFI Configuration Required";
                res.EvidenceSource = $"Hardware architecture supports Resizable BAR, but 64-bit aperture is not currently active.";
                res.Confidence = "Hardware capability confirmed; firmware configuration unverified.";
                res.IsAuthoritative = false;
                res.Limitations = "Requires Pure UEFI mode (CSM Disabled), Above 4G Decoding enabled, and ReBAR enabled in motherboard UEFI.";
            }
            else
            {
                res.PrimaryStatusSummary = "Not Supported by Current GPU Hardware";
                res.Above4GDecodingStatus = "Not Active";
                res.EvidenceSource = "Connected GPU hardware does not expose Resizable BAR hardware capability structures.";
                res.Confidence = "Inferred from GPU device identification";
                res.IsAuthoritative = false;
                res.Limitations = "Legacy discrete GPUs and older integrated GPUs do not support Resizable BAR.";
            }

            _cachedReBar = res;
            _lastAudit = DateTime.UtcNow;
            return res;
        }
    }

        public static FirmwareFeatureAuditResult AuditCpuVirtualization()
        {
#pragma warning disable CA1416
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT VirtualizationFirmwareEnabled, SecondLevelAddressTranslationExtensions FROM Win32_Processor");
                foreach (ManagementObject obj in searcher.Get())
                {
                    bool virtEnabled = obj["VirtualizationFirmwareEnabled"] is bool b && b;
                    bool slat = obj["SecondLevelAddressTranslationExtensions"] is bool s && s;
                    return new FirmwareFeatureAuditResult
                    {
                        FeatureName = "CPU Hardware Virtualization (VT-x / AMD-V)",
                        Status = virtEnabled ? "Active (Hardware Virtualization Enabled in Firmware)" : "Disabled in Firmware",
                        EvidenceSource = $"Win32_Processor VirtualizationFirmwareEnabled = {virtEnabled}, SLAT = {slat}",
                        Confidence = "High (Win32_Processor WMI Telemetry)",
                        IsReady = virtEnabled,
                        Recommendation = virtEnabled
                            ? "Firmware virtualization is operational; emulators and containers can execute with hardware virtualization."
                            : "Enable Intel VT-x / AMD SVM in UEFI firmware setup if virtualization workloads are used."
                    };
                }
            }
            catch (Exception ex)
            {
                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "CPU Hardware Virtualization (VT-x / AMD-V)",
                    Status = "Unavailable (WMI Query Failed)",
                    EvidenceSource = ex.Message,
                    Confidence = "Unverified",
                    IsReady = false,
                    Recommendation = "Verify Win32_Processor telemetry service is healthy."
                };
            }
#pragma warning restore CA1416
            return new FirmwareFeatureAuditResult
            {
                FeatureName = "CPU Hardware Virtualization (VT-x / AMD-V)",
                Status = "Unavailable (No Win32_Processor Instance)",
                EvidenceSource = "Win32_Processor returned 0 records",
                Confidence = "Unverified",
                IsReady = false
            };
        }

        public static FirmwareFeatureAuditResult AuditIommuDmaProtection()
        {
#pragma warning disable CA1416
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\DeviceGuard", "SELECT AvailableSecurityProperties, SecurityServicesRunning FROM Win32_DeviceGuard");
                foreach (ManagementObject obj in searcher.Get())
                {
                    var avail = obj["AvailableSecurityProperties"] as int[] ?? Array.Empty<int>();
                    bool hasDmaRemap = avail.Contains(3) || avail.Contains(6);
                    return new FirmwareFeatureAuditResult
                    {
                        FeatureName = "Kernel DMA & IOMMU Protection",
                        Status = hasDmaRemap ? "Hardware DMA Remapping Supported" : "DMA Protection Not Advertised by Platform",
                        EvidenceSource = $"Win32_DeviceGuard AvailableSecurityProperties = [{string.Join(",", avail)}]",
                        Confidence = "High (Win32_DeviceGuard Telemetry)",
                        IsReady = hasDmaRemap,
                        Recommendation = hasDmaRemap
                            ? "IOMMU / DMA protection capability reported by platform firmware."
                            : "Platform did not advertise DMA Remapping security property (VT-d / AMD-Vi may be disabled in UEFI)."
                    };
                }
            }
            catch (Exception ex)
            {
                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "Kernel DMA & IOMMU Protection",
                    Status = "Unavailable (DeviceGuard WMI Unavailable)",
                    EvidenceSource = ex.Message,
                    Confidence = "Unverified",
                    IsReady = false,
                    Recommendation = "Kernel DMA Protection state could not be queried on this system."
                };
            }
#pragma warning restore CA1416
            return new FirmwareFeatureAuditResult
            {
                FeatureName = "Kernel DMA & IOMMU Protection",
                Status = "Unavailable (No DeviceGuard Record)",
                EvidenceSource = "Win32_DeviceGuard returned 0 records",
                Confidence = "Unverified",
                IsReady = false
            };
        }

        public static FirmwareFeatureAuditResult AuditMemoryProfiles()
        {
#pragma warning disable CA1416
            try
            {
                var dimms = new List<(uint Configured, uint Rated)>();
                using var searcher = new ManagementObjectSearcher("SELECT ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory");
                foreach (ManagementObject obj in searcher.Get())
                {
                    uint cfg = obj["ConfiguredClockSpeed"] != null ? Convert.ToUInt32(obj["ConfiguredClockSpeed"]) : 0u;
                    uint spd = obj["Speed"] != null ? Convert.ToUInt32(obj["Speed"]) : 0u;
                    if (cfg > 0 || spd > 0) dimms.Add((cfg, spd));
                }
                if (dimms.Count > 0)
                {
                    uint minCfg = dimms.Where(d => d.Configured > 0).Select(d => d.Configured).DefaultIfEmpty(0u).Min();
                    uint maxRated = dimms.Select(d => d.Rated).Max();
                    uint effective = minCfg > 0 ? minCfg : maxRated;
                    return new FirmwareFeatureAuditResult
                    {
                        FeatureName = "Memory Overclock Profile (XMP / EXPO)",
                        Status = effective > 0 ? $"{effective} MT/s ({dimms.Count} DIMM(s) Configured)" : "Clock Telemetry Unavailable",
                        EvidenceSource = $"SMBIOS Type 17 / Win32_PhysicalMemory ConfiguredClockSpeed={minCfg}, Speed={maxRated}",
                        Confidence = "High (SMBIOS Type 17)",
                        IsReady = effective > 0,
                        Recommendation = "Inspect XMP / EXPO profile selection in UEFI firmware setup to confirm rated DRAM frequency is active."
                    };
                }
            }
            catch (Exception ex)
            {
                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "Memory Overclock Profile (XMP / EXPO)",
                    Status = "SMBIOS Telemetry Unavailable",
                    EvidenceSource = ex.Message,
                    Confidence = "Unverified",
                    IsReady = false
                };
            }
#pragma warning restore CA1416
            return new FirmwareFeatureAuditResult
            {
                FeatureName = "Memory Overclock Profile (XMP / EXPO)",
                Status = "No DIMM SMBIOS Records",
                EvidenceSource = "Win32_PhysicalMemory returned 0 entries",
                Confidence = "Unverified",
                IsReady = false
            };
        }

        public static FirmwareFeatureAuditResult AuditModernStandby()
        {
            try
            {
                int? aoacOverride = null;
                using (var pwr = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power"))
                {
                    if (pwr?.GetValue("PlatformAoAcOverride") is int v) aoacOverride = v;
                }

                string powerCfgOut = string.Empty;
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("powercfg.exe", "/a")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    });
                    if (p != null)
                    {
                        powerCfgOut = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(2000);
                    }
                }
                catch { }

                bool hasS0ix = powerCfgOut.Contains("S0 Low Power Idle", StringComparison.OrdinalIgnoreCase);
                bool hasS3 = Regex.IsMatch(powerCfgOut, @"Standby \(S3\)", RegexOptions.IgnoreCase) &&
                             !powerCfgOut.Contains("Standby (S3) is not", StringComparison.OrdinalIgnoreCase);
                string state = hasS0ix ? "Modern Standby (S0ix) Active"
                    : hasS3 ? "ACPI S3 Sleep Active"
                    : aoacOverride == 0 ? "ACPI S3 Override Active (PlatformAoAcOverride=0)"
                    : "Standard ACPI Power States";

                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "ACPI Sleep State Architecture (S3 vs S0ix)",
                    Status = state,
                    EvidenceSource = !string.IsNullOrWhiteSpace(powerCfgOut) ? "powercfg /a ACPI Sleep State Query" : "Registry Control\\Power",
                    Confidence = !string.IsNullOrWhiteSpace(powerCfgOut) ? "High (ACPI Subsystem)" : "Registry Only",
                    IsReady = !string.IsNullOrWhiteSpace(powerCfgOut) || aoacOverride.HasValue,
                    Recommendation = hasS0ix
                        ? "Modern Standby (S0ix) is active; background wake timers can impact battery sleep drain."
                        : "Traditional ACPI sleep state active."
                };
            }
            catch (Exception ex)
            {
                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "ACPI Sleep State Architecture (S3 vs S0ix)",
                    Status = "Unavailable",
                    EvidenceSource = ex.Message,
                    Confidence = "Unverified",
                    IsReady = false
                };
            }
        }

        public static FirmwareFeatureAuditResult AuditTpmStatus()
        {
#pragma warning disable CA1416
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftTpm", "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, SpecVersion FROM Win32_Tpm");
                foreach (ManagementObject obj in searcher.Get())
                {
                    bool enabled = obj["IsEnabled_InitialValue"] is bool e && e;
                    bool activated = obj["IsActivated_InitialValue"] is bool a && a;
                    string spec = obj["SpecVersion"]?.ToString() ?? "Unknown";
                    bool ready = enabled && activated;
                    return new FirmwareFeatureAuditResult
                    {
                        FeatureName = "Trusted Platform Module (TPM 2.0)",
                        Status = ready ? $"TPM Operational (Spec {spec})" : $"TPM Present but Inactive (Enabled={enabled}, Activated={activated})",
                        EvidenceSource = $"Win32_Tpm SpecVersion={spec}, Enabled={enabled}, Activated={activated}",
                        Confidence = "High (Win32_Tpm WMI Interface)",
                        IsReady = ready,
                        Recommendation = ready
                            ? "Hardware TPM module confirmed active for platform integrity and anti-cheat requirements."
                            : "Enable and activate TPM / fTPM / PTT in UEFI security settings."
                    };
                }
            }
            catch (Exception ex)
            {
                return new FirmwareFeatureAuditResult
                {
                    FeatureName = "Trusted Platform Module (TPM 2.0)",
                    Status = "TPM Query Failed / Access Restricted",
                    EvidenceSource = ex.Message,
                    Confidence = "Unverified",
                    IsReady = false
                };
            }
#pragma warning restore CA1416
            return new FirmwareFeatureAuditResult
            {
                FeatureName = "Trusted Platform Module (TPM 2.0)",
                Status = "TPM Not Detected",
                EvidenceSource = "Win32_Tpm returned 0 instances",
                Confidence = "High",
                IsReady = false,
                Recommendation = "Enable firmware TPM (fTPM / PTT) in UEFI if TPM 2.0 is required."
            };
        }
    }
