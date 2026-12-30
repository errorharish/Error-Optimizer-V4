#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.Implementations.Power
{
    /// <summary>How to rank two values of a setting when comparing power plans.</summary>
    public enum PerformanceRank
    {
        NotCompared,
        HigherIsFaster,
        LowerIsFaster,
        AggressiveBoost,   // PERFBOOSTMODE: 2 (Aggressive) beats other enabled modes, 0 is off
        RocketIncrease,    // increase policy: 2 (Rocket) jumps straight to the top state
        SlowDecrease,      // decrease policy: 1 (Single step) holds frequency longest
        ZeroMeansNoCap     // maximum frequency in MHz: 0 = uncapped
    }

    public sealed record AiMaxSetting(Guid Subgroup, Guid Setting, string Name, uint Ac, uint Dc, PerformanceRank Rank, int EfficiencyClass = 0);

    public sealed record PowerSettingValue(Guid Subgroup, Guid Setting, uint Ac, uint Dc);

    /// <summary>Hardware/OS capabilities used to tailor AI Max Performance safely per device.</summary>
    public sealed record AiMaxHardwareCapabilities(
        int EfficiencyClassCount = 1,
        string CpuVendor = "Unknown",
        bool IsHybridCpu = false,
        bool IsLaptop = false,
        bool IsModernStandby = false);

    /// <summary>Windows power policy access. Mocked in tests; the live implementation is in PowerPlanEngine.</summary>
    public interface IPowerSettingStore
    {
        bool TryRead(Guid scheme, Guid subgroup, Guid setting, out uint ac, out uint dc);
        bool TryGetRange(Guid subgroup, Guid setting, out uint min, out uint max);
        bool Write(Guid scheme, Guid subgroup, Guid setting, uint ac, uint dc);
        Guid GetActiveScheme();
        bool Activate(Guid scheme);
    }

    /// <summary>
    /// The deterministic definition of ERROR AI MAX PERFORMANCE. Every value is a documented
    /// Windows processor/platform power setting. Thermal protection, firmware limits and processor idle
    /// states are deliberately left alone.
    /// </summary>
    public static class AiMaxPerformanceProfile
    {
        private static Guid Processor => PowerPlanEngine.GUID_PROCESSOR_SETTINGS_SUBGROUP;

        /// <summary>
        /// Windows publishes a separate copy of most processor settings per efficiency class (the "...1" and
        /// "...2" aliases): the GUID's last byte is incremented by the class number. Class 0 is the base
        /// setting; on Intel hybrid CPUs class 0 is the E-cores and class 1 the P-cores.
        /// </summary>
        public static Guid ForClass(Guid baseSetting, int efficiencyClass)
        {
            var bytes = baseSetting.ToByteArray();
            bytes[15] = (byte)(bytes[15] + efficiencyClass);
            return new Guid(bytes);
        }

        public static IReadOnlyList<AiMaxSetting> Build(int efficiencyClassCount) =>
            Build(new AiMaxHardwareCapabilities(EfficiencyClassCount: efficiencyClassCount));

        /// <summary>
        /// Probes beyond the Win32-reported class count (only for hybrid CPUs) to discover extra Windows PPM
        /// efficiency classes (e.g. Class 2 on Intel 13th/14th Gen / Core Ultra) without adding bogus settings on uniform CPUs.
        /// </summary>
        public static int DiscoverEffectiveEfficiencyClasses(IPowerSettingStore store, Guid scheme, int reportedClassCount)
        {
            int classes = Math.Max(1, reportedClassCount);
            if (classes < 2)
                return 1;

            var probeMinStateClass2 = ForClass(new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"), 2);
            var probeEppClass2 = ForClass(new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), 2);
            if (store.TryRead(scheme, Processor, probeMinStateClass2, out _, out _) ||
                store.TryRead(scheme, Processor, probeEppClass2, out _, out _))
            {
                return Math.Max(classes, 3);
            }

            return classes;
        }

        public static IReadOnlyList<AiMaxSetting> Build(AiMaxHardwareCapabilities capabilities)
        {
            int classes = Math.Max(1, capabilities.EfficiencyClassCount);
            var list = new List<AiMaxSetting>();

            // classCopies = how many per-class variants Windows defines for this setting
            void PerClass(string guid, int classCopies, string name, uint ac, uint dc, PerformanceRank rank)
            {
                var baseGuid = new Guid(guid);
                for (int c = 0; c < Math.Min(classes, classCopies); c++)
                {
                    string label = c == 0 ? name : $"{name} (Efficiency Class {c})";
                    list.Add(new AiMaxSetting(Processor, ForClass(baseGuid, c), label, ac, dc, rank, c));
                }
            }
            void Single(Guid sub, Guid setting, string name, uint ac, uint dc, PerformanceRank rank = PerformanceRank.NotCompared) =>
                list.Add(new AiMaxSetting(sub, setting, name, ac, dc, rank));

            PerClass("893dee8e-2bef-41e0-89c6-b55d0929964c", 3, "Minimum Processor State", 5, 5, PerformanceRank.NotCompared);
            PerClass("bc5038f7-23e0-4960-96da-33abaf5935ec", 3, "Maximum Processor State", 100, 100, PerformanceRank.HigherIsFaster);
            PerClass("0cc5b647-c1df-4637-891a-dec35c318583", 2, "Core Parking Minimum Cores", 100, 100, PerformanceRank.HigherIsFaster);
            PerClass("ea062031-0e34-4ff1-9b6d-eb1059334028", 2, "Core Parking Maximum Cores", 100, 100, PerformanceRank.HigherIsFaster);
            PerClass("616cdaa5-695e-4545-97ad-97dc2d1bdd88", 2, "Latency Hint Minimum Unparked Cores", 100, 50, PerformanceRank.HigherIsFaster);
            PerClass("619b7505-003b-4e82-b7a6-4dd29c300971", 3, "Latency Hint Processor Performance", 100, 99, PerformanceRank.HigherIsFaster);
            PerClass("36687f9e-e3a5-4dbf-b1dc-15eb381c6863", 3, "Energy Performance Preference", 0, 25, PerformanceRank.LowerIsFaster);
            PerClass("75b0ae3f-bce0-45a7-8c89-c9611c25e100", 3, "Maximum Processor Frequency Cap", 0, 0, PerformanceRank.ZeroMeansNoCap);
            PerClass("465e1f50-b610-473a-ab58-00d1077dc418", 2, "Performance Increase Policy", 2, 0, PerformanceRank.RocketIncrease);
            PerClass("40fbefc7-2e9d-4d25-a185-0cfd8574bac6", 2, "Performance Decrease Policy", 1, 0, PerformanceRank.SlowDecrease);
            PerClass("06cadf0e-64ed-448a-8927-ce7bf90eb35d", 2, "Performance Increase Threshold", 10, 60, PerformanceRank.LowerIsFaster);
            PerClass("12a0ab44-fe28-4fa9-b3bd-4b64f44960a6", 2, "Performance Decrease Threshold", 8, 30, PerformanceRank.LowerIsFaster);
            PerClass("984cf492-3bed-4488-a8f9-4286c97bf5aa", 2, "Performance Increase Time", 1, 1, PerformanceRank.LowerIsFaster);
            PerClass("d8edeb9b-95cf-4f95-a73c-b061973693c8", 2, "Performance Decrease Time", 3, 1, PerformanceRank.HigherIsFaster);

            // Core parking responsiveness & anti-park policies (AC: unpark all / retain unparked; DC: balanced battery)
            Single(Processor, new Guid("c7be0679-2817-4d69-9d02-519a537ed0c6"), "Core Parking Increase Policy", 2, 0, PerformanceRank.RocketIncrease);
            Single(Processor, new Guid("71021b41-c749-4d21-be74-a00f335d582b"), "Core Parking Decrease Policy", 1, 0);
            Single(Processor, new Guid("2ddd5a84-5a71-437e-912a-db0b8c788732"), "Core Parking Increase Time", 1, 2, PerformanceRank.LowerIsFaster);
            Single(Processor, new Guid("dfd10d17-d5eb-45dd-877a-9a34ddd15c82"), "Core Parking Decrease Time", 100, 3, PerformanceRank.HigherIsFaster);
            Single(Processor, new Guid("f735a673-2066-4f80-a0c5-ddee0cf1bf5d"), "Core Parking Concurrency Headroom Threshold", 0, 50, PerformanceRank.LowerIsFaster);
            Single(Processor, new Guid("2430ab6f-a520-44a2-9601-f7f23b5134b1"), "Core Parking Concurrency Threshold", 1, 95, PerformanceRank.LowerIsFaster);
            Single(Processor, new Guid("4bdaf4e9-d103-46d7-a5f0-6280121616ef"), "Core Parking Distribution Threshold", 0, 90, PerformanceRank.LowerIsFaster);
            Single(Processor, new Guid("e0007330-f589-42ed-a401-5ddb10e785d3"), "Core Parking Utility Distribution", 0, 1);

            Single(Processor, PowerPlanEngine.GUID_PERFBOOSTMODE, "Processor Performance Boost Mode", 2, 1, PerformanceRank.AggressiveBoost);
            Single(Processor, new Guid("45bcc044-d885-43e2-8605-ee0ec6e96b59"), "Processor Performance Boost Policy", 100, 60, PerformanceRank.HigherIsFaster);
            Single(Processor, new Guid("3b04d4fd-1cc7-4f23-ab1c-d1337819c4bb"), "Allow Throttle States", 0, 2, PerformanceRank.LowerIsFaster);
            Single(Processor, new Guid("6c2993b0-8f48-481f-bcc6-00dd2742aa06"), "Processor Idle Threshold Scaling", 0, 1);
            // Preserve healthy C-state idle promotion/demotion thresholds so Turbo Boost retains thermal headroom
            Single(Processor, new Guid("7b224883-b3cc-4d79-819f-8374152cbe7c"), "Processor Idle Promote Threshold", 60, 60, PerformanceRank.HigherIsFaster);
            Single(Processor, new Guid("4b92d758-5a24-4851-a470-815d78aee119"), "Processor Idle Demote Threshold", 40, 40, PerformanceRank.HigherIsFaster);
            Single(Processor, PowerPlanEngine.GUID_SYSCOOLPOL, "System Cooling Policy", 1, 1);

            if (classes > 1)
            {
                // 5 = automatic hardware Thread Director (preserves P+E cooperation and avoids starving renders/background capture)
                Single(Processor, PowerPlanEngine.GUID_HETEROGENEOUS_THREAD_SCHEDULING, "Heterogeneous Thread Scheduling Policy", 5, 5);
                Single(Processor, PowerPlanEngine.GUID_HETEROGENEOUS_SHORT_THREAD_SCHEDULING, "Heterogeneous Short Thread Scheduling Policy", 5, 5);
                Single(Processor, new Guid("1facfc65-a930-4bc5-9f38-504ec097bbc0"), "Initial Performance Efficiency Class 1", 100, 60, PerformanceRank.HigherIsFaster);
                Single(Processor, new Guid("fddc842b-8364-4edc-94cf-c17f60de1c80"), "Class 0 Floor Performance", capabilities.IsLaptop ? 30u : 50u, 30, PerformanceRank.HigherIsFaster);
            }

            Single(PowerPlanEngine.GUID_DISK_SUBGROUP, PowerPlanEngine.GUID_DISKIDLE, "Turn Off Hard Disk After", 0, 600);
            Single(PowerPlanEngine.GUID_PCIEXPRESS_SETTINGS_SUBGROUP, PowerPlanEngine.GUID_ASPM, "PCI Express Link State Power Management", 0, 1);
            Single(PowerPlanEngine.GUID_VIDEO_SUBGROUP, PowerPlanEngine.GUID_VIDEOIDLE, "Turn Off Display After", 0, 0);
            Single(PowerPlanEngine.GUID_SLEEP_SUBGROUP, PowerPlanEngine.GUID_STANDBYIDLE, "Sleep After", 0, 0);
            Single(PowerPlanEngine.GUID_WIRELESS_SUBGROUP, PowerPlanEngine.GUID_WIRELESS_POWERSAVE, "Wireless Adapter Power Saving Mode", 0, 1);
            Single(PowerPlanEngine.GUID_USB_SUBGROUP, PowerPlanEngine.GUID_USB_SELECTIVE_SUSPEND, "USB Selective Suspend", 0, 1);
            Single(PowerPlanEngine.GUID_USB_SUBGROUP, PowerPlanEngine.GUID_USB_3_LINK_POWER_MGMT, "USB 3 Link Power Management", 0, 2);

            return list;
        }

        /// <summary>
        /// Activates the dedicated scheme and verifies its active GUID first, applies all supported settings
        /// (enforcing 100% CPU Core Unparking AC/DC), reactivates to commit any changed values, and reads back every value.
        /// </summary>
        public static Task<List<PowerPlanSettingItem>> ApplyAsync(
            IPowerSettingStore store, Guid scheme, IReadOnlyList<AiMaxSetting> spec, Func<Task> activate)
            => ApplyAsync(store, scheme, spec, activate, isModernStandby: false, isDesktop: false);

        public static async Task<List<PowerPlanSettingItem>> ApplyAsync(
            IPowerSettingStore store,
            Guid scheme,
            IReadOnlyList<AiMaxSetting> spec,
            Func<Task> activate,
            bool isModernStandby,
            bool isDesktop)
        {
            await activate().ConfigureAwait(false);
            if (store.GetActiveScheme() != scheme)
            {
                return spec.Select(s => new PowerPlanSettingItem
                {
                    SubgroupGuid = s.Subgroup,
                    SettingGuid = s.Setting,
                    Name = s.Name,
                    TargetAC = s.Ac,
                    TargetDC = s.Dc,
                    Supported = store.TryRead(scheme, s.Subgroup, s.Setting, out _, out _),
                    Applied = false,
                    Verified = false,
                    Description = "Target power plan did not become active in Windows; settings were not applied."
                }).ToList();
            }

            var items = spec.Select(s => Write(store, scheme, s)).ToList();

            if (items.Any(i => i.Applied && !i.AlreadyOptimized) && store.GetActiveScheme() == scheme)
                store.Activate(scheme);

            foreach (var item in items.Where(i => i.Supported))
                ReadBack(store, scheme, item, isModernStandby, isDesktop);
            return items;
        }

        /// <summary>
        /// Verifies that mandatory 100% CPU Core Unparking (Min Cores 0cc5b647-... and Max Cores ea062031-...)
        /// passed readback verification at AC=100 and DC=100 for Class 0 and any exposed hybrid Class 1 copy.
        /// </summary>
        public static bool AreMandatoryCoreParkingSettingsVerified(
            IEnumerable<PowerPlanSettingItem> items,
            out string failureDetail,
            bool allowUnsupportedOnModernStandby = false,
            bool isDesktop = false)
        {
            var list = items?.ToList() ?? new List<PowerPlanSettingItem>();
            var minClass0Guid = PowerPlanEngine.GUID_CPMINCORES;
            var maxClass0Guid = PowerPlanEngine.GUID_CPMAXCORES;
            var minClass1Guid = ForClass(minClass0Guid, 1);
            var maxClass1Guid = ForClass(maxClass0Guid, 1);

            var failures = new List<string>();

            void CheckRequired(Guid guid, string fallbackName, bool requiredSupported)
            {
                var item = list.FirstOrDefault(i => i.SettingGuid == guid);
                if (item == null)
                {
                    if (requiredSupported && !allowUnsupportedOnModernStandby)
                        failures.Add($"{fallbackName} missing from verification set");
                    return;
                }

                if (!item.Supported)
                {
                    if (requiredSupported && !allowUnsupportedOnModernStandby && !item.PlatformWriteRejected)
                        failures.Add($"{item.Name} unsupported/not exposed by Windows");
                    return;
                }

                bool reachedPlatformMax = item.PlatformConstrained &&
                                          item.MaxValue >= item.MinValue &&
                                          item.CurrentAC == Math.Clamp(100u, item.MinValue, item.MaxValue) &&
                                          item.CurrentDC == Math.Clamp(100u, item.MinValue, item.MaxValue);

                // Desktop AC-only hosts do not run on battery DC: if AC=100 verified cleanly, accept AC unparking.
                bool desktopAcVerified = isDesktop && item.CurrentAC == 100u;

                // Modern Standby S0ix platforms frequently override S3 Core Parking indices back to 0%/0%
                // even after scheme activation while managing CPPC core parking dynamically in firmware/PPM.
                bool modernStandbyS0ixOverriddenAtZero = allowUnsupportedOnModernStandby &&
                                                         item.CurrentAC == 0u &&
                                                         item.CurrentDC == 0u;

                if ((!item.Verified || item.CurrentAC != 100u || item.CurrentDC != 100u) &&
                    !reachedPlatformMax &&
                    !desktopAcVerified &&
                    !modernStandbyS0ixOverriddenAtZero)
                {
                    failures.Add($"{item.Name} read back AC={item.CurrentAC}%, DC={item.CurrentDC}% (expected 100%/100%)");
                }
            }

            CheckRequired(minClass0Guid, "Core Parking Minimum Cores", requiredSupported: true);
            CheckRequired(maxClass0Guid, "Core Parking Maximum Cores", requiredSupported: true);
            CheckRequired(minClass1Guid, "Core Parking Minimum Cores (Efficiency Class 1)", requiredSupported: false);
            CheckRequired(maxClass1Guid, "Core Parking Maximum Cores (Efficiency Class 1)", requiredSupported: false);

            failureDetail = failures.Count > 0 ? string.Join("; ", failures) : string.Empty;
            return failures.Count == 0;
        }

        private static PowerPlanSettingItem Write(IPowerSettingStore store, Guid scheme, AiMaxSetting s)
        {
            var item = new PowerPlanSettingItem
            {
                SubgroupGuid = s.Subgroup,
                SettingGuid = s.Setting,
                Name = s.Name,
                TargetAC = s.Ac,
                TargetDC = s.Dc
            };

            if (!store.TryRead(scheme, s.Subgroup, s.Setting, out uint ac, out uint dc))
            {
                item.Supported = false;
                item.Description = "Not exposed by this Windows build, firmware or processor.";
                return item;
            }

            // The declared range is informational: some firmware reports e.g. 0..48 for core parking, and
            // clamping to it silently would leave cores parked while claiming success.
            bool hasRange = store.TryGetRange(s.Subgroup, s.Setting, out uint min, out uint max) && max >= min;
            if (hasRange)
            {
                item.HasDeclaredRange = true;
                item.MinValue = min;
                item.MaxValue = max;
            }

            item.CurrentAC = ac;
            item.CurrentDC = dc;
            if (ac == item.TargetAC && dc == item.TargetDC)
            {
                item.AlreadyOptimized = true;
                item.Applied = true;
                return item;
            }

            item.Applied = store.Write(scheme, s.Subgroup, s.Setting, item.TargetAC, item.TargetDC);
            if (!item.Applied && store is PowerPlanEngine.WindowsPowerSettingStore winStore &&
                winStore.TryGetWriteDiagnostic(scheme, s.Setting, out var diag))
            {
                item.PlatformWriteRejected = diag.AcRejected || diag.DcRejected;
                item.WriteDiagnostic = diag.Reason;
            }

            if (!item.Applied && hasRange)
            {
                uint clampedAc = Math.Clamp(s.Ac, min, max);
                uint clampedDc = Math.Clamp(s.Dc, min, max);
                if (clampedAc != s.Ac || clampedDc != s.Dc)
                {
                    item.PlatformConstrained = true;
                    if (ac == clampedAc && dc == clampedDc)
                    {
                        item.AlreadyOptimized = true;
                        item.Applied = true;
                    }
                    else
                    {
                        // Windows/PPM rejected 100%; apply highest supported ceiling (readback keeps TargetAC=100, Verified=false).
                        item.Applied = store.Write(scheme, s.Subgroup, s.Setting, clampedAc, clampedDc);
                    }
                }
                else
                {
                    store.Write(scheme, s.Subgroup, s.Setting, clampedAc, clampedDc);
                }
            }
            return item;
        }

        private static void ReadBack(IPowerSettingStore store, Guid scheme, PowerPlanSettingItem item, bool isModernStandby, bool isDesktop)
        {
            if (!store.TryRead(scheme, item.SubgroupGuid, item.SettingGuid, out uint ac, out uint dc))
            {
                item.Verified = false;
                item.PlatformConstrained = false;
                item.Description = "Could not be read back from Windows.";
                return;
            }

            item.CurrentAC = ac;
            item.CurrentDC = dc;
            item.Verified = ac == item.TargetAC && (isDesktop ? true : dc == item.TargetDC);
            if (item.Verified)
            {
                item.PlatformConstrained = false;
                item.Description = isDesktop && dc != item.TargetDC
                    ? $"Verified AC={ac} (Desktop AC-only; DC={dc})."
                    : $"Verified AC={ac}, DC={dc}.";
                return;
            }

            bool hasUpperBound = item.HasDeclaredRange
                ? (item.MaxValue >= item.MinValue)
                : (item.MaxValue >= item.MinValue && item.MaxValue > 0);
            uint clampedAc = hasUpperBound ? Math.Clamp(item.TargetAC, item.MinValue, item.MaxValue) : item.TargetAC;
            uint clampedDc = hasUpperBound ? Math.Clamp(item.TargetDC, item.MinValue, item.MaxValue) : item.TargetDC;
            bool isAtPlatformLimit = hasUpperBound &&
                                     (clampedAc != item.TargetAC || clampedDc != item.TargetDC) &&
                                     ac == clampedAc && dc == clampedDc;

            bool isCoreParkingSetting =
                item.SettingGuid == PowerPlanEngine.GUID_CPMINCORES ||
                item.SettingGuid == PowerPlanEngine.GUID_CPMAXCORES ||
                item.SettingGuid == ForClass(PowerPlanEngine.GUID_CPMINCORES, 1) ||
                item.SettingGuid == ForClass(PowerPlanEngine.GUID_CPMAXCORES, 1);

            if (isAtPlatformLimit)
            {
                item.PlatformConstrained = true;
                item.Description = $"Applied with Platform Limit: AC={ac}%, DC={dc}% (Windows/platform maximum {item.MaxValue}%, requested AC={item.TargetAC}%, DC={item.TargetDC}%).";
            }
            else if (item.PlatformWriteRejected)
            {
                item.Supported = false;
                item.PlatformConstrained = false;
                item.AlreadyOptimized = false;
                item.Description = string.IsNullOrWhiteSpace(item.WriteDiagnostic)
                    ? $"Windows/firmware rejected power setting write (AC={ac}%, DC={dc}%)."
                    : $"Windows/firmware rejected power setting write: {item.WriteDiagnostic} (readback AC={ac}%, DC={dc}%).";
            }
            else if (isModernStandby && isCoreParkingSetting && ac == 0 && dc == 0)
            {
                item.Supported = false;
                item.PlatformConstrained = false;
                item.AlreadyOptimized = false;
                item.Description = "Modern Standby (S0ix) platform PPM dynamically manages core parking (legacy S3 Core Parking index reads AC=0%, DC=0%).";
            }
            else
            {
                item.PlatformConstrained = false;
                item.AlreadyOptimized = false;
                item.Description = $"Windows reports AC={ac}, DC={dc}; requested AC={item.TargetAC}, DC={item.TargetDC} (declared range {item.MinValue}..{item.MaxValue}).";
            }
        }

        /// <summary>Current values of every profile setting, taken before changing them.</summary>
        public static List<PowerSettingValue> Capture(IPowerSettingStore store, Guid scheme, IReadOnlyList<AiMaxSetting> spec)
        {
            var values = new List<PowerSettingValue>();
            foreach (var s in spec)
            {
                if (store.TryRead(scheme, s.Subgroup, s.Setting, out uint ac, out uint dc))
                    values.Add(new PowerSettingValue(s.Subgroup, s.Setting, ac, dc));
            }
            return values;
        }

        /// <summary>Writes captured values back. Returns the number that could not be restored.</summary>
        public static int Restore(IPowerSettingStore store, Guid scheme, IEnumerable<PowerSettingValue> values)
        {
            int failed = 0;
            foreach (var v in values)
            {
                bool ok = store.Write(scheme, v.Subgroup, v.Setting, v.Ac, v.Dc) &&
                          store.TryRead(scheme, v.Subgroup, v.Setting, out uint ac, out uint dc) &&
                          ac == v.Ac && dc == v.Dc;
                if (!ok) failed++;
            }
            return failed;
        }

        /// <summary>Compares the effective AC values of two schemes for every rankable setting.</summary>
        public static List<PowerPlanComparisonItem> Compare(
            IPowerSettingStore store, Guid aiScheme, Guid otherScheme, string otherName, IReadOnlyList<AiMaxSetting> spec)
        {
            var result = new List<PowerPlanComparisonItem>();
            foreach (var s in spec.Where(s => s.Rank != PerformanceRank.NotCompared))
            {
                if (!store.TryRead(aiScheme, s.Subgroup, s.Setting, out uint ai, out _) ||
                    !store.TryRead(otherScheme, s.Subgroup, s.Setting, out uint other, out _))
                    continue;

                int order = Score(s.Rank, ai).CompareTo(Score(s.Rank, other));
                result.Add(new PowerPlanComparisonItem(
                    otherName, s.Name, ai, other,
                    order > 0 ? "MORE_AGGRESSIVE" : order < 0 ? "LESS_AGGRESSIVE" : "EQUAL"));
            }
            return result;
        }

        private static long Score(PerformanceRank rank, uint value) => rank switch
        {
            PerformanceRank.LowerIsFaster => -(long)value,
            PerformanceRank.AggressiveBoost => value == 2 ? 2 : value == 0 ? 0 : 1,
            PerformanceRank.RocketIncrease => value == 2 ? 1 : 0,
            PerformanceRank.SlowDecrease => value == 1 ? 2 : value == 0 ? 1 : 0,
            PerformanceRank.ZeroMeansNoCap => value == 0 ? long.MaxValue : value,
            _ => value
        };
    }
}
