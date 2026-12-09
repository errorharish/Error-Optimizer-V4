#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;

namespace BiosOptimizer.Core.Implementations.Power
{
    /// <summary>AI Max Performance: live Windows access, rollback snapshot and plan comparison.</summary>
    public partial class PowerPlanEngine
    {
        private sealed class WindowsPowerSettingStore : IPowerSettingStore
        {
            private readonly PowerPlanEngine _engine;
            public WindowsPowerSettingStore(PowerPlanEngine engine) => _engine = engine;

            public bool TryRead(Guid scheme, Guid subgroup, Guid setting, out uint ac, out uint dc)
            {
                dc = 0;
                return PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out ac) == 0 &&
                       PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out dc) == 0;
            }

            public bool TryGetRange(Guid subgroup, Guid setting, out uint min, out uint max)
            {
                min = max = 0;
                return PowerIsSettingRangeDefined(ref subgroup, ref setting) &&
                       PowerReadValueMin(IntPtr.Zero, ref subgroup, ref setting, out min) == 0 &&
                       PowerReadValueMax(IntPtr.Zero, ref subgroup, ref setting, out max) == 0;
            }

            public bool Write(Guid scheme, Guid subgroup, Guid setting, uint ac, uint dc)
            {
                HostIsolation.DemandHostMutation($"power setting {setting}");
                bool acOk = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, ac) == 0;
                bool dcOk = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, dc) == 0;
                return acOk && dcOk;
            }

            public Guid GetActiveScheme() => _engine.GetActiveSchemeNative().guid;

            public bool Activate(Guid scheme)
            {
                HostIsolation.DemandHostMutation("activate power plan");
                return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
            }
        }

        private sealed class AiMaxRollbackSnapshot
        {
            public string PreviousSchemeGuid { get; set; } = string.Empty;
            public string AiSchemeGuid { get; set; } = string.Empty;
            public List<PowerSettingValue> Values { get; set; } = new();
        }

        private static string AiMaxSnapshotPath =>
            Path.Combine(AppEnvironment.ResolveWritableDataDirectory("PowerPlans"), "ai_max_rollback.json");

        private static AiMaxRollbackSnapshot? LoadAiMaxSnapshot()
        {
            try
            {
                string path = AiMaxSnapshotPath;
                return File.Exists(path) ? JsonSerializer.Deserialize<AiMaxRollbackSnapshot>(File.ReadAllText(path)) : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Records what to return to. A repeated activation (an Error Optimizer plan is already active) keeps
        /// the first snapshot, so rollback still restores the user's own plan and the original values.
        /// </summary>
        private void SaveAiMaxSnapshotIfNeeded(IPowerSettingStore store, Guid aiScheme, IReadOnlyList<AiMaxSetting> spec)
        {
            var (activeGuid, activeName) = GetActiveSchemeNative();
            string active = NormalizeGuid(activeGuid.ToString());
            bool activeIsOurs = activeGuid == aiScheme || IsAiManagedScheme(active, activeName);
            var existing = LoadAiMaxSnapshot();
            if (activeIsOurs && existing != null) return;

            var snapshot = new AiMaxRollbackSnapshot
            {
                PreviousSchemeGuid = activeIsOurs ? LoadPersistedBaselineSchemeGuid() ?? BalancedGuid : active,
                AiSchemeGuid = NormalizeGuid(aiScheme.ToString()),
                Values = AiMaxPerformanceProfile.Capture(store, aiScheme, spec)
            };
            File.WriteAllText(AiMaxSnapshotPath, JsonSerializer.Serialize(snapshot));
        }

        /// <summary>Returns the AI plan's values to the snapshot after the previous plan is active again.</summary>
        private void RestoreAiMaxSettings(AiMaxRollbackSnapshot snapshot, PowerPlanOperationResult result)
        {
            if (!Guid.TryParse(snapshot.AiSchemeGuid, out Guid aiScheme)) return;
            int failed = AiMaxPerformanceProfile.Restore(new WindowsPowerSettingStore(this), aiScheme, snapshot.Values);
            if (failed == 0)
            {
                try { File.Delete(AiMaxSnapshotPath); } catch { }
            }
            else
            {
                result.Message += $" {failed} AI plan setting(s) could not be restored; the snapshot was kept.";
            }
        }

        private static List<PowerPlanComparisonItem> CompareWithBuiltInPlans(
            IPowerSettingStore store, Guid aiScheme, IEnumerable<PowerPlanItem> plans, IReadOnlyList<AiMaxSetting> spec)
        {
            var result = new List<PowerPlanComparisonItem>();
            foreach (var plan in plans.Where(p => p.IsInstalled && !p.IsErrorOptimizerOwned &&
                         (p.Name.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase) ||
                          p.Name.Equals("High performance", StringComparison.OrdinalIgnoreCase) ||
                          p.Name.Equals("Balanced", StringComparison.OrdinalIgnoreCase)))
                         .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                if (Guid.TryParse(plan.Guid, out Guid other))
                    result.AddRange(AiMaxPerformanceProfile.Compare(store, aiScheme, other, plan.Name, spec));
            }
            return result;
        }

        /// <summary>What Windows is actually doing: logical processors parked right now, or null if unreadable.</summary>
        private static int? CountParkedProcessors()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, ParkingStatus FROM Win32_PerfFormattedData_Counters_ProcessorInformation");
                var rows = searcher.Get().Cast<ManagementObject>()
                    .Where(o => !(o["Name"]?.ToString() ?? "_Total").Contains("_Total"))
                    .ToList();
                return rows.Count == 0 ? null : rows.Count(o => Convert.ToUInt32(o["ParkingStatus"] ?? 0u) != 0);
            }
            catch { return null; }
        }

        private async Task<(List<PowerPlanSettingItem> Settings, PowerPlanOperationResult Activation)> ApplyAiMaxProfileAsync(
            Guid scheme, string schemeGuidStr, CancellationToken ct)
        {
            var store = new WindowsPowerSettingStore(this);
            var hw = HardwareAnalyzer.Instance.Collect();
            int reportedClasses = CanonicalSystemIdentity.GetCpuTopology().EfficiencyClassCount;
            int effClasses = AiMaxPerformanceProfile.DiscoverEffectiveEfficiencyClasses(store, scheme, reportedClasses);
            var caps = new AiMaxHardwareCapabilities(
                EfficiencyClassCount: effClasses,
                CpuVendor: hw.CpuVendor,
                IsHybridCpu: hw.HasHybridArchitecture || effClasses > 1,
                IsLaptop: hw.IsLaptop,
                IsModernStandby: hw.IsModernStandby);

            var spec = AiMaxPerformanceProfile.Build(caps);
            SaveAiMaxSnapshotIfNeeded(store, scheme, spec);

            PowerPlanOperationResult activation = new();
            var settings = await AiMaxPerformanceProfile.ApplyAsync(store, scheme, spec, async () =>
                activation = await ApplyPowerPlanAsync(schemeGuidStr, PowerPlanChangeSource.AI_POLICY, ct).ConfigureAwait(false)
            ).ConfigureAwait(false);

            var plans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
            activation.PlanComparisons = CompareWithBuiltInPlans(store, scheme, plans, spec);
            activation.ParkedLogicalProcessors = CountParkedProcessors();
            return (settings, activation);
        }
    }
}
