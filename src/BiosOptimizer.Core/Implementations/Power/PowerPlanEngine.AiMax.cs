#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Environments;
using BiosOptimizer.Core.V4.Recommendations;

namespace BiosOptimizer.Core.Implementations.Power
{
    internal sealed record AiMaxHostContext(
        string CpuName,
        int PhysicalCores,
        double RamTotalGb,
        string CpuVendor,
        bool HasHybridArchitecture,
        bool IsLaptop,
        bool IsModernStandby,
        int EfficiencyClassCount,
        bool IsOnAcPower,
        bool HasHeavyWorkload);

    internal interface IPowerPlanBackend
    {
        void DemandMutation(string action);
        (Guid Guid, string Name) GetActiveScheme();
        List<(Guid Guid, string Name, string Description)> EnumerateSchemes(CancellationToken ct);
        bool SchemeExists(Guid schemeGuid);
        bool IsSchemeReadable(Guid schemeGuid);
        Task<(bool Success, Guid CreatedGuid, int? ExitCode, string? StdErr)> DuplicateSchemeAsync(Guid baseSchemeGuid, Guid? desiredGuid, CancellationToken ct);
        Task<(bool Activated, uint Win32Error, int? PowercfgExitCode, string? PowercfgStdErr)> ActivateSchemeAsync(Guid targetGuid, CancellationToken ct);
        Task SetSchemeMetadataAsync(Guid schemeGuid, string name, string desc, CancellationToken ct);
        Task DeleteSchemeAsync(Guid schemeGuid, CancellationToken ct);
        IPowerSettingStore GetSettingStore(PowerPlanEngine engine);
        Dictionary<string, PowerPlanOwnershipRecord> GetOwnershipRecords();
        void SaveOwnershipRecord(PowerPlanOwnershipRecord record);
        void RemoveOwnershipRecord(string normGuid);
        StartupPowerPlanConfig GetStartupConfig();
        void SaveStartupConfig(StartupPowerPlanConfig config);
        string? LoadBaselineSchemeGuid();
        void SaveBaselineScheme(string normGuid, string name);
        string GetAiMaxSnapshotPath();
        (bool AiEnabled, bool PowerPlanFeatureEnabled, bool PowerPlanPolicyEnabled) GetAiPolicyState();
        (bool Blocked, string Reason) EvaluatePowerPlanSafety();
        AiMaxHostContext GetHostContext();
        int? CountParkedProcessors();
        void PopulateSchemeSettings(PowerPlanItem plan);
    }

    /// <summary>AI Max Performance: live Windows access, rollback snapshot, backend seam, and plan comparison.</summary>
    public partial class PowerPlanEngine
    {
        private sealed class LivePowerPlanBackend : IPowerPlanBackend
        {
            public void DemandMutation(string action) => HostIsolation.DemandHostMutation(action);

            public (Guid Guid, string Name) GetActiveScheme() => GetActiveSchemeDirectNative();

            public List<(Guid Guid, string Name, string Description)> EnumerateSchemes(CancellationToken ct) =>
                EnumerateSchemesDirectNative(ct);

            public bool SchemeExists(Guid schemeGuid) => SchemeExistsInWindowsNative(schemeGuid);

            public bool IsSchemeReadable(Guid schemeGuid) => IsSchemeReadableNative(schemeGuid);

            public Task<(bool Success, Guid CreatedGuid, int? ExitCode, string? StdErr)> DuplicateSchemeAsync(Guid baseSchemeGuid, Guid? desiredGuid, CancellationToken ct) =>
                DuplicateSchemeDirectNativeAsync(baseSchemeGuid, desiredGuid, ct);

            public Task<(bool Activated, uint Win32Error, int? PowercfgExitCode, string? PowercfgStdErr)> ActivateSchemeAsync(Guid targetGuid, CancellationToken ct) =>
                ActivateSchemeDirectNativeAsync(targetGuid, ct);

            public Task SetSchemeMetadataAsync(Guid schemeGuid, string name, string desc, CancellationToken ct) =>
                RepairSchemeMetadataDirectNativeAsync(schemeGuid, name, desc, ct);

            public Task DeleteSchemeAsync(Guid schemeGuid, CancellationToken ct) =>
                DeleteSchemeDirectNativeAsync(schemeGuid, ct);

            public IPowerSettingStore GetSettingStore(PowerPlanEngine engine) => new WindowsPowerSettingStore(engine);

            public Dictionary<string, PowerPlanOwnershipRecord> GetOwnershipRecords() => GetOwnershipRecordsDirect();

            public void SaveOwnershipRecord(PowerPlanOwnershipRecord record) => RecordOwnershipDirect(record);

            public void RemoveOwnershipRecord(string normGuid) => RemoveOwnershipDirect(normGuid);

            public StartupPowerPlanConfig GetStartupConfig() => GetStartupConfigDirect();

            public void SaveStartupConfig(StartupPowerPlanConfig config) => SaveStartupConfigDirect(config);

            public string? LoadBaselineSchemeGuid() => LoadPersistedBaselineSchemeGuidDirect();

            public void SaveBaselineScheme(string normGuid, string name) => PersistBaselineSchemeDirect(normGuid, name);

            public string GetAiMaxSnapshotPath() =>
                Path.Combine(AppEnvironment.ResolveWritableDataDirectory("PowerPlans"), "ai_max_rollback.json");

            public (bool AiEnabled, bool PowerPlanFeatureEnabled, bool PowerPlanPolicyEnabled) GetAiPolicyState()
            {
                var unified = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                return (unified.AiOptimizationEnabled && unified.AiEnabled, unified.AiFeatures.PowerPlan, unified.Policies.PowerPlan);
            }

            public (bool Blocked, string Reason) EvaluatePowerPlanSafety() =>
                OptimizationSettingOwnership.Instance.EvaluateDefenderProtection("PowerPlan:Scheme");

            public AiMaxHostContext GetHostContext()
            {
                var hw = HardwareAnalyzer.Instance.Collect(forceRefresh: true);
                var env = EnvironmentDetector.Instance.DetectEnvironment();
                var activeWl = WorkloadOptimizationEngine.Instance.CurrentWorkload;
                bool hasHeavyWorkload = activeWl != null &&
                                        activeWl.ProcessCount > 0 &&
                                        activeWl.Type != WorkloadType.All &&
                                        activeWl.Type != WorkloadType.GeneralPerformance;
                int reportedClasses = CanonicalSystemIdentity.GetCpuTopology().EfficiencyClassCount;
                return new AiMaxHostContext(
                    CpuName: hw.CpuName,
                    PhysicalCores: hw.PhysicalCores,
                    RamTotalGb: hw.RamTotalGb,
                    CpuVendor: hw.CpuVendor,
                    HasHybridArchitecture: hw.HasHybridArchitecture,
                    IsLaptop: hw.IsLaptop,
                    IsModernStandby: HardwareAnalyzer.IsModernStandbyPlatform() || hw.IsModernStandby,
                    EfficiencyClassCount: reportedClasses,
                    IsOnAcPower: env.IsOnAcPower && !hw.IsBatteryPowered,
                    HasHeavyWorkload: hasHeavyWorkload);
            }

            public int? CountParkedProcessors() => PowerPlanEngine.CountParkedProcessors();

            public void PopulateSchemeSettings(PowerPlanItem plan) => PowerPlanEngine.PopulateSchemeSettings(plan);
        }

        internal sealed class WindowsPowerSettingStore : IPowerSettingStore
        {
            private readonly PowerPlanEngine _engine;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Scheme, Guid Setting), (bool AcRejected, bool DcRejected, uint AcWin32, uint DcWin32, string Reason)> _writeDiagnostics = new();

            public WindowsPowerSettingStore(PowerPlanEngine engine) => _engine = engine;

            public bool TryGetWriteDiagnostic(Guid scheme, Guid setting, out (bool AcRejected, bool DcRejected, uint AcWin32, uint DcWin32, string Reason) diag)
                => _writeDiagnostics.TryGetValue((scheme, setting), out diag);

            public bool TryRead(Guid scheme, Guid subgroup, Guid setting, out uint ac, out uint dc)
            {
                dc = 0;
                uint acRet = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out ac);
                if (acRet != 0)
                    return false;

                uint dcRet = PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out dc);
                if (dcRet != 0)
                    dc = ac;

                return true;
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
                uint acRet = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, ac);
                uint dcRet = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, dc);
                bool acOk = acRet == 0;
                bool dcOk = dcRet == 0;
                string diagReason = string.Empty;

                // Fallback to powercfg CLI when Win32 PowerWrite returns non-zero (mirrors ApplyAndVerifySettingAsync)
                if (!acOk)
                {
                    var acCli = RunPowerCfgSync($"/setacvalueindex {NormalizeGuid(scheme.ToString())} {NormalizeGuid(subgroup.ToString())} {NormalizeGuid(setting.ToString())} {ac}");
                    if (acCli.ExitCode == 0)
                        acOk = true;
                    else
                        diagReason = $"AC write rejected (Win32={acRet}, powercfg={acCli.ExitCode}: {acCli.StdErr})";
                }

                if (!dcOk)
                {
                    var dcCli = RunPowerCfgSync($"/setdcvalueindex {NormalizeGuid(scheme.ToString())} {NormalizeGuid(subgroup.ToString())} {NormalizeGuid(setting.ToString())} {dc}");
                    if (dcCli.ExitCode == 0)
                        dcOk = true;
                    else
                        diagReason = string.IsNullOrEmpty(diagReason)
                            ? $"DC write rejected (Win32={dcRet}, powercfg={dcCli.ExitCode}: {dcCli.StdErr})"
                            : $"{diagReason}; DC write rejected (Win32={dcRet}, powercfg={dcCli.ExitCode})";
                }

                if (!acOk || !dcOk)
                    _writeDiagnostics[(scheme, setting)] = (!acOk, !dcOk, acRet, dcRet, diagReason);
                else
                    _writeDiagnostics.TryRemove((scheme, setting), out _);

                return acOk && dcOk;
            }

            public Guid GetActiveScheme() => _engine.GetActiveSchemeNative().guid;

            public bool Activate(Guid scheme)
            {
                HostIsolation.DemandHostMutation("activate power plan");
                if (PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0)
                    return true;
                var res = RunPowerCfgSync($"/setactive {NormalizeGuid(scheme.ToString())}");
                return res.ExitCode == 0;
            }

            private static (int ExitCode, string StdErr) RunPowerCfgSync(string arguments)
            {
                try
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GetPowercfgPath(), arguments)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    });
                    if (p == null) return (-1, "Failed to launch powercfg");
                    string err = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(3000))
                    {
                        try { p.Kill(true); } catch { }
                        return (-2, "powercfg timeout");
                    }
                    return (p.ExitCode, err.Trim());
                }
                catch (Exception ex)
                {
                    return (-1, ex.Message);
                }
            }
        }

        private sealed class AiMaxRollbackSnapshot
        {
            public string PreviousSchemeGuid { get; set; } = string.Empty;
            public string AiSchemeGuid { get; set; } = string.Empty;
            public List<PowerSettingValue> Values { get; set; } = new();
        }

        private string AiMaxSnapshotPath => _backend.GetAiMaxSnapshotPath();

        private AiMaxRollbackSnapshot? LoadAiMaxSnapshot()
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
        /// the first snapshot's non-AI PreviousSchemeGuid, so rollback still restores the user's own plan and original values.
        /// When migrating from legacy a1b00001-... to ERROR AI MAX PERFORMANCE, captures baseline values for the new plan cleanly.
        /// </summary>
        private void SaveAiMaxSnapshotIfNeeded(IPowerSettingStore store, Guid aiScheme, IReadOnlyList<AiMaxSetting> spec)
        {
            var (activeGuid, activeName) = GetActiveSchemeNative();
            string active = NormalizeGuid(activeGuid.ToString());
            string normAiScheme = NormalizeGuid(aiScheme.ToString());
            bool activeIsOurs = activeGuid == aiScheme || IsAiManagedScheme(active, activeName);
            var existing = LoadAiMaxSnapshot();
            if (existing != null && NormalizeGuid(existing.AiSchemeGuid).Equals(normAiScheme, StringComparison.OrdinalIgnoreCase))
                return;

            string? prevGuid = existing != null && !string.IsNullOrWhiteSpace(existing.PreviousSchemeGuid) && !IsAiManagedScheme(existing.PreviousSchemeGuid, null)
                ? NormalizeGuid(existing.PreviousSchemeGuid)
                : (activeIsOurs ? _backend.LoadBaselineSchemeGuid() ?? BalancedGuid : active);

            if (string.IsNullOrWhiteSpace(prevGuid) || IsAiManagedScheme(prevGuid, null))
                prevGuid = BalancedGuid;

            var snapshot = new AiMaxRollbackSnapshot
            {
                PreviousSchemeGuid = prevGuid,
                AiSchemeGuid = normAiScheme,
                Values = AiMaxPerformanceProfile.Capture(store, aiScheme, spec)
            };

            string path = AiMaxSnapshotPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(snapshot));
        }

        private IPowerSettingStore ResolveSettingStore() => _settingStore ?? _backend.GetSettingStore(this);

        /// <summary>Returns the AI plan's values to the snapshot after the previous plan is active again.</summary>
        private void RestoreAiMaxSettings(AiMaxRollbackSnapshot snapshot, PowerPlanOperationResult result)
        {
            if (!Guid.TryParse(snapshot.AiSchemeGuid, out Guid aiScheme)) return;
            if (!_backend.SchemeExists(aiScheme) || !_backend.IsSchemeReadable(aiScheme))
            {
                try { File.Delete(AiMaxSnapshotPath); } catch { }
                return;
            }
            int failed = AiMaxPerformanceProfile.Restore(ResolveSettingStore(), aiScheme, snapshot.Values);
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

        private AiMaxHardwareCapabilities BuildAiMaxCapabilities(IPowerSettingStore store, Guid scheme, AiMaxHostContext hw)
        {
            int effClasses = AiMaxPerformanceProfile.DiscoverEffectiveEfficiencyClasses(store, scheme, hw.EfficiencyClassCount);
            return new AiMaxHardwareCapabilities(
                EfficiencyClassCount: effClasses,
                CpuVendor: hw.CpuVendor,
                IsHybridCpu: hw.HasHybridArchitecture || effClasses > 1,
                IsLaptop: hw.IsLaptop,
                IsModernStandby: hw.IsModernStandby);
        }

        private const string AspmCanonicalTarget =
            "PWR:501A4D13-42AF-4429-9FD1-A8218C268E20|EE12F906-D277-404B-B6DA-E5FA1A576DF5";

        private readonly Dictionary<(Guid Scheme, Guid Setting), (uint Ac, uint Dc, uint ExpectedAc, uint ExpectedDc)> _governorBlockedSettings = new();

        private async Task<(List<PowerPlanSettingItem> Settings, PowerPlanOperationResult Activation)> ApplyAiMaxProfileAsync(
            Guid scheme, string schemeGuidStr, AiMaxHostContext hw, CancellationToken ct)
        {
            lock (_lock)
            {
                var keys = _governorBlockedSettings.Keys.Where(k => k.Scheme == scheme).ToList();
                foreach (var k in keys)
                    _governorBlockedSettings.Remove(k);
            }

            var store = ResolveSettingStore();
            var caps = BuildAiMaxCapabilities(store, scheme, hw);
            var spec = AiMaxPerformanceProfile.Build(caps);

            SaveAiMaxSnapshotIfNeeded(store, scheme, spec);

            PowerPlanOperationResult activation = new();
            List<PowerPlanSettingItem> settings;
            using (var powerLock = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance
                       .TryAcquirePowerMutationLock(AspmCanonicalTarget, TimeSpan.FromSeconds(8)))
            {
                settings = await AiMaxPerformanceProfile.ApplyAsync(store, scheme, spec, async () =>
                    activation = await ApplyPowerPlanAsync(schemeGuidStr, PowerPlanChangeSource.AI_POLICY, ct).ConfigureAwait(false),
                    isModernStandby: hw.IsModernStandby,
                    isDesktop: !hw.IsLaptop
                ).ConfigureAwait(false);
            }

            var plans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
            activation.PlanComparisons = CompareWithBuiltInPlans(store, scheme, plans, spec);
            activation.ParkedLogicalProcessors = _backend.CountParkedProcessors();
            return (settings, activation);
        }

        /// <summary>
        /// Checks active ERROR AI MAX PERFORMANCE settings via readback without writing unless a required setting drifted.
        /// Reconciles ONLY drifted settings and reactivates once when values change.
        /// </summary>
        private async Task<(bool AnyDrifted, List<PowerPlanSettingItem> Settings)> ReconcileDriftedAiMaxSettingsAsync(
            Guid scheme, string schemeGuidStr, CancellationToken ct)
        {
            // Respect single-owner governance: BiosSafe (biossafe.pcie.aspm_ac_off) is authoritative over GUID_ASPM,
            // so background governor ticks must never overwrite ASPM changes or rollbacks performed by BiosSafe/BackupManager.
            bool aspmOwnedElsewhere = !BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.Instance
                .IsAuthoritativeForCategory(AspmCanonicalTarget, "MaximumPerformance");

            using var powerLock = BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance
                .TryAcquirePowerMutationLock(AspmCanonicalTarget, TimeSpan.FromMilliseconds(350));
            if (powerLock == null)
                return (false, new List<PowerPlanSettingItem>());

            var store = ResolveSettingStore();
            var hw = _backend.GetHostContext();
            var caps = BuildAiMaxCapabilities(store, scheme, hw);
            var fullSpec = AiMaxPerformanceProfile.Build(caps);
            var spec = aspmOwnedElsewhere
                ? fullSpec.Where(s => s.Setting != GUID_ASPM).ToList()
                : fullSpec.ToList();

            bool anyDrifted = false;
            var unchangedBlockedSettings = new HashSet<Guid>();
            foreach (var s in spec)
            {
                if (!store.TryRead(scheme, s.Subgroup, s.Setting, out uint ac, out uint dc))
                    continue;

                uint expectedAc = s.Ac;
                uint expectedDc = s.Dc;
                if (store.TryGetRange(s.Subgroup, s.Setting, out uint min, out uint max) && max >= min)
                {
                    expectedAc = Math.Clamp(expectedAc, min, max);
                    expectedDc = Math.Clamp(expectedDc, min, max);
                }

                // Do not loop re-writing S0ix Core Parking when Modern Standby PPM locks it to 0/0
                if (hw.IsModernStandby &&
                    (s.Setting == GUID_CPMINCORES || s.Setting == AiMaxPerformanceProfile.ForClass(GUID_CPMINCORES, 1) ||
                     s.Setting == GUID_CPMAXCORES || s.Setting == AiMaxPerformanceProfile.ForClass(GUID_CPMAXCORES, 1)) &&
                    ac == 0 && dc == 0)
                {
                    continue;
                }

                if (ac != expectedAc || dc != expectedDc)
                {
                    bool alreadyBlockedSameState = false;
                    lock (_lock)
                    {
                        if (_governorBlockedSettings.TryGetValue((scheme, s.Setting), out var prevBlocked) &&
                            prevBlocked.Ac == ac && prevBlocked.Dc == dc &&
                            prevBlocked.ExpectedAc == expectedAc && prevBlocked.ExpectedDc == expectedDc)
                        {
                            alreadyBlockedSameState = true;
                        }
                    }

                    if (alreadyBlockedSameState)
                    {
                        unchangedBlockedSettings.Add(s.Setting);
                        continue;
                    }

                    anyDrifted = true;
                }
            }

            if (!anyDrifted)
                return (false, new List<PowerPlanSettingItem>());

            var runnableSpec = unchangedBlockedSettings.Count > 0
                ? spec.Where(s => !unchangedBlockedSettings.Contains(s.Setting)).ToList()
                : spec;

            var settings = await AiMaxPerformanceProfile.ApplyAsync(store, scheme, runnableSpec, async () =>
                await ApplyPowerPlanAsync(schemeGuidStr, PowerPlanChangeSource.AI_POLICY, ct).ConfigureAwait(false),
                isModernStandby: hw.IsModernStandby,
                isDesktop: !hw.IsLaptop
            ).ConfigureAwait(false);

            lock (_lock)
            {
                foreach (var item in settings)
                {
                    var key = (scheme, item.SettingGuid);
                    if (item.Supported && !item.Verified && !item.PlatformConstrained)
                    {
                        _governorBlockedSettings[key] = (item.CurrentAC, item.CurrentDC, item.TargetAC, item.TargetDC);
                    }
                    else
                    {
                        _governorBlockedSettings.Remove(key);
                    }
                }
            }

            return (true, settings);
        }

        internal static int? TryReadActiveSettingAcIndexNative(string subgroupAliasOrGuid, string settingAliasOrGuid)
        {
            if (!OperatingSystem.IsWindows())
                return null;

            try
            {
                Guid subgroup = subgroupAliasOrGuid.Trim().ToUpperInvariant() switch
                {
                    "SUB_PROCESSOR" => GUID_PROCESSOR_SETTINGS_SUBGROUP,
                    "SUB_DISK" => GUID_DISK_SUBGROUP,
                    "SUB_PCIEXPRESS" => GUID_PCIEXPRESS_SETTINGS_SUBGROUP,
                    "SUB_SLEEP" => GUID_SLEEP_SUBGROUP,
                    "SUB_VIDEO" => GUID_VIDEO_SUBGROUP,
                    "SUB_USB" or "2A737441-1930-4402-8D77-B2BEBBA308A3" => GUID_USB_SUBGROUP,
                    _ => Guid.TryParse(subgroupAliasOrGuid, out var sg) ? sg : Guid.Empty
                };

                Guid setting = settingAliasOrGuid.Trim().ToUpperInvariant() switch
                {
                    "CPMINCORES" => GUID_CPMINCORES,
                    "CPMAXCORES" => GUID_CPMAXCORES,
                    "PROCTHROTTLEMIN" => GUID_PROCTHROTTLEMIN,
                    "PROCTHROTTLEMAX" => GUID_PROCTHROTTLEMAX,
                    "PERFBOOSTMODE" => GUID_PERFBOOSTMODE,
                    "SYSCOOLPOL" => GUID_SYSCOOLPOL,
                    "PERFEPP" => new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"),
                    "HETEROPOLICY" => new Guid("7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5"),
                    _ => Guid.TryParse(settingAliasOrGuid, out var st) ? st : Guid.Empty
                };

                if (subgroup == Guid.Empty || setting == Guid.Empty)
                    return null;

                var (activeGuid, _) = GetActiveSchemeDirectNative();
                if (activeGuid == Guid.Empty)
                    return null;

                if (PowerReadACValueIndex(IntPtr.Zero, ref activeGuid, ref subgroup, ref setting, out uint val) == 0)
                    return unchecked((int)val);
            }
            catch { }

            return null;
        }
    }
}
