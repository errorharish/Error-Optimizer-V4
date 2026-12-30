#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Recommendations;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.BiosSafe
{
    public enum FirmwareBootMode
    {
        Unknown,
        LegacyBios,
        Uefi
    }

    public enum MotherboardVendor
    {
        Generic,
        Asus,
        Msi,
        Gigabyte,
        Asrock,
        Dell,
        Hp,
        Lenovo
    }

    public class FirmwareCapabilitySnapshot
    {
        public FirmwareBootMode BootMode { get; set; } = FirmwareBootMode.Unknown;
        public bool IsSecureBootEnabled { get; set; }
        public bool IsTpmPresent { get; set; }
        public string TpmVersion { get; set; } = "Not Detected";
        public bool IsVirtualizationEnabledInFirmware { get; set; }
        public MotherboardVendor Vendor { get; set; } = MotherboardVendor.Generic;
        public string MotherboardManufacturer { get; set; } = "Generic";
        public string MotherboardProduct { get; set; } = "Standard Board";
        public string BiosVendor { get; set; } = "Generic";
        public string BiosVersion { get; set; } = "1.0";
        public string BiosReleaseDate { get; set; } = "Unknown";
        public bool IsReBarSupportedByGpu { get; set; }
        public bool IsReBarActive { get; set; }
        public string ReBarStatusSummary { get; set; } = "Analysis Pending";
        public bool IsBitLockerActive { get; set; }
        public string BitLockerWarning { get; set; } = string.Empty;
        public List<string> ActionableRecommendations { get; set; } = new();
    }

    public class FirmwareGuidanceCard
    {
        public string SettingId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = "FIRMWARE_CONFIGURABLE"; // WINDOWS_ACTIVE, FIRMWARE_CONFIGURABLE, READ_ONLY_AUDIT, UNSUPPORTED
        public string CurrentObservedState { get; set; } = string.Empty;
        public string TargetRecommendedState { get; set; } = string.Empty;
        public string WhyRecommended { get; set; } = string.Empty;
        public string Evidence { get; set; } = string.Empty;
        public string? WarningNotice { get; set; }
        public string UefiSetupPath { get; set; } = string.Empty;
        public string RiskLevel { get; set; } = "Safe";
        public bool CanExecuteInWindows { get; set; }
        public bool RequiresUefiReboot { get; set; } = true;
    }

    /// <summary>
    /// Advanced V4 BIOS Safe Engine providing:
    /// 1. Comprehensive WMI/UEFI hardware and firmware capability inspection.
    /// 2. Automated Resizable BAR and Above 4G Decoding readiness validation with vendor-specific setup guidance.
    /// 3. Firmware optimization guidance cards and one-click direct Windows-to-UEFI reboot.
    /// </summary>
    public sealed class BiosSafeEngine
    {
        private static readonly Lazy<BiosSafeEngine> _instance = new(() => new BiosSafeEngine());
        public static BiosSafeEngine Instance => _instance.Value;

        private FirmwareCapabilitySnapshot? _cachedSnapshot;
        private DateTime _lastScanTime = DateTime.MinValue;
        private readonly SemaphoreSlim _scanLock = new(1, 1);

        private BiosSafeEngine()
        {
        }

        // ══════════════════════════════════════════════════════════════════════
        // CAPABILITY 1: COMPREHENSIVE WMI/UEFI HARDWARE & FIRMWARE INSPECTION
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Inspects live system firmware telemetry across UEFI boot mode, Secure Boot, TPM, Virtualization, and Motherboard.
        /// Non-blocking, strictly bounded with execution timeouts, cached with TTL, and returns safe fallbacks on error.
        /// Zero automatic reboot triggers.
        /// </summary>
        public async Task<FirmwareCapabilitySnapshot> InspectFirmwareCapabilitiesAsync(bool forceRescan = false, CancellationToken ct = default)
        {
            if (!forceRescan && _cachedSnapshot != null && (DateTime.UtcNow - _lastScanTime).TotalSeconds < 120)
            {
                return _cachedSnapshot;
            }

            if (!await _scanLock.WaitAsync(200, ct))
            {
                // If another scan is actively running, return cached if available or fallback
                return _cachedSnapshot ?? CreateDefaultFallbackSnapshot();
            }

            try
            {
                if (!forceRescan && _cachedSnapshot != null && (DateTime.UtcNow - _lastScanTime).TotalSeconds < 120)
                {
                    return _cachedSnapshot;
                }

                // Strict 3.5s bounded timeout to prevent any thread freeze
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3.5));

                var scanTask = Task.Run(() =>
                {
                    var snapshot = new FirmwareCapabilitySnapshot();

                    // 1 & 2. Detect Boot Mode and Secure Boot State via Authoritative BiosSafeAuditor
                    var sbAudit = BiosSafeAuditor.AuditSecureBoot();
                    snapshot.BootMode = sbAudit.BootMode;
                    snapshot.IsSecureBootEnabled = sbAudit.IsSecureBootEnabled == true;

                    // 3. Inspect Motherboard and BIOS via WMI with timeouts
                    try
                    {
                        using var searcherBase = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
                        searcherBase.Options.Timeout = TimeSpan.FromSeconds(1.5);
                        searcherBase.Options.ReturnImmediately = true;
                        foreach (var obj in searcherBase.Get())
                        {
                            snapshot.MotherboardManufacturer = obj["Manufacturer"]?.ToString()?.Trim() ?? "Generic";
                            snapshot.MotherboardProduct = obj["Product"]?.ToString()?.Trim() ?? "Standard Board";
                            break;
                        }

                        using var searcherBios = new ManagementObjectSearcher("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS");
                        searcherBios.Options.Timeout = TimeSpan.FromSeconds(1.5);
                        searcherBios.Options.ReturnImmediately = true;
                        foreach (var obj in searcherBios.Get())
                        {
                            snapshot.BiosVendor = obj["Manufacturer"]?.ToString()?.Trim() ?? "Generic";
                            snapshot.BiosVersion = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "1.0";
                            snapshot.BiosReleaseDate = obj["ReleaseDate"]?.ToString()?.Trim() ?? "Unknown";
                            break;
                        }

                        snapshot.Vendor = ClassifyVendor(snapshot.MotherboardManufacturer, snapshot.BiosVendor);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[BiosSafeEngine] WMI inspection warning: {ex.Message}");
                    }

                    // 4. Detect TPM Presence and Version (Safe Isolated WMI query)
                    try
                    {
                        using var tpmSearcher = new ManagementObjectSearcher(new ManagementScope(@"root\CIMV2\Security\MicrosoftTpm"), new ObjectQuery("SELECT SpecVersion, IsEnabled_InitialValue FROM Win32_Tpm"));
                        tpmSearcher.Options.Timeout = TimeSpan.FromSeconds(1.0);
                        tpmSearcher.Options.ReturnImmediately = true;
                        foreach (var obj in tpmSearcher.Get())
                        {
                            snapshot.IsTpmPresent = true;
                            snapshot.TpmVersion = obj["SpecVersion"]?.ToString()?.Trim() ?? "2.0";
                            break;
                        }
                    }
                    catch
                    {
                        snapshot.IsTpmPresent = false;
                        snapshot.TpmVersion = "Not Detected / Hidden";
                    }

                    // 5. Detect CPU Virtualization Enabled in Firmware (VT-x / AMD-V)
                    try
                    {
                        using var procSearcher = new ManagementObjectSearcher("SELECT VirtualizationFirmwareEnabled FROM Win32_Processor");
                        procSearcher.Options.Timeout = TimeSpan.FromSeconds(1.0);
                        procSearcher.Options.ReturnImmediately = true;
                        foreach (var obj in procSearcher.Get())
                        {
                            if (obj["VirtualizationFirmwareEnabled"] is bool virtEnabled)
                            {
                                snapshot.IsVirtualizationEnabledInFirmware = virtEnabled;
                            }
                            break;
                        }
                    }
                    catch
                    {
                        snapshot.IsVirtualizationEnabledInFirmware = false;
                    }

                    // 6. Evaluate Resizable BAR & Above 4G Decoding Readiness
                    EvaluateReBarReadiness(snapshot);

                    // 7. Check BitLocker State to Warn Before Firmware Setup Changes
                    try
                    {
                        using var bitlockerSearcher = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption", "SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter = 'C:'");
                        bitlockerSearcher.Options.Timeout = TimeSpan.FromSeconds(1.0);
                        bitlockerSearcher.Options.ReturnImmediately = true;
                        foreach (var obj in bitlockerSearcher.Get())
                        {
                            if (obj["ProtectionStatus"] is uint ps && ps == 1)
                            {
                                snapshot.IsBitLockerActive = true;
                                snapshot.BitLockerWarning = "BitLocker drive encryption is ACTIVE on volume C:. Back up your 48-digit recovery key before modifying firmware settings to avoid lockout.";
                            }
                            break;
                        }
                    }
                    catch { }

                    return snapshot;
                }, cts.Token);

                var completedTask = await Task.WhenAny(scanTask, Task.Delay(TimeSpan.FromSeconds(3.5), ct));
                if (completedTask == scanTask)
                {
                    _cachedSnapshot = await scanTask;
                    _lastScanTime = DateTime.UtcNow;
                    return _cachedSnapshot;
                }
                else
                {
                    Debug.WriteLine("[BiosSafeEngine] InspectFirmwareCapabilitiesAsync timed out; returning fallback snapshot.");
                    return _cachedSnapshot ?? CreateDefaultFallbackSnapshot();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BiosSafeEngine] InspectFirmwareCapabilitiesAsync error: {ex.Message}");
                return _cachedSnapshot ?? CreateDefaultFallbackSnapshot();
            }
            finally
            {
                _scanLock.Release();
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFirmwareType(out uint firmwareType);

        /// <summary>
        /// Determines whether the host platform is booted into native UEFI firmware mode (firmwareType == 2).
        /// Returns false for Legacy BIOS or indeterminate environments.
        /// </summary>
        public bool IsUefiFirmwareSupported()
        {
            try
            {
                if (GetFirmwareType(out uint fw))
                    return fw == 2;
            }
            catch { }
            return false;
        }

        private static FirmwareCapabilitySnapshot CreateDefaultFallbackSnapshot()
        {
            var bootMode = FirmwareBootMode.Unknown;
            try
            {
                if (GetFirmwareType(out uint fw))
                    bootMode = fw == 2 ? FirmwareBootMode.Uefi : (fw == 1 ? FirmwareBootMode.LegacyBios : FirmwareBootMode.Unknown);
            }
            catch { }

            return new FirmwareCapabilitySnapshot
            {
                BootMode = bootMode,
                IsSecureBootEnabled = false,
                IsTpmPresent = false,
                TpmVersion = "Unavailable (Firmware Query Failed)",
                IsVirtualizationEnabledInFirmware = false,
                Vendor = MotherboardVendor.Generic,
                MotherboardManufacturer = "Unavailable",
                MotherboardProduct = "Unavailable",
                BiosVendor = "Unavailable",
                BiosVersion = "Unavailable",
                BiosReleaseDate = "Unavailable",
                IsReBarSupportedByGpu = false,
                IsReBarActive = false,
                ReBarStatusSummary = "Telemetry Unavailable (WMI Query Timed Out or Restricted)"
            };
        }

        private MotherboardVendor ClassifyVendor(string mfg, string bios)
        {
            string combined = $"{mfg} {bios}".ToLowerInvariant();
            if (combined.Contains("asus") || combined.Contains("asustek")) return MotherboardVendor.Asus;
            if (combined.Contains("msi") || combined.Contains("micro-star")) return MotherboardVendor.Msi;
            if (combined.Contains("gigabyte")) return MotherboardVendor.Gigabyte;
            if (combined.Contains("asrock")) return MotherboardVendor.Asrock;
            if (combined.Contains("dell") || combined.Contains("alienware")) return MotherboardVendor.Dell;
            if (combined.Contains("hp") || combined.Contains("hewlett")) return MotherboardVendor.Hp;
            if (combined.Contains("lenovo")) return MotherboardVendor.Lenovo;
            return MotherboardVendor.Generic;
        }

        // ══════════════════════════════════════════════════════════════════════
        // CAPABILITY 2: AUTOMATED RESIZABLE BAR & ABOVE 4G DECODING VALIDATION
        // ══════════════════════════════════════════════════════════════════════

        private void EvaluateReBarReadiness(FirmwareCapabilitySnapshot snapshot)
        {
            var audit = BiosSafeAuditor.AuditReBarAndAbove4G();
            
            bool gpuSupportsReBar = audit.Adapters.Any(a => a.HardwareSupportsReBar);
            bool reBarActive = audit.Adapters.Any(a => 
                (!string.IsNullOrEmpty(a.OperationalBar1Size) && !a.OperationalBar1Size.StartsWith("0")) ||
                a.LargeMemoryRangeRegistryValue == true);

            snapshot.IsReBarSupportedByGpu = gpuSupportsReBar;
            snapshot.IsReBarActive = reBarActive;
            snapshot.ReBarStatusSummary = audit.PrimaryStatusSummary;
        }

        /// <summary>
        /// Generates vendor-specific UEFI setup instructions for Above 4G Decoding and Resizable BAR.
        /// </summary>
        public string GetReBarSetupInstructions(MotherboardVendor vendor)
        {
            return vendor switch
            {
                MotherboardVendor.Asus =>
                    "1. Reboot PC into UEFI (Del / F2).\n" +
                    "2. Press F7 to enter Advanced Mode.\n" +
                    "3. Go to: Advanced > PCI Subsystem Settings.\n" +
                    "4. Set 'Above 4G Decoding' to [Enabled].\n" +
                    "5. Set 'Re-Size BAR Support' to [Auto] or [Enabled].\n" +
                    "6. Press F10 to Save and Reboot.",

                MotherboardVendor.Msi =>
                    "1. Reboot PC into UEFI (Del).\n" +
                    "2. Press F7 to switch to Advanced Mode.\n" +
                    "3. Go to: Settings > Advanced > PCIe / PCI SubSystem Settings.\n" +
                    "4. Set 'Above 4G memory/Crypto Currency mining' to [Enabled].\n" +
                    "5. Set 'Re-Size BAR Support' to [Enabled].\n" +
                    "6. Press F10 to Save and Reboot.",

                MotherboardVendor.Gigabyte =>
                    "1. Reboot PC into UEFI (Del).\n" +
                    "2. Switch to Advanced Mode (F2).\n" +
                    "3. Go to: Settings > IO Ports.\n" +
                    "4. Set 'Above 4G Decoding' to [Enabled].\n" +
                    "5. Set 'Re-Size BAR Support' to [Auto].\n" +
                    "6. Press F10 to Save and Exit.",

                MotherboardVendor.Asrock =>
                    "1. Reboot PC into UEFI (Del / F2).\n" +
                    "2. Navigate to: Advanced > Chipset Configuration.\n" +
                    "3. Set 'Above 4G Decoding' to [Enabled].\n" +
                    "4. Set 'C.A.M. (Clever Access Memory)' to [Enabled].\n" +
                    "5. Press F10 to Save and Reboot.",

                MotherboardVendor.Dell =>
                    "1. Reboot PC into Dell/Alienware BIOS Setup (F2 / F12 -> BIOS Setup).\n" +
                    "2. Check Advanced / Performance Options > Resizable BAR / Above 4G Decoding (if exposed by OEM BIOS).\n" +
                    "3. Save & Exit.",

                MotherboardVendor.Hp =>
                    "1. Reboot PC into HP/OMEN BIOS Setup (F10).\n" +
                    "2. Check Advanced / PCIe Device Configuration > Resizable BAR Support (if exposed by OEM BIOS).\n" +
                    "3. Save & Exit.",

                MotherboardVendor.Lenovo =>
                    "1. Reboot PC into Lenovo/Legion UEFI Setup (F1 / F2 / Novo Key).\n" +
                    "2. Check Configuration / Devices > Above 4G Decoding & Re-Size BAR Support (if exposed by OEM BIOS).\n" +
                    "3. Press F10 to Save & Exit.",

                _ =>
                    "1. Reboot PC into UEFI Setup (Del or F2 during boot).\n" +
                    "2. Navigate to Advanced / PCIe / Chipset Configuration.\n" +
                    "3. Enable 'Above 4G Decoding'.\n" +
                    "4. Enable 'Resizable BAR' or 'Re-Size BAR Support'.\n" +
                    "5. Save changes (F10) and restart into Windows."
            };
        }

        // ══════════════════════════════════════════════════════════════════════
        // CAPABILITY 3: FIRMWARE GUIDANCE CARDS & ONE-CLICK DIRECT UEFI REBOOT
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Generates adaptive hardware-, firmware-, power-, and OEM-specific BIOS Safe items and read-only firmware guidance cards.
        /// Never writes raw UEFI/BIOS NVRAM variables directly; executable Windows actions are strictly bounded to reversible
        /// SetPowerSetting targets (PCIe ASPM AC Off, AHCI LPM Active on AC, S0ix Network Disconnect on Modern Standby).
        /// </summary>
        public Task<List<FirmwareGuidanceCard>> GenerateFirmwareGuidanceCardsAsync(CancellationToken ct = default)
            => GenerateFirmwareGuidanceCardsAsync(forceRescan: false, ct);

        public async Task<List<FirmwareGuidanceCard>> GenerateFirmwareGuidanceCardsAsync(bool forceRescan, CancellationToken ct = default)
        {
            var snap = await InspectFirmwareCapabilitiesAsync(forceRescan: forceRescan, ct).ConfigureAwait(false);
            var (profile, devCtx) = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: forceRescan);
            bool isAcPower = BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower();
            bool isLaptopEnv = profile.Hardware.Platform.IsLaptop.IsDetected && profile.Hardware.Platform.IsLaptop.Value;

            var modernStandbyAudit = BiosSafeAuditor.AuditModernStandby();
            var reBarAudit = BiosSafeAuditor.AuditReBarAndAbove4G();
            var memAudit = BiosSafeAuditor.AuditMemoryProfiles();
            var virtAudit = BiosSafeAuditor.AuditCpuVirtualization();
            var tpmAudit = BiosSafeAuditor.AuditTpmStatus();
            var msiAudit = BiosSafeAuditor.AuditPciInterruptMode();

            var cards = new List<FirmwareGuidanceCard>();

            // 1. Windows-Executable Safe PCIe ASPM (AC Power Only, excluded on Modern Standby S0ix laptops)
            int? aspmAc = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex(
                "501a4d13-42af-4429-9fd1-a8218c268e20",
                "ee12f906-d277-404b-b6da-e5fa1a576df5");
            bool s0ixPlatform = modernStandbyAudit.IsReady || (isLaptopEnv && devCtx.IsModernStandby);
            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "biossafe.pcie.aspm_ac_off",
                Title = "PCIe Link State Power Management (ASPM Off on AC)",
                Category = (s0ixPlatform || !isAcPower) ? "NOT_APPLICABLE" : "WINDOWS_ACTIVE",
                CurrentObservedState = aspmAc.HasValue ? (aspmAc.Value == 0 ? "0 (Off / Max Performance)" : $"{aspmAc.Value} (Power Saving)") : "Unsupported / Hidden by Firmware",
                TargetRecommendedState = "0",
                WhyRecommended = "Prevents PCIe Gen4/Gen5 GPU & NVMe L0s/L1 link exit latency stalls while plugged into AC power.",
                Evidence = $"AC={isAcPower}, ModernStandby={s0ixPlatform}, LiveIndex={(aspmAc?.ToString() ?? "N/A")}",
                WarningNotice = s0ixPlatform
                    ? "Excluded on Modern Standby (S0ix) laptops to preserve low-power sleep transitions."
                    : (!isAcPower ? "Deferred while running on battery (DC power preserved)." : null),
                UefiSetupPath = @"501A4D13-42AF-4429-9FD1-A8218C268E20|EE12F906-D277-404B-B6DA-E5FA1A576DF5",
                RiskLevel = "Safe",
                CanExecuteInWindows = !s0ixPlatform && isAcPower && aspmAc.HasValue && aspmAc.Value != 0,
                RequiresUefiReboot = false
            });

            // 2. Windows-Executable Storage AHCI/NVMe Link Power Management (Active on AC)
            int? lpmAc = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex(
                "0012ee47-9041-4b5d-9b77-535fba8b1442",
                "0b2d69d7-a2a1-449c-9680-f91c70521c60");
            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "biossafe.disk.ahci_lpm_ac_active",
                Title = "Storage AHCI / Link Power Management (Active on AC)",
                Category = !isAcPower ? "NOT_APPLICABLE" : "WINDOWS_ACTIVE",
                CurrentObservedState = lpmAc.HasValue ? (lpmAc.Value == 0 ? "0 (Active / Low Latency)" : $"{lpmAc.Value} (HIPM/DIPM Sleep)") : "Not Exposed by Controller",
                TargetRecommendedState = "0",
                WhyRecommended = "Keeps primary storage link active while on AC power to eliminate wake-from-slumber I/O stalls.",
                Evidence = $"AC={isAcPower}, LiveIndex={(lpmAc?.ToString() ?? "N/A")}",
                WarningNotice = !isAcPower ? "Deferred while on battery to protect portable battery endurance." : null,
                UefiSetupPath = @"0012EE47-9041-4B5D-9B77-535FBA8B1442|0B2D69D7-A2A1-449C-9680-F91C70521C60",
                RiskLevel = "Safe",
                CanExecuteInWindows = isAcPower && lpmAc.HasValue && lpmAc.Value != 0,
                RequiresUefiReboot = false
            });

            // 3. Modern Standby Network Disconnect (ONLY when S0ix is genuinely active)
            if (s0ixPlatform)
            {
                int? s0ixNet = BiosOptimizer.Core.V4.Tuning.SystemPerformanceOptimizer.QueryActivePowerSettingAcIndex(
                    "fea3413e-7e05-4911-9a71-700331f1c294",
                    "f15576e8-98b7-4186-b944-eafa664402d9");
                cards.Add(new FirmwareGuidanceCard
                {
                    SettingId = "biossafe.acpi.s0ix_network_disconnected",
                    Title = "Disconnect Network During Modern Standby (S0ix)",
                    Category = "WINDOWS_ACTIVE",
                    CurrentObservedState = s0ixNet.HasValue ? (s0ixNet.Value == 0 ? "0 (Disconnected)" : $"{s0ixNet.Value} (Network Connected)") : "Unsupported",
                    TargetRecommendedState = "0",
                    WhyRecommended = "Eliminates background Wi-Fi/NIC wake packets that drain battery and cause thermal throttling during S0ix sleep.",
                    Evidence = modernStandbyAudit.EvidenceSource,
                    UefiSetupPath = @"FEA3413E-7E05-4911-9A71-700331F1C294|F15576E8-98B7-4186-B944-EAFA664402D9",
                    RiskLevel = "Safe",
                    CanExecuteInWindows = s0ixNet.HasValue && s0ixNet.Value != 0,
                    RequiresUefiReboot = false
                });
            }

            // 4. UEFI Resizable BAR / Above 4G Decoding Guidance (Read-Only + Direct UEFI Setup Path)
            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "bios.guidance.resizable_bar",
                Title = "Resizable BAR (Re-Size BAR / Above 4G Decoding)",
                Category = snap.IsReBarActive ? "READ_ONLY_AUDIT" : (snap.BootMode == FirmwareBootMode.Uefi ? "FIRMWARE_CONFIGURABLE" : "UNSUPPORTED"),
                CurrentObservedState = snap.ReBarStatusSummary,
                TargetRecommendedState = snap.IsReBarSupportedByGpu ? "Enabled (Full BAR1 Mapping)" : "GPU / Chipset Support Not Detected",
                WhyRecommended = "Allows the CPU to map full dedicated VRAM directly over PCIe instead of a legacy 256 MB window.",
                Evidence = reBarAudit.EvidenceSource,
                WarningNotice = snap.BootMode != FirmwareBootMode.Uefi ? "Resizable BAR requires UEFI boot mode (CSM Disabled)." : null,
                UefiSetupPath = GetReBarSetupInstructions(snap.Vendor),
                RiskLevel = "Guidance",
                CanExecuteInWindows = false,
                RequiresUefiReboot = snap.BootMode == FirmwareBootMode.Uefi && snap.IsReBarSupportedByGpu && !snap.IsReBarActive
            });

            // 5. UEFI XMP / DOCP / EXPO Memory Profile Guidance
            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "bios.guidance.memory_xmp_expo",
                Title = "XMP / DOCP / EXPO High-Speed Memory Profile",
                Category = memAudit.IsReady ? "READ_ONLY_AUDIT" : "FIRMWARE_CONFIGURABLE",
                CurrentObservedState = memAudit.Status,
                TargetRecommendedState = memAudit.IsReady ? "Configured Above JEDEC Base Clock" : "Verify XMP / EXPO Profile in UEFI",
                WhyRecommended = memAudit.Recommendation,
                Evidence = memAudit.EvidenceSource,
                UefiSetupPath = $"{snap.MotherboardManufacturer} ({snap.MotherboardProduct}) > Overclocking / AI Tweaker > XMP / EXPO Profile",
                RiskLevel = "Guidance",
                CanExecuteInWindows = false,
                RequiresUefiReboot = !memAudit.IsReady && snap.BootMode == FirmwareBootMode.Uefi
            });

            // 6. Hardware Virtualization (VT-x / AMD-V) & PCIe MSI Read-Only Audits
            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "bios.audit.virtualization",
                Title = "CPU Hardware Virtualization (VT-x / SVM)",
                Category = virtAudit.IsReady ? "READ_ONLY_AUDIT" : "FIRMWARE_CONFIGURABLE",
                CurrentObservedState = virtAudit.Status,
                TargetRecommendedState = "Enabled in Firmware (Required for Smooth Android Emulators)",
                WhyRecommended = virtAudit.Recommendation,
                Evidence = virtAudit.EvidenceSource,
                UefiSetupPath = $"{snap.MotherboardManufacturer} > Advanced > CPU Configuration > Intel Virtualization / SVM Mode",
                RiskLevel = "Guidance",
                CanExecuteInWindows = false,
                RequiresUefiReboot = !virtAudit.IsReady && snap.BootMode == FirmwareBootMode.Uefi
            });

            cards.Add(new FirmwareGuidanceCard
            {
                SettingId = "bios.audit.security_posture",
                Title = "UEFI Boot, Secure Boot, TPM 2.0 & PCIe MSI Audit",
                Category = "READ_ONLY_AUDIT",
                CurrentObservedState = $"Boot={snap.BootMode}, SecureBoot={snap.IsSecureBootEnabled}, TPM={snap.TpmVersion}, MSI={msiAudit.Status}",
                TargetRecommendedState = "Informational Platform Health Check",
                WhyRecommended = "Read-only platform integrity & BitLocker safety check before any firmware change.",
                Evidence = $"{tpmAudit.EvidenceSource} | {msiAudit.EvidenceSource}",
                WarningNotice = snap.IsBitLockerActive ? snap.BitLockerWarning : null,
                RiskLevel = "Safe",
                CanExecuteInWindows = false,
                RequiresUefiReboot = false
            });

            return cards;
        }

        /// <summary>
        /// Privileged direct Windows-to-UEFI firmware reboot trigger.
        /// Reboots the machine directly into UEFI setup without requiring keyboard timing.
        /// </summary>
        public bool RequestDirectUefiReboot(out string message)
        {
            if (!IsUefiFirmwareSupported())
            {
                message = "Direct reboot to UEFI (/fw) is only supported on UEFI systems. Your system is booted in Legacy BIOS mode; access BIOS setup manually on reboot (press Del or F2).";
                return false;
            }

            try
            {
                // Save pending session state for post-reboot verification
                string appData = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.LocalAppData, "ErrorOptimizer");
                Directory.CreateDirectory(appData);
                string path = Path.Combine(appData, "pending_uefi_session.json");
                var sessionData = new
                {
                    SessionId = Guid.NewGuid().ToString(),
                    Timestamp = DateTime.UtcNow,
                    Actions = new[] { "XMP_EXPO", "RESIZABLE_BAR", "VIRTUALIZATION" },
                    ExpectedStatus = "Enabled"
                };
                File.WriteAllText(path, JsonSerializer.Serialize(sessionData));

                var psi = new ProcessStartInfo
                {
                    FileName = "shutdown.exe",
                    Arguments = "/r /fw /t 2",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using var p = Process.Start(psi);
                message = "Initiating direct restart into UEFI Firmware Settings in 2 seconds...";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Direct UEFI reboot request failed: {ex.Message}. Please restart manually and press Del or F2.";
                return false;
            }
        }
    }
}
