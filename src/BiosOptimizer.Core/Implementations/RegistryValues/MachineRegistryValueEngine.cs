using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using BiosOptimizer.Core.Common;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.RegistryValues
{
    public enum RegistryValueStatus
    {
        Recommended,
        AlreadyConfigured,
        RequiresRestart,
        VerificationRequired,
        NotApplicable,
        Failed
    }

    public class MachineRegistryValueItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Category { get; set; } = "Memory / Service Host";
        public string RegistryPath { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public RegistryValueKind ValueType { get; set; } = RegistryValueKind.DWord;
        public string Purpose { get; set; } = string.Empty;
        public string RiskLevel { get; set; } = "MEDIUM";
        public string HardwareEvidence { get; set; } = string.Empty;
        public string WhyApplicable { get; set; } = string.Empty;
        public string CurrentValueDisplay { get; set; } = "Unknown";
        public object? CurrentValueRaw { get; set; }
        public string CandidateValueDisplay { get; set; } = "Unknown";
        public object? CandidateValueRaw { get; set; }
        public string CandidateExplanation { get; set; } = string.Empty;
        public RegistryValueStatus Status { get; set; } = RegistryValueStatus.Recommended;
        public bool IsApplicable => Status != RegistryValueStatus.NotApplicable && Status != RegistryValueStatus.Failed;
        public bool IsHardwareCompatible => Status != RegistryValueStatus.NotApplicable;
        public bool RequiresRestart { get; set; } = true;
        public bool HasBackup { get; set; }
        public int BeforeSvchostCount { get; set; }
        public double BeforeSvchostMemoryMb { get; set; }
        public int AfterSvchostCount { get; set; }
        public double AfterSvchostMemoryMb { get; set; }
        public string Effectiveness { get; set; } = "UNKNOWN";
        public string StatusMessage { get; set; } = string.Empty;
        public int SvchostCount { get; set; }
        public double SvchostMemoryMb { get; set; }
        public double DetectedInstalledRamGb { get; set; }
        public double DetectedUsableRamGb { get; set; }
        public long RecommendedRamTierGb { get; set; }
        public long RecommendedSplitThresholdKb { get; set; }
        public long? CurrentSplitThresholdKb { get; set; }
        public bool HardwareDetectionAvailable { get; set; } = true;
        public string HardwareDetectionStatus { get; set; } = "DETECTED";
        public long? EligibleRamTierGb { get; set; }
        public List<RamTierOption> RamTierOptions { get; set; } = new();
    }

    public class RamTierOption
    {
        public long TierGb { get; set; }
        public string Label { get; set; } = string.Empty;
        public long ThresholdKb { get; set; }
        public string HexValue { get; set; } = string.Empty;
        public bool IsEligible { get; set; }
        public string EligibilityState { get; set; } = "INELIGIBLE";
        public string Reason { get; set; } = string.Empty;
    }

    public class RegistryValueSnapshot
    {
        public string ItemId { get; set; } = string.Empty;
        public string RegistryPath { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public object? OldValueRaw { get; set; }
        public object? NewValueRaw { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public double DetectedRamGb { get; set; }
        public int BeforeSvchostCount { get; set; }
        public double BeforeSvchostMemoryMb { get; set; }
        public int AfterSvchostCount { get; set; }
        public double AfterSvchostMemoryMb { get; set; }
        public bool IsPendingRestart { get; set; }
        public string Effectiveness { get; set; } = "UNKNOWN";
    }

    public class MachineRegistryValueEngine
    {
        private static readonly Lazy<MachineRegistryValueEngine> _lazy = new(() => new MachineRegistryValueEngine());
        public static MachineRegistryValueEngine Instance => _lazy.Value;

        private static Func<HardwareProfile> DefaultHardwareProvider => () => HardwareProfiler.GetQuickProfile(forceRefresh: true);
        private Func<HardwareProfile> _hardwareProfileProvider;

        private static string SnapshotDirectory => !string.IsNullOrWhiteSpace(SnapshotDirectoryOverrideForTests)
            ? SnapshotDirectoryOverrideForTests!
            : AppEnvironment.ResolveWritableDataDirectory("RegistryValues");

        private static string SnapshotFile => Path.Combine(SnapshotDirectory, "RegistryValueSnapshots.json");

        public static string? SnapshotDirectoryOverrideForTests { get; set; }
        public static Func<string, string, (bool KeyAccessible, object? Value, RegistryValueKind Kind)>? RegistryReadHookForTests { get; set; }
        public static Action<string, string, object?, RegistryValueKind>? RegistryWriteHookForTests { get; set; }
        public static Action<string, string>? RegistryDeleteHookForTests { get; set; }

        public static void ResetTestHooks()
        {
            SnapshotDirectoryOverrideForTests = null;
            RegistryReadHookForTests = null;
            RegistryWriteHookForTests = null;
            RegistryDeleteHookForTests = null;
        }

        private static bool TryReadHklmValue(string subKeyPath, string valName, out object? rawVal, out RegistryValueKind valKind)
        {
            if (RegistryReadHookForTests != null)
            {
                var (accessible, val, kind) = RegistryReadHookForTests(subKeyPath, valName);
                rawVal = val;
                valKind = kind;
                return accessible;
            }

            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, false);
            if (key == null)
            {
                rawVal = null;
                valKind = RegistryValueKind.Unknown;
                return false;
            }
            rawVal = key.GetValue(valName);
            valKind = rawVal != null ? key.GetValueKind(valName) : RegistryValueKind.Unknown;
            return true;
        }

        public static readonly long[] SupportedRamTiersGb = { 4L, 8L, 12L, 16L, 24L, 32L, 48L, 64L, 96L, 128L };

        private readonly Dictionary<long, uint> _ramToCandidateMapping = new()
        {
            { 4L,   0x00400000 }, // 4,194,304 KB
            { 8L,   0x00800000 }, // 8,388,608 KB
            { 12L,  0x00C00000 }, // 12,582,912 KB
            { 16L,  0x01000000 }, // 16,777,216 KB
            { 24L,  0x01800000 }, // 25,165,824 KB
            { 32L,  0x02000000 }, // 33,554,432 KB
            { 48L,  0x03000000 }, // 50,331,648 KB
            { 64L,  0x04000000 }, // 67,108,864 KB
            { 96L,  0x06000000 }, // 100,663,296 KB
            { 128L, 0x08000000 }  // 134,217,728 KB
        };

        public MachineRegistryValueEngine() : this(null)
        {
        }

        public MachineRegistryValueEngine(Func<HardwareProfile>? hardwareProfileProvider)
        {
            _hardwareProfileProvider = hardwareProfileProvider ?? DefaultHardwareProvider;
            try
            {
                if (!Directory.Exists(SnapshotDirectory))
                {
                    Directory.CreateDirectory(SnapshotDirectory);
                }
            }
            catch { }
        }

        public void SetHardwareProfileProvider(Func<HardwareProfile>? hardwareProfileProvider)
        {
            _hardwareProfileProvider = hardwareProfileProvider ?? DefaultHardwareProvider;
        }

        public bool TryResolveCurrentRamTier(out double detectedRamGb, out long eligibleTierGb, out uint thresholdDword, out string reason)
        {
            HardwareProfile? profile = null;
            try { profile = _hardwareProfileProvider(); } catch { profile = null; }
            return TryResolveDetectedRamTier(profile, out detectedRamGb, out eligibleTierGb, out thresholdDword, out reason);
        }

        public bool TryResolveDetectedRamTier(HardwareProfile? profile, out double detectedRamGb, out long eligibleTierGb, out uint thresholdDword, out string reason)
        {
            detectedRamGb = 0;
            eligibleTierGb = 0;
            thresholdDword = 0;

            if (profile == null)
            {
                reason = "HARDWARE DETECTION UNAVAILABLE — Hardware profile could not be retrieved.";
                return false;
            }

            double ramGb = profile.InstalledRamGb > 0 ? profile.InstalledRamGb : profile.RamTotalGb;
            if (ramGb <= 0 || double.IsNaN(ramGb) || double.IsInfinity(ramGb))
            {
                reason = "HARDWARE DETECTION UNAVAILABLE — Installed physical RAM capacity could not be detected.";
                return false;
            }

            if (profile.InstalledRamGb > 0 && profile.RamTotalGb > 0 && profile.RamTotalGb > profile.InstalledRamGb + 1.0)
            {
                reason = $"HARDWARE DETECTION UNAVAILABLE — Ambiguous RAM telemetry (Installed: {profile.InstalledRamGb:F1} GB, Total: {profile.RamTotalGb:F1} GB).";
                return false;
            }

            detectedRamGb = Math.Round(ramGb, 1);

            var matches = SupportedRamTiersGb.Where(t => Math.Abs(ramGb - t) <= 0.6).ToList();
            if (matches.Count != 1)
            {
                reason = $"HARDWARE DETECTION UNAVAILABLE — Detected physical RAM ({ramGb:F1} GB) is ambiguous or does not match an exact supported RAM tier.";
                return false;
            }

            eligibleTierGb = matches[0];
            thresholdDword = _ramToCandidateMapping[eligibleTierGb];
            reason = $"Matches detected {eligibleTierGb} GB installed physical RAM.";
            return true;
        }

        public List<RamTierOption> BuildRamTierOptions(long? eligibleTierGb, string statusReason)
        {
            var list = new List<RamTierOption>(SupportedRamTiersGb.Length);
            foreach (long tier in SupportedRamTiersGb)
            {
                uint dword = _ramToCandidateMapping[tier];
                bool eligible = eligibleTierGb.HasValue && tier == eligibleTierGb.Value;
                list.Add(new RamTierOption
                {
                    TierGb = tier,
                    Label = $"{tier} GB",
                    ThresholdKb = dword,
                    HexValue = $"0x{dword:X8}",
                    IsEligible = eligible,
                    EligibilityState = eligible ? "ELIGIBLE" : "INELIGIBLE",
                    Reason = eligible
                        ? $"ELIGIBLE — Matches detected {tier} GB physical RAM."
                        : eligibleTierGb.HasValue
                            ? $"INELIGIBLE — Selected RAM size must match installed physical RAM ({eligibleTierGb.Value} GB)."
                            : statusReason
                });
            }
            return list;
        }

        /// <summary>
        /// Scans and evaluates all machine-specific registry values according to physical hardware and active Windows state.
        /// </summary>
        public List<MachineRegistryValueItem> ScanAllValues()
        {
            HardwareProfile? profile = null;
            try { profile = _hardwareProfileProvider(); } catch { profile = null; }
            return ScanAllValues(profile);
        }

        public List<MachineRegistryValueItem> ScanAllValues(HardwareProfile? profile)
        {
            var effectiveProfile = profile ?? new HardwareProfile();
            var snapshots = LoadSnapshots();

            var items = new List<MachineRegistryValueItem>();

            // 1. SvcHostSplitThresholdInKB
            items.Add(EvaluateSvcHostSplitThreshold(profile, snapshots));

            // 2. Win32PrioritySeparation
            items.Add(EvaluateWin32PrioritySeparation(effectiveProfile, snapshots));

            // 3. SystemResponsiveness (MMCSS)
            items.Add(EvaluateSystemResponsiveness(effectiveProfile, snapshots));

            // 4. NetworkThrottlingIndex
            items.Add(EvaluateNetworkThrottling(effectiveProfile, snapshots));

            // 5. IoPageLockLimit
            items.Add(EvaluateIoPageLockLimit(profile, snapshots));

            return items;
        }

        // ── 1. SvcHost Split Threshold Evaluator ───────────────────────────
        private MachineRegistryValueItem EvaluateSvcHostSplitThreshold(HardwareProfile? profile, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            const string regSubKey = @"SYSTEM\CurrentControlSet\Control";
            const string valName = "SvcHostSplitThresholdInKB";
            const string itemId = "val.svchost.split_threshold";

            bool hwDetected = TryResolveDetectedRamTier(profile, out double ramGb, out long matchedTier, out uint candidateDword, out string tierReason);
            long candidateKb = hwDetected ? candidateDword : 0L;
            var tierOptions = BuildRamTierOptions(hwDetected ? matchedTier : null, tierReason);

            // Measure live svchost metrics
            var (svchostCount, svchostMemoryMb) = MeasureLiveSvchostMetrics();

            var item = new MachineRegistryValueItem
            {
                Id = itemId,
                Name = valName,
                DisplayName = "Service Host Process Splitting & Memory Threshold",
                Category = "Memory / Service Host",
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control",
                ValueName = valName,
                ValueType = RegistryValueKind.DWord,
                Purpose = "Configures the per-process memory threshold for Windows Service Host (svchost.exe). Allows systems with ample RAM to isolate background services for greater reliability and fault isolation, or group them on constrained systems to reduce overhead.",
                RiskLevel = "MEDIUM",
                HardwareEvidence = hwDetected
                    ? $"Installed RAM: {ramGb:F1} GB ({profile!.RamTotalGb:F1} GB Usable) | Active svchost count: {svchostCount} | Total svchost Memory: {svchostMemoryMb:F1} MB | Windows: {profile.WindowsVersion}"
                    : $"HARDWARE DETECTION UNAVAILABLE | Active svchost count: {svchostCount} | Total svchost Memory: {svchostMemoryMb:F1} MB",
                WhyApplicable = tierReason,
                CandidateValueDisplay = hwDetected ? $"0x{candidateDword:X8} ({candidateKb:N0} KB)" : "Unavailable",
                CandidateValueRaw = hwDetected ? candidateDword : null,
                CandidateExplanation = hwDetected
                    ? $"Hardware-locked candidate calculated strictly for detected {matchedTier} GB RAM ({candidateKb:N0} KB). Actual impact must be verified after Windows restart."
                    : tierReason,
                RequiresRestart = true,
                BeforeSvchostCount = svchostCount,
                BeforeSvchostMemoryMb = svchostMemoryMb,
                SvchostCount = svchostCount,
                SvchostMemoryMb = svchostMemoryMb,
                DetectedInstalledRamGb = ramGb,
                DetectedUsableRamGb = profile != null ? Math.Round(profile.RamTotalGb, 1) : 0,
                RecommendedRamTierGb = hwDetected ? matchedTier : 0,
                RecommendedSplitThresholdKb = candidateKb,
                HardwareDetectionAvailable = hwDetected,
                HardwareDetectionStatus = hwDetected ? "DETECTED" : "HARDWARE DETECTION UNAVAILABLE",
                EligibleRamTierGb = hwDetected ? matchedTier : null,
                RamTierOptions = tierOptions
            };

            // Read live registry value
            try
            {
                if (TryReadHklmValue(regSubKey, valName, out var raw, out _))
                {
                    if (raw != null)
                    {
                        item.CurrentValueRaw = raw;
                        long currentVal = Convert.ToInt64(raw);
                        item.CurrentSplitThresholdKb = currentVal;
                        item.CurrentValueDisplay = $"0x{currentVal:X8} ({currentVal:N0} KB)";

                        if (!hwDetected)
                        {
                            item.Status = RegistryValueStatus.NotApplicable;
                            item.StatusMessage = tierReason;
                        }
                        else if (currentVal == candidateDword)
                        {
                            item.Status = RegistryValueStatus.AlreadyConfigured;
                            item.StatusMessage = "Already configured to match detected physical RAM tier.";
                        }
                        else
                        {
                            item.Status = RegistryValueStatus.Recommended;
                            item.StatusMessage = $"Hardware-locked target for {matchedTier} GB RAM ready for application.";
                        }
                    }
                    else
                    {
                        // Default Windows 10/11 behavior without explicit value (usually defaults to 3.5GB threshold)
                        item.CurrentValueRaw = null;
                        item.CurrentValueDisplay = "0x00380000 (Default ~3,670,016 KB / Unset)";
                        if (!hwDetected)
                        {
                            item.Status = RegistryValueStatus.NotApplicable;
                            item.StatusMessage = tierReason;
                        }
                        else
                        {
                            item.Status = RegistryValueStatus.Recommended;
                            item.StatusMessage = "System is currently using default Windows service grouping.";
                        }
                    }
                }
                else
                {
                    item.Status = RegistryValueStatus.NotApplicable;
                    item.StatusMessage = "Registry control subkey inaccessible.";
                }
            }
            catch (Exception ex)
            {
                item.Status = RegistryValueStatus.Failed;
                item.StatusMessage = $"Error reading registry: {ex.Message}";
            }

            // Check snapshot state for pending restart / post-restart verification
            if (snapshots.TryGetValue(itemId, out var snap))
            {
                item.HasBackup = true;
                item.BeforeSvchostCount = snap.BeforeSvchostCount;
                item.BeforeSvchostMemoryMb = snap.BeforeSvchostMemoryMb;

                if (snap.IsPendingRestart)
                {
                    // Check if system restarted since snapshot timestamp
                    var bootTime = GetSystemBootTime();
                    if (bootTime > snap.Timestamp)
                    {
                        // Post-restart verification
                        snap.IsPendingRestart = false;
                        snap.AfterSvchostCount = svchostCount;
                        snap.AfterSvchostMemoryMb = svchostMemoryMb;

                        int deltaCount = svchostCount - snap.BeforeSvchostCount;
                        double deltaMem = svchostMemoryMb - snap.BeforeSvchostMemoryMb;

                        if (deltaMem < -5.0 || deltaCount < 0)
                        {
                            snap.Effectiveness = "IMPROVED";
                        }
                        else if (Math.Abs(deltaMem) <= 20.0 && Math.Abs(deltaCount) <= 3)
                        {
                            snap.Effectiveness = "NO MEASURABLE CHANGE";
                        }
                        else
                        {
                            snap.Effectiveness = "WORSE";
                        }

                        SaveSnapshot(snap);
                        item.Effectiveness = snap.Effectiveness;
                        item.AfterSvchostCount = svchostCount;
                        item.AfterSvchostMemoryMb = svchostMemoryMb;
                        item.Status = RegistryValueStatus.AlreadyConfigured;
                        item.StatusMessage = $"Verified post-restart. Result: {snap.Effectiveness} (Count: {snap.BeforeSvchostCount} → {svchostCount}, RAM: {snap.BeforeSvchostMemoryMb:F1} MB → {svchostMemoryMb:F1} MB)";
                    }
                    else
                    {
                        item.Status = RegistryValueStatus.RequiresRestart;
                        item.StatusMessage = "Value applied to Windows Registry. System restart required for Service Host regrouping to take effect.";
                    }
                }
                else if (snap.Effectiveness != "UNKNOWN")
                {
                    item.Effectiveness = snap.Effectiveness;
                    item.AfterSvchostCount = snap.AfterSvchostCount;
                    item.AfterSvchostMemoryMb = snap.AfterSvchostMemoryMb;
                }
            }

            return item;
        }

        // ── 2. Win32PrioritySeparation ─────────────────────────────────────
        private MachineRegistryValueItem EvaluateWin32PrioritySeparation(HardwareProfile profile, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            const string regSubKey = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
            const string valName = "Win32PrioritySeparation";
            const string itemId = "val.cpu.priority_separation";

            bool isLaptop = profile.IsBatteryPowered;
            uint candidateDword = 0x00000026u; // 0x26 (38) unified short variable quantum across desktop/mobile (reconciled with CPU.WIN32_PRIORITY_SEPARATION)
            string candidateDesc = "0x00000026 (Unified Short Variable Quantum for Responsive Foreground Scheduling)";

            var item = new MachineRegistryValueItem
            {
                Id = itemId,
                Name = valName,
                DisplayName = "CPU Thread Quantum & Foreground Scheduling",
                Category = "CPU Scheduling / Responsiveness",
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl",
                ValueName = valName,
                ValueType = RegistryValueKind.DWord,
                Purpose = "Defines how the Windows kernel allocates CPU execution quantum timeslices between active foreground applications and background threads.",
                RiskLevel = "LOW",
                HardwareEvidence = $"Machine Type: {(isLaptop ? "Mobile / Laptop" : "Desktop / Workstation")} | CPU Cores: {profile.CpuLogicalCores} | Power: {(profile.IsBatteryPowered ? "Battery" : "AC Connected")}",
                WhyApplicable = isLaptop ? "Configured for mobile thermal envelope & balanced quantum timeslices." : "Configured for maximum desktop responsiveness and minimal foreground input latency.",
                CandidateValueDisplay = candidateDesc,
                CandidateValueRaw = candidateDword,
                CandidateExplanation = "Tunes foreground quantum priority. Smoothly switches scheduling behavior without requiring kernel rebuilds.",
                RequiresRestart = false
            };

            ReadRegistryState(regSubKey, valName, candidateDword, item, snapshots);
            return item;
        }

        // ── 3. SystemResponsiveness ────────────────────────────────────────
        private MachineRegistryValueItem EvaluateSystemResponsiveness(HardwareProfile profile, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            const string regSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            const string valName = "SystemResponsiveness";
            const string itemId = "val.mmcss.system_responsiveness";

            uint candidateDword = 0x0000000Au; // Lowest documented effective setting: 10% reserved, 90% quota (values < 10 clamp to 20)
            string candidateDesc = "0x0000000A (10% Documented Background Reservation / 90% Multimedia Quota)";

            var item = new MachineRegistryValueItem
            {
                Id = itemId,
                Name = valName,
                DisplayName = "Multimedia Network & Background CPU Reservation",
                Category = "MMCSS / Multimedia Scheduling",
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                ValueName = valName,
                ValueType = RegistryValueKind.DWord,
                Purpose = "Controls the percentage of CPU execution time reserved by Windows for low-priority background tasks during gaming and multimedia playback.",
                RiskLevel = "LOW",
                HardwareEvidence = $"CPU Logical Cores: {profile.CpuLogicalCores} | Total RAM: {profile.RamTotalGb:F1} GB",
                WhyApplicable = "Windows default reserves 20% for background tasks. Setting 10 allocates up to 90% for multimedia and gaming while safely preserving background services.",
                CandidateValueDisplay = candidateDesc,
                CandidateValueRaw = candidateDword,
                CandidateExplanation = "Reduces micro-stutter by preventing background tasks from stealing cycles from priority gaming and rendering threads.",
                RequiresRestart = false
            };

            ReadRegistryState(regSubKey, valName, candidateDword, item, snapshots);
            return item;
        }

        // ── 4. NetworkThrottlingIndex ───────────────────────────────────────
        private MachineRegistryValueItem EvaluateNetworkThrottling(HardwareProfile profile, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            const string regSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            const string valName = "NetworkThrottlingIndex";
            const string itemId = "val.network.throttling_index";

            const uint candidateDword = 0xFFFFFFFFu; // Disabled throttling

            var item = new MachineRegistryValueItem
            {
                Id = itemId,
                Name = valName,
                DisplayName = "Network Packet Processing Throttling Index",
                Category = "Network / Multimedia Profile",
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                ValueName = valName,
                ValueType = RegistryValueKind.DWord,
                Purpose = "Disables non-multimedia network packet rate limiting during high-throughput network transfers and low-latency gaming.",
                RiskLevel = "LOW",
                HardwareEvidence = "Gigabit / High-Speed Network Subsystem",
                WhyApplicable = "Removes legacy 10-packet per millisecond throttling mechanism on modern network adapters.",
                CandidateValueDisplay = "0xFFFFFFFF (Throttling Disabled / Full Network Line Rate)",
                CandidateValueRaw = candidateDword,
                CandidateExplanation = "Ensures full line-rate throughput without synthetic packet coalescing delay.",
                RequiresRestart = false
            };

            ReadRegistryState(regSubKey, valName, candidateDword, item, snapshots);
            return item;
        }

        // ── 5. IoPageLockLimit ──────────────────────────────────────────────
        private MachineRegistryValueItem EvaluateIoPageLockLimit(HardwareProfile? profile, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            const string regSubKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
            const string valName = "IoPageLockLimit";
            const string itemId = "val.memory.io_page_lock_limit";

            double ramGb = profile == null ? 0 : (profile.InstalledRamGb > 0 ? profile.InstalledRamGb : profile.RamTotalGb);
            if (ramGb <= 0)
            {
                return new MachineRegistryValueItem
                {
                    Id = itemId,
                    Name = valName,
                    DisplayName = "Direct I/O Locked Page Buffer Limit",
                    Category = "Memory Management / I/O Buffering",
                    RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                    ValueName = valName,
                    ValueType = RegistryValueKind.DWord,
                    HardwareEvidence = "HARDWARE DETECTION UNAVAILABLE",
                    WhyApplicable = "HARDWARE DETECTION UNAVAILABLE — Physical RAM capacity could not be detected.",
                    CandidateValueDisplay = "Unavailable",
                    CandidateValueRaw = null,
                    Status = RegistryValueStatus.NotApplicable,
                    StatusMessage = "HARDWARE DETECTION UNAVAILABLE",
                    RequiresRestart = true,
                    HardwareDetectionAvailable = false,
                    HardwareDetectionStatus = "HARDWARE DETECTION UNAVAILABLE"
                };
            }

            uint candidateBytes = ramGb >= 15.0
                ? 536870912u // 512 MB cap on >=16 GB systems
                : ramGb >= 11.0
                    ? 402653184u // 384 MB on 12 GB systems
                    : 268435456u; // 256 MB on <=8 GB systems
            string candidateDesc = $"0x{candidateBytes:X8} ({candidateBytes / (1024 * 1024)} MB Buffer)";

            var item = new MachineRegistryValueItem
            {
                Id = itemId,
                Name = valName,
                DisplayName = "Direct I/O Locked Page Buffer Limit",
                Category = "Memory Management / I/O Buffering",
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                ValueName = valName,
                ValueType = RegistryValueKind.DWord,
                Purpose = "Deprecated NT I/O buffer hint; excluded fail-closed on modern Windows 10/11 storage stacks.",
                RiskLevel = "MEDIUM",
                HardwareEvidence = $"Installed Memory: {ramGb:F1} GB ({profile!.RamTotalGb:F1} GB Usable) | Storage: {profile.StorageType}",
                WhyApplicable = "Not Applicable (Fail-Closed): IoPageLockLimit is deprecated on modern Windows versions and ignored or counterproductive for NVMe transfers.",
                CandidateValueDisplay = "NOT APPLICABLE (Fail-Closed)",
                CandidateValueRaw = null,
                CandidateExplanation = "Deprecated on modern Windows 10/11.",
                Status = RegistryValueStatus.NotApplicable,
                StatusMessage = "NOT APPLICABLE (Fail-Closed)",
                RequiresRestart = true
            };

            return item;
        }

        // ── Helper: Read Registry State ─────────────────────────────────────
        private static void ReadRegistryState(string regSubKey, string valName, uint candidateDword, MachineRegistryValueItem item, Dictionary<string, RegistryValueSnapshot> snapshots)
        {
            try
            {
                if (TryReadHklmValue(regSubKey, valName, out var raw, out _))
                {
                    if (raw != null)
                    {
                        item.CurrentValueRaw = raw;
                        long currentVal = Convert.ToInt64(raw);
                        item.CurrentValueDisplay = $"0x{unchecked((uint)currentVal):X8} ({unchecked((uint)currentVal)})";

                        if (unchecked((uint)currentVal) == candidateDword)
                        {
                            item.Status = RegistryValueStatus.AlreadyConfigured;
                            item.StatusMessage = "Already matches recommended candidate.";
                        }
                        else
                        {
                            item.Status = RegistryValueStatus.Recommended;
                            item.StatusMessage = "Ready for machine-specific optimization.";
                        }
                    }
                    else
                    {
                        item.CurrentValueRaw = null;
                        item.CurrentValueDisplay = "Default / Unset";
                        item.Status = RegistryValueStatus.Recommended;
                        item.StatusMessage = "Value not explicitly set (Using Windows fallback default).";
                    }
                }
                else
                {
                    item.Status = RegistryValueStatus.NotApplicable;
                    item.StatusMessage = "Registry subkey does not exist on this Windows build.";
                }
            }
            catch (Exception ex)
            {
                item.Status = RegistryValueStatus.Failed;
                item.StatusMessage = $"Error reading registry: {ex.Message}";
            }

            if (snapshots.TryGetValue(item.Id, out var snap))
            {
                item.HasBackup = true;
                if (snap.IsPendingRestart && item.RequiresRestart)
                {
                    item.Status = RegistryValueStatus.RequiresRestart;
                    item.StatusMessage = "Value applied. Restart required for full effect.";
                }
            }
        }

        /// <summary>
        /// Applies a scanned registry item after revalidating live physical RAM and rejecting any mismatched tier or KB threshold.
        /// </summary>
        public bool ApplyRegistryValueWithSelection(
            string id,
            long? kbOverride,
            double? ramGbOverride,
            out MachineRegistryValueItem? appliedItem,
            out string message)
        {
            HardwareProfile? profile = null;
            try { profile = _hardwareProfileProvider(); } catch { profile = null; }

            appliedItem = ScanAllValues(profile).FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (appliedItem == null)
            {
                message = $"RAM registry entry '{id}' not found.";
                return false;
            }

            if (appliedItem.Id.Equals("val.svchost.split_threshold", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveDetectedRamTier(profile, out double physicalGb, out long eligibleTier, out uint authoritativeDword, out string resolveErr))
                {
                    appliedItem.Status = RegistryValueStatus.NotApplicable;
                    appliedItem.HardwareDetectionAvailable = false;
                    appliedItem.HardwareDetectionStatus = "HARDWARE DETECTION UNAVAILABLE";
                    message = resolveErr;
                    return false;
                }

                long authoritativeKb = authoritativeDword;

                if (ramGbOverride.HasValue)
                {
                    if (double.IsNaN(ramGbOverride.Value) || double.IsInfinity(ramGbOverride.Value) || Math.Abs(ramGbOverride.Value - eligibleTier) >= 0.01)
                    {
                        string cmp = ramGbOverride.Value > Math.Ceiling(physicalGb)
                            ? "exceeds detected physical RAM"
                            : "does not match detected physical RAM";
                        message = $"Selected RAM configuration ({ramGbOverride.Value:F0} GB) is INELIGIBLE — {cmp} ({physicalGb:F1} GB). Selected RAM size must match installed physical RAM ({eligibleTier} GB).";
                        return false;
                    }
                }

                if (kbOverride.HasValue && kbOverride.Value != authoritativeKb)
                {
                    double requestedGb = kbOverride.Value / (1024.0 * 1024.0);
                    string cmp = requestedGb > Math.Ceiling(physicalGb)
                        ? "exceeds detected physical RAM"
                        : "does not match detected physical RAM";
                    message = $"Requested SvcHostSplitThresholdInKB ({kbOverride.Value:N0} KB / {requestedGb:F0} GB) is INELIGIBLE — {cmp} ({physicalGb:F1} GB). Selected RAM size must match installed physical RAM ({eligibleTier} GB / {authoritativeKb:N0} KB).";
                    return false;
                }

                // Always compute target threshold strictly from the live detected physical RAM tier
                appliedItem.CandidateValueRaw = authoritativeDword;
                appliedItem.CandidateValueDisplay = $"0x{authoritativeDword:X8} ({authoritativeKb:N0} KB)";
                appliedItem.CandidateExplanation = $"Hardware-locked target calculated strictly for detected {eligibleTier} GB physical RAM ({authoritativeKb:N0} KB). Actual impact requires Windows restart.";
                appliedItem.RecommendedRamTierGb = eligibleTier;
                appliedItem.RecommendedSplitThresholdKb = authoritativeKb;
                appliedItem.EligibleRamTierGb = eligibleTier;
                appliedItem.HardwareDetectionAvailable = true;
                appliedItem.HardwareDetectionStatus = "DETECTED";
            }

            if (appliedItem.Status == RegistryValueStatus.NotApplicable)
            {
                message = string.IsNullOrWhiteSpace(appliedItem.WhyApplicable)
                    ? $"RAM registry entry '{id}' is not applicable on this host."
                    : appliedItem.WhyApplicable;
                return false;
            }

            if (appliedItem.CurrentValueRaw != null && appliedItem.CandidateValueRaw != null)
            {
                try
                {
                    if (Convert.ToInt64(appliedItem.CurrentValueRaw) == Convert.ToInt64(appliedItem.CandidateValueRaw))
                    {
                        appliedItem.Status = RegistryValueStatus.AlreadyConfigured;
                        message = "Setting is already configured to optimal threshold.";
                        return true;
                    }
                }
                catch { }
            }

            bool ok = ApplyRegistryValue(appliedItem, out message);
            if (ok && appliedItem.CurrentValueRaw != null)
            {
                try { appliedItem.CurrentSplitThresholdKb = Convert.ToInt64(appliedItem.CurrentValueRaw); } catch { }
            }
            return ok;
        }

        // ── Apply Value with Real Registry Write & Backup ───────────────────
        public bool ApplyRegistryValue(MachineRegistryValueItem item, out string message)
            => ApplyRegistryValueCore(item, acquireLock: true, out message);

        internal bool ApplyRegistryValueCore(MachineRegistryValueItem item, bool acquireLock, out string message)
        {
            if (item == null || item.CandidateValueRaw == null)
            {
                message = "Invalid registry item or candidate value.";
                return false;
            }
            if (item.Status == RegistryValueStatus.NotApplicable)
            {
                message = string.IsNullOrWhiteSpace(item.WhyApplicable)
                    ? "Registry entry is not applicable on this host."
                    : item.WhyApplicable;
                return false;
            }

            if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsRegressiveRegistryWrite(
                    $@"{item.RegistryPath}\{item.ValueName}",
                    item.CandidateValueRaw?.ToString(),
                    out string regGuardErr))
            {
                message = regGuardErr;
                return false;
            }

            HardwareProfile? liveProfile = null;
            try { liveProfile = _hardwareProfileProvider(); } catch { liveProfile = null; }
            double detectedRamForSnapshot = 0;

            if (item.Id.Equals("val.svchost.split_threshold", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveDetectedRamTier(liveProfile, out double physicalGb, out long eligibleTier, out uint authoritativeDword, out string resolveErr))
                {
                    message = resolveErr;
                    return false;
                }
                detectedRamForSnapshot = physicalGb;
                long candidateVal = Convert.ToInt64(item.CandidateValueRaw);
                if (candidateVal != authoritativeDword)
                {
                    double requestedGb = candidateVal / (1024.0 * 1024.0);
                    string cmp = requestedGb > Math.Ceiling(physicalGb)
                        ? "exceeds detected physical RAM"
                        : "does not match detected physical RAM";
                    message = $"Target SvcHostSplitThresholdInKB (0x{candidateVal:X8}) is INELIGIBLE — {cmp} ({physicalGb:F1} GB). Selected RAM size must match installed physical RAM ({eligibleTier} GB).";
                    return false;
                }
            }
            else if (liveProfile != null)
            {
                detectedRamForSnapshot = liveProfile.InstalledRamGb > 0 ? liveProfile.InstalledRamGb : liveProfile.RamTotalGb;
            }

            string subKeyPath = item.RegistryPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);
            string canonicalLockTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
                "SetRegistryValue", $@"{item.RegistryPath}\{item.ValueName}");
            using var targetLease = acquireLock
                ? BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(canonicalLockTarget, TimeSpan.FromSeconds(5))
                : null;
            if (acquireLock && targetLease == null)
            {
                message = $"Execution lock timeout for authoritative target '{canonicalLockTarget}'.";
                return false;
            }

            try
            {
                // 1. Capture baseline metrics
                var (svchostCount, svchostMemoryMb) = MeasureLiveSvchostMetrics();

                // 2. Open key & read current value for backup
                TryReadHklmValue(subKeyPath, item.ValueName, out var currentVal, out _);

                // 3. Create Backup Snapshot before modifying
                var snapshot = new RegistryValueSnapshot
                {
                    ItemId = item.Id,
                    RegistryPath = item.RegistryPath,
                    ValueName = item.ValueName,
                    OldValueRaw = currentVal,
                    NewValueRaw = item.CandidateValueRaw,
                    Timestamp = DateTime.UtcNow,
                    DetectedRamGb = detectedRamForSnapshot,
                    BeforeSvchostCount = svchostCount,
                    BeforeSvchostMemoryMb = svchostMemoryMb,
                    IsPendingRestart = item.RequiresRestart,
                    Effectiveness = "UNKNOWN"
                };

                SaveSnapshot(snapshot);

                object boxedTarget = item.CandidateValueRaw is uint uTarget
                    ? unchecked((int)uTarget)
                    : (item.CandidateValueRaw is int iTarget ? iTarget : item.CandidateValueRaw);
                var writeKind = item.CandidateValueRaw is uint or int ? RegistryValueKind.DWord : item.ValueType;

                // 4. Real or Hooked Registry Write
                if (RegistryWriteHookForTests != null)
                {
                    RegistryWriteHookForTests(subKeyPath, item.ValueName, boxedTarget, writeKind);
                }
                else
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("machine registry write");
                    using var writeKey = baseKey.CreateSubKey(subKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree);
                    if (writeKey == null)
                    {
                        message = "Failed to open or create registry subkey with write permissions.";
                        return false;
                    }
                    writeKey.SetValue(item.ValueName, boxedTarget, writeKind);
                }

                // 5. Immediate Readback Verification
                if (!TryReadHklmValue(subKeyPath, item.ValueName, out var readback, out var actualKind) || readback == null)
                {
                    message = "Readback failed: value was not found in registry after write.";
                    return false;
                }

                if (actualKind != item.ValueType &&
                    !(item.CandidateValueRaw is uint or int && actualKind == RegistryValueKind.DWord))
                {
                    message = $"Readback type mismatch: expected {item.ValueType}, read {actualKind}.";
                    return false;
                }

                long writtenVal = Convert.ToInt64(readback);
                long targetVal = Convert.ToInt64(item.CandidateValueRaw);

                bool valuesEqual = writeKind == RegistryValueKind.DWord
                    ? unchecked((uint)writtenVal) == unchecked((uint)targetVal)
                    : writtenVal == targetVal;

                if (!valuesEqual)
                {
                    message = $"Readback verification failed: Expected 0x{targetVal:X}, but read 0x{writtenVal:X}.";
                    return false;
                }

                item.HasBackup = true;
                item.CurrentValueRaw = item.CandidateValueRaw;
                item.CurrentValueDisplay = item.CandidateValueDisplay;

                if (item.RequiresRestart)
                {
                    item.Status = RegistryValueStatus.RequiresRestart;
                    message = "Registry value successfully written and verified. Windows restart required for full effect.";
                }
                else
                {
                    item.Status = RegistryValueStatus.AlreadyConfigured;
                    message = "Registry value successfully applied and verified live.";
                }

                return true;
            }
            catch (UnauthorizedAccessException)
            {
                message = "Access denied. Administrator privileges required to write to HKEY_LOCAL_MACHINE.";
                return false;
            }
            catch (Exception ex)
            {
                message = $"Error applying registry value: {ex.Message}";
                return false;
            }
        }

        // ── Rollback Previous Value ─────────────────────────────────────────
        public bool RollbackRegistryValue(MachineRegistryValueItem item, out string message)
        {
            if (item == null)
            {
                message = "Invalid item.";
                return false;
            }

            if (item.Id.Equals("val.svchost.split_threshold", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryResolveCurrentRamTier(out _, out _, out _, out string resolveErr))
                {
                    message = resolveErr;
                    return false;
                }
            }

            var snapshots = LoadSnapshots();
            if (!snapshots.TryGetValue(item.Id, out var snapshot))
            {
                message = "No previous backup snapshot found for this registry item.";
                return false;
            }

            string subKeyPath = item.RegistryPath.Replace(@"HKLM\", "", StringComparison.OrdinalIgnoreCase);
            string canonicalLockTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
                "SetRegistryValue", $@"{item.RegistryPath}\{item.ValueName}");
            using var targetLease = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(canonicalLockTarget, TimeSpan.FromSeconds(5));
            if (targetLease == null)
            {
                message = $"Execution lock timeout for authoritative target '{canonicalLockTarget}'.";
                return false;
            }

            try
            {
                if (snapshot.OldValueRaw != null)
                {
                    object valToWrite;
                    if (snapshot.OldValueRaw is JsonElement elem)
                    {
                        if (item.ValueType == RegistryValueKind.DWord && elem.TryGetInt32(out int intVal))
                            valToWrite = intVal;
                        else if (item.ValueType == RegistryValueKind.DWord && elem.TryGetUInt32(out uint uintVal))
                            valToWrite = unchecked((int)uintVal);
                        else if (item.ValueType == RegistryValueKind.QWord && elem.TryGetInt64(out long longVal))
                            valToWrite = longVal;
                        else
                            valToWrite = elem.GetString() ?? "";
                    }
                    else if (snapshot.OldValueRaw is uint u)
                    {
                        valToWrite = unchecked((int)u);
                    }
                    else
                    {
                        valToWrite = snapshot.OldValueRaw;
                    }

                    if (RegistryWriteHookForTests != null)
                    {
                        RegistryWriteHookForTests(subKeyPath, item.ValueName, valToWrite, item.ValueType);
                    }
                    else
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                        BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("machine registry restore");
                        using var writeKey = baseKey.CreateSubKey(subKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree);
                        if (writeKey == null)
                        {
                            message = "Failed to open registry subkey for writing.";
                            return false;
                        }
                        writeKey.SetValue(item.ValueName, valToWrite, item.ValueType);
                    }
                }
                else
                {
                    if (RegistryDeleteHookForTests != null)
                    {
                        RegistryDeleteHookForTests(subKeyPath, item.ValueName);
                    }
                    else
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                        BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation("machine registry restore");
                        using var writeKey = baseKey.CreateSubKey(subKeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree);
                        if (writeKey == null)
                        {
                            message = "Failed to open registry subkey for writing.";
                            return false;
                        }
                        // Value was originally not set; delete it to restore original state
                        writeKey.DeleteValue(item.ValueName, false);
                    }
                }

                // Verify readback against expected original state before declaring success
                TryReadHklmValue(subKeyPath, item.ValueName, out var readback, out _);
                item.CurrentValueRaw = readback;
                item.CurrentValueDisplay = readback != null ? $"0x{Convert.ToInt64(readback):X8}" : "Default / Unset";

                bool matchesBaseline;
                if (snapshot.OldValueRaw == null)
                {
                    matchesBaseline = readback == null;
                }
                else if (item.ValueType == RegistryValueKind.DWord)
                {
                    long expectedDword = snapshot.OldValueRaw is JsonElement je
                        ? (je.TryGetInt64(out long jl) ? jl : Convert.ToInt64(je.ToString()))
                        : Convert.ToInt64(snapshot.OldValueRaw);
                    matchesBaseline = readback != null && (uint)Convert.ToInt64(readback) == (uint)expectedDword;
                }
                else
                {
                    string expectedStr = snapshot.OldValueRaw is JsonElement je
                        ? (je.GetString() ?? je.ToString())
                        : snapshot.OldValueRaw.ToString() ?? string.Empty;
                    matchesBaseline = string.Equals(readback?.ToString(), expectedStr, StringComparison.Ordinal);
                }

                if (!matchesBaseline)
                {
                    message = $"Rollback verification failed: read back '{readback ?? "Unset"}' for '{item.ValueName}'.";
                    return false;
                }

                snapshot.IsPendingRestart = false;
                snapshot.Effectiveness = "ROLLED_BACK";
                SaveSnapshot(snapshot);

                item.Status = RegistryValueStatus.Recommended;
                message = "Successfully rolled back registry value to previous backup state.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Rollback failed: {ex.Message}";
                return false;
            }
        }

        // ── Snapshot Retrieval Helper ─────────────────────────────────────────
        public RegistryValueSnapshot? GetSnapshot(string itemId)
        {
            var snapshots = LoadSnapshots();
            return snapshots.TryGetValue(itemId, out var s) ? s : null;
        }

        // ── RAM Nearest Supported Tier Calculator ───────────────────────────
        public static long CalculateNearestRamTier(double detectedRamGb, out string reason)
        {
            long[] supportedTiers = { 4, 8, 12, 16, 24, 32, 48, 64, 96, 128 };

            // Exact or within 0.5 GB match
            foreach (var tier in supportedTiers)
            {
                if (Math.Abs(detectedRamGb - tier) <= 0.6)
                {
                    reason = $"Matches validated {tier} GB RAM profile.";
                    return tier;
                }
            }

            // Intermediate RAM: Find nearest supported tier (prioritizing higher tier on tie)
            long nearest = supportedTiers.OrderBy(t => Math.Abs(t - detectedRamGb)).ThenByDescending(t => t).First();
            reason = $"Nearest validated candidate for detected {detectedRamGb:F1} GB RAM configuration.";
            return nearest;
        }

        // ── Measure Live Svchost Metrics ───────────────────────────────────
        public static (int processCount, double totalMemoryMb) MeasureLiveSvchostMetrics()
        {
            try
            {
                var processes = Process.GetProcessesByName("svchost");
                int count = processes.Length;
                long totalBytes = 0;
                foreach (var p in processes)
                {
                    using (p)
                    {
                        try
                        {
                            totalBytes += p.WorkingSet64;
                        }
                        catch { }
                    }
                }

                double memoryMb = totalBytes / (1024.0 * 1024.0);
                return (count, memoryMb);
            }
            catch
            {
                return (0, 0.0);
            }
        }

        private static DateTime GetSystemBootTime()
        {
            try
            {
                return DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64);
            }
            catch
            {
                return DateTime.UtcNow.AddDays(-1);
            }
        }

        // ── Snapshot Persistence ───────────────────────────────────────────
        private static Dictionary<string, RegistryValueSnapshot> LoadSnapshots()
        {
            var map = new Dictionary<string, RegistryValueSnapshot>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SnapshotFile))
                {
                    string json = File.ReadAllText(SnapshotFile);
                    var list = JsonSerializer.Deserialize<List<RegistryValueSnapshot>>(json);
                    if (list != null)
                    {
                        foreach (var s in list)
                        {
                            map[s.ItemId] = s;
                        }
                    }
                }
            }
            catch { }
            return map;
        }

        private static void SaveSnapshot(RegistryValueSnapshot snapshot)
        {
            try
            {
                Directory.CreateDirectory(SnapshotDirectory);
                var map = LoadSnapshots();
                map[snapshot.ItemId] = snapshot;
                string json = JsonSerializer.Serialize(map.Values.ToList(), new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SnapshotFile, json);
            }
            catch { }
        }
    }
}
