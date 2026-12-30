using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Environments;
using BiosOptimizer.Core.V4.Recommendations;

namespace BiosOptimizer.Core.Implementations.Power
{
    /// <summary>
    /// Canonical, authoritative Power Plan Engine built around Windows native Power Management APIs (powrprof.dll).
    /// Windows is the single source of truth for installed schemes, active scheme, and custom plan creation.
    /// </summary>
    public partial class PowerPlanEngine
    {
        private static readonly Lazy<PowerPlanEngine> _instance = new(() => new PowerPlanEngine());
        public static PowerPlanEngine Instance => _instance.Value;

        private readonly IPowerPlanBackend _backend;
        private readonly IPowerSettingStore? _settingStore;

        public PowerPlanEngine() : this(new LivePowerPlanBackend(), null) { }

        internal PowerPlanEngine(IPowerPlanBackend backend, IPowerSettingStore? settingStore = null)
        {
            _backend = backend ?? new LivePowerPlanBackend();
            _settingStore = settingStore;
        }

        // Well-known Standard Windows Power Scheme GUIDs
        public const string BalancedGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
        public const string HighPerformanceGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        public const string HighPerformanceAltGuid = "87a68632-24a8-4ba8-ba06-0fc8d0e5cdf9";
        public const string UltimatePerformanceGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61"; // Template GUID
        public const string PowerSaverGuid = "a1841308-3541-4fab-bc81-f71556f20b4a";

        // Well-known Power Setting Subgroups & Setting GUIDs
        public static readonly Guid GUID_PROCESSOR_SETTINGS_SUBGROUP = new("54533251-82be-4824-96c1-47b60b740d00");
        public static readonly Guid GUID_PROCTHROTTLEMIN = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
        public static readonly Guid GUID_PROCTHROTTLEMAX = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
        public static readonly Guid GUID_SYSCOOLPOL = new("94d3a615-a899-4ac5-ae2b-e4d8f634367f");
        public static readonly Guid GUID_PERFBOOSTMODE = new("be337238-0d82-4146-a960-4f3749d470c7");
        public static readonly Guid GUID_PERFEPP = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
        public static readonly Guid GUID_CPMINCORES = new("0cc5b647-c1df-4637-891a-dec35c318583");
        public static readonly Guid GUID_CPMAXCORES = new("ea062031-0e34-4ff1-9b6d-eb1059334028");

        public static readonly Guid GUID_DISK_SUBGROUP = new("0012ee47-9041-4b5d-9b77-535fba8b1442");
        public static readonly Guid GUID_DISKIDLE = new("6738e2c4-e8a5-4a42-b16a-e040e769756e");

        public static readonly Guid GUID_PCIEXPRESS_SETTINGS_SUBGROUP = new("501a4d13-42af-4429-9fd1-a8218c268e20");
        public static readonly Guid GUID_ASPM = new("ee12f906-d277-404b-b6da-e5fa1a576df5");

        public static readonly Guid GUID_VIDEO_SUBGROUP = new("7516b95f-f776-4464-8c53-06167f40cc99");
        public static readonly Guid GUID_VIDEOIDLE = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");

        public static readonly Guid GUID_SLEEP_SUBGROUP = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
        public static readonly Guid GUID_STANDBYIDLE = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");

        public static readonly Guid GUID_WIRELESS_SUBGROUP = new("19cbb8fa-5279-450e-9fac-8a3d5fedd0c1");
        public static readonly Guid GUID_WIRELESS_POWERSAVE = new("12bbebe6-58d6-4636-95bb-3217ef867c1a");

        public static readonly Guid GUID_USB_SUBGROUP = new("2a737441-1930-4402-8d77-b2bebba308a3");
        public static readonly Guid GUID_USB_SELECTIVE_SUSPEND = new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
        public static readonly Guid GUID_USB_3_LINK_POWER_MGMT = new("d4e98f31-5ffe-4ce1-be31-1b38b384c009");

        public static readonly Guid GUID_HETEROGENEOUS_THREAD_SCHEDULING = new("93b8b6dc-0698-4d1c-9ee4-0644e900c85d");
        public static readonly Guid GUID_HETEROGENEOUS_SHORT_THREAD_SCHEDULING = new("bae08b81-2d5e-4688-ad6a-13243356654b");

        // Persistent Unique AI Scheme GUIDs & Names
        public static readonly Guid AI_MAX_PERF_GUID = new("a1b00003-e0e0-4000-8000-000000000001");
        public const string AI_MAX_PERF_GUID_STR = "a1b00003-e0e0-4000-8000-000000000001";
        public const string AI_MAX_PERF_PLAN_NAME = "ERROR AI MAX PERFORMANCE";

        // Retired legacy AI Max Performance identity (migrated safely to a1b00003-... and deleted only after verification)
        public static readonly Guid LEGACY_AI_MAX_PERF_GUID = new("a1b00001-e0e0-4000-8000-000000000001");
        public const string LEGACY_AI_MAX_PERF_GUID_STR = "a1b00001-e0e0-4000-8000-000000000001";
        public const string LEGACY_AI_MAX_PERF_PLAN_NAME = "Error Optimizer AI — Max Performance";

        public static readonly Guid AI_BATTERY_GUID = new("a1b00002-e0e0-4000-8000-000000000002");
        public const string AI_BATTERY_GUID_STR = "a1b00002-e0e0-4000-8000-000000000002";
        public const string AI_BATTERY_PLAN_NAME = "Error Optimizer AI — Battery Efficiency";

        public const uint ACCESS_SCHEME = 16;
        private const string REG_AI_PLANS_KEY = @"Software\ErrorOptimizer\PowerPlans";
        private const string REG_POWER_CONFIG_KEY = @"Software\ErrorOptimizer\PowerPlans\Config";
        private static readonly object _sharedStoreLock = new();

        private string? _previousActiveSchemeGuid;
        private string? _previousActiveSchemeName;
        private string? _lastKnownActiveGuid;
        private string? _lastKnownActiveName;
        private bool _isApplyingScheme;
        private readonly List<PowerPlanChangeLogEntry> _changeLog = new();
        private readonly object _lock = new();
        private CancellationTokenSource? _enforcementCts;
        private Task? _enforcementTask;
        private string? _governorTargetGuid;
        private string? _governorTargetName;
        private string? _governorLastError;
        private DateTime? _governorLastCheckUtc;
        private string? _governorLastAction;

        public UserPowerPlanLock UserLock { get; } = new();

        public string? LastTargetGuid { get; private set; }
        public PowerPlanChangeSource LastChangeSource { get; private set; } = PowerPlanChangeSource.UNKNOWN;
        public DateTime? LastChangeTimestamp { get; private set; }
        public PowerPlanOperationResult? LastActivationResult { get; private set; }
        public string? GovernorTargetGuid { get { lock (_lock) return _governorTargetGuid; } }
        public string? GovernorTargetName { get { lock (_lock) return _governorTargetName; } }
        public string? GovernorLastError { get { lock (_lock) return _governorLastError; } }
        public DateTime? GovernorLastCheckUtc { get { lock (_lock) return _governorLastCheckUtc; } }
        public string? GovernorLastAction { get { lock (_lock) return _governorLastAction; } }

        public IReadOnlyList<PowerPlanChangeLogEntry> GetChangeLog()
        {
            lock (_lock)
            {
                return _changeLog.ToList();
            }
        }

        private void AppendChangeLog(PowerPlanChangeLogEntry entry)
        {
            lock (_lock)
            {
                _changeLog.Insert(0, entry);
                if (_changeLog.Count > 100)
                {
                    _changeLog.RemoveAt(_changeLog.Count - 1);
                }
            }
        }

        #region Native Win32 PowrProf APIs

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerEnumerate(
            IntPtr RootPowerKey,
            IntPtr SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            uint AccessFlags,
            uint Index,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr pActivePolicyGuid);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerDuplicateScheme(IntPtr RootPowerKey, ref Guid SourceSchemeGuid, out IntPtr DestinationSchemeGuid);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerDeleteScheme(IntPtr RootPowerKey, ref Guid SchemeGuid);

        [DllImport("powrprof.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint PowerReadFriendlyName(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("powrprof.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint PowerReadDescription(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("powrprof.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint PowerWriteFriendlyName(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            string Buffer,
            uint BufferSize);

        [DllImport("powrprof.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint PowerWriteDescription(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            IntPtr SubGroupOfPowerSettingsGuid,
            IntPtr PowerSettingGuid,
            string Buffer,
            uint BufferSize);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerReadACValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint AcValueIndex);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerReadDCValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint DcValueIndex);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerWriteACValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            uint AcValueIndex);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerWriteDCValueIndex(
            IntPtr RootPowerKey,
            ref Guid SchemeGuid,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            uint DcValueIndex);

        [DllImport("powrprof.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool PowerIsSettingRangeDefined(
            ref Guid SubKeyGuid,
            ref Guid SettingGuid);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerReadValueMin(
            IntPtr RootPowerKey,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint ValueMinimum);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerReadValueMax(
            IntPtr RootPowerKey,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint ValueMaximum);

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern uint PowerReadPossibleValue(
            IntPtr RootPowerKey,
            ref Guid SubGroupOfPowerSettingsGuid,
            ref Guid PowerSettingGuid,
            out uint Type,
            uint PossibleSettingIndex,
            IntPtr Buffer,
            ref uint BufferSize);

        [DllImport("Kernel32.dll", EntryPoint = "LocalFree")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus; // 0 = Offline (Battery), 1 = Online (AC), 255 = Unknown
            public byte BatteryFlag;  // 1 = High, 2 = Low, 4 = Critical, 8 = Charging, 128 = No battery, 255 = Unknown
            public byte BatteryLifePercent; // 0-100, or 255 if unknown
            public byte SystemStatusFlag;   // 1 = Battery saver active
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        #endregion

        public SYSTEM_POWER_STATUS GetPowerStatus()
        {
            try
            {
                if (GetSystemPowerStatus(out var status)) return status;
            }
            catch { }
            return new SYSTEM_POWER_STATUS { ACLineStatus = 1, BatteryFlag = 128, BatteryLifePercent = 100 };
        }

        public bool IsOnBattery => GetPowerStatus().ACLineStatus == 0;
        public bool IsOnAcPower => GetPowerStatus().ACLineStatus == 1;
        public int BatteryPercent
        {
            get
            {
                byte pct = GetPowerStatus().BatteryLifePercent;
                return pct <= 100 ? pct : 100;
            }
        }
        public bool IsBatterySaverActive => GetPowerStatus().SystemStatusFlag == 1;
        public bool HasBattery
        {
            get
            {
                byte flag = GetPowerStatus().BatteryFlag;
                return flag != 128 && flag != 255;
            }
        }

        public string? PreviousActiveSchemeName
        {
            get { lock (_lock) return _previousActiveSchemeName; }
        }

        public string? PreviousActiveSchemeGuid
        {
            get { lock (_lock) return _previousActiveSchemeGuid; }
        }

        /// <summary>
        /// Queries the authoritative active scheme (Windows native via LivePowerPlanBackend, or isolated mock backend in tests).
        /// </summary>
        public (Guid guid, string name) GetActiveSchemeNative()
        {
            var (activeGuid, friendlyName) = _backend.GetActiveScheme();
            if (activeGuid == Guid.Empty)
                return (Guid.Empty, string.Empty);

            TrackExternalChange(activeGuid, friendlyName);
            return (activeGuid, friendlyName);
        }

        private static (Guid guid, string name) GetActiveSchemeDirectNative()
        {
            Guid activeGuid = Guid.Empty;
            string friendlyName = string.Empty;

            // 1. Primary Authoritative Query via powercfg /getactivescheme (Control Panel & System-wide true state)
            try
            {
                var res = TaskExecutionSupervisor.ExecuteProcessAsync(GetPowercfgPath(), "/getactivescheme", TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
                {
                    var (guidStr, name) = ParseSchemeLine(res.StandardOutput);
                    if (Guid.TryParse(guidStr, out Guid parsedGuid))
                    {
                        activeGuid = parsedGuid;
                        friendlyName = !string.IsNullOrWhiteSpace(name) ? name : ReadSchemeFriendlyName(parsedGuid);
                    }
                }
            }
            catch { }

            // 2. Secondary Native Query via Win32 PowerGetActiveScheme
            if (activeGuid == Guid.Empty)
            {
                try
                {
                    IntPtr pGuid;
                    uint ret = PowerGetActiveScheme(IntPtr.Zero, out pGuid);
                    if (ret == 0 && pGuid != IntPtr.Zero)
                    {
                        try
                        {
                            object? structObj = Marshal.PtrToStructure(pGuid, typeof(Guid));
                            if (structObj is Guid g)
                            {
                                activeGuid = g;
                                friendlyName = ReadSchemeFriendlyName(g);
                            }
                        }
                        finally
                        {
                            LocalFree(pGuid);
                        }
                    }
                }
                catch { }
            }

            return activeGuid == Guid.Empty ? (Guid.Empty, string.Empty) : (activeGuid, friendlyName);
        }

        private void TrackExternalChange(Guid activeGuid, string friendlyName)
        {
            string currentGuidStr = NormalizeGuid(activeGuid.ToString());
            lock (_lock)
            {
                if (_lastKnownActiveGuid != null && !_isApplyingScheme && !string.Equals(_lastKnownActiveGuid, currentGuidStr, StringComparison.OrdinalIgnoreCase))
                {
                    AppendChangeLog(new PowerPlanChangeLogEntry
                    {
                        Timestamp = DateTime.UtcNow,
                        PreviousGuid = _lastKnownActiveGuid,
                        PreviousName = _lastKnownActiveName ?? "Unknown",
                        NewGuid = currentGuidStr,
                        NewName = friendlyName,
                        Source = PowerPlanChangeSource.EXTERNAL_OR_WINDOWS,
                        UserInitiated = false,
                        ThreadOrTask = Thread.CurrentThread.ManagedThreadId.ToString(),
                        Result = "EXTERNAL_CHANGE",
                        Message = $"Power scheme changed externally by Windows/Control Panel to '{friendlyName}'."
                    });
                }
                _lastKnownActiveGuid = currentGuidStr;
                _lastKnownActiveName = friendlyName;
            }
        }

        /// <summary>
        /// Async wrapper returning authoritative string GUID and friendly name.
        /// </summary>
        public async Task<(string guid, string name)> GetActiveSchemeAsync(CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                var (guid, name) = GetActiveSchemeNative();
                return (NormalizeGuid(guid.ToString()), name);
            }, ct);
        }

        /// <summary>
        /// Discovers all power schemes installed in Windows via the active backend (native PowrProf or mock).
        /// </summary>
        public async Task<List<PowerPlanItem>> DiscoverPowerPlansAsync(CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                var plans = new List<PowerPlanItem>();
                var (activeGuid, _) = GetActiveSchemeNative();
                var ownedRecords = GetOwnershipRecords();
                var startupConfig = GetStartupConfig();

                foreach (var (schemeGuid, name, desc) in _backend.EnumerateSchemes(ct))
                {
                    string guidStr = NormalizeGuid(schemeGuid.ToString());
                    bool isOwnedCanonical = guidStr.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                                            guidStr.Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                                            guidStr.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase);
                    bool isOwned = isOwnedCanonical ||
                                   ownedRecords.ContainsKey(guidStr) ||
                                   name.Equals(AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase) ||
                                   name.Contains("Error Optimizer AI", StringComparison.OrdinalIgnoreCase) ||
                                   name.Contains("AI Performance", StringComparison.OrdinalIgnoreCase);

                    bool isBuiltin = IsBuiltinScheme(guidStr);
                    bool isActive = schemeGuid.Equals(activeGuid);
                    bool isStartup = startupConfig.AutoEnableOnStartup &&
                                     !string.IsNullOrEmpty(startupConfig.StartupPowerPlanGuid) &&
                                     guidStr.Equals(NormalizeGuid(startupConfig.StartupPowerPlanGuid), StringComparison.OrdinalIgnoreCase);

                    string planType = "WINDOWS_BUILTIN";
                    if (isOwned)
                    {
                        if (guidStr.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                            guidStr.Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase))
                        {
                            planType = "AI_MAX_PERFORMANCE";
                        }
                        else if (guidStr.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase))
                        {
                            planType = "AI_BATTERY_EFFICIENCY";
                        }
                        else if (ownedRecords.TryGetValue(guidStr, out var rec) && !string.IsNullOrEmpty(rec.PlanType))
                        {
                            planType = rec.PlanType;
                        }
                        else if (name.Contains("Battery Efficiency", StringComparison.OrdinalIgnoreCase))
                        {
                            planType = "AI_BATTERY_EFFICIENCY";
                        }
                        else if (name.Contains("Max Performance", StringComparison.OrdinalIgnoreCase) || name.Contains("AI Performance", StringComparison.OrdinalIgnoreCase))
                        {
                            planType = "AI_MAX_PERFORMANCE";
                        }
                        else
                        {
                            planType = "CUSTOM";
                        }
                    }
                    else if (!isBuiltin)
                    {
                        planType = "OEM_VENDOR";
                    }

                    var plan = new PowerPlanItem
                    {
                        Guid = guidStr,
                        SchemeGuid = schemeGuid,
                        Name = name,
                        Description = desc,
                        PlanType = planType,
                        IsInstalled = true,
                        IsSupported = true,
                        IsCustomAiPlan = isOwned && (planType == "AI_BATTERY_EFFICIENCY" || planType == "AI_MAX_PERFORMANCE"),
                        IsErrorOptimizerOwned = isOwned,
                        IsBuiltin = isBuiltin,
                        IsActive = isActive,
                        IsStartupPlan = isStartup,
                        Owner = isOwned ? "ErrorOptimizer" : (isBuiltin ? "Windows" : "OEM"),
                        BasePlanName = isOwned && ownedRecords.TryGetValue(guidStr, out var oRec) && !string.IsNullOrEmpty(oRec.BasePlanGuid) ? oRec.BasePlanGuid : (isBuiltin ? "Standard Windows" : "Vendor Preset"),
                        BasePlanGuid = isOwned && ownedRecords.TryGetValue(guidStr, out var oRecGuid) && !string.IsNullOrEmpty(oRecGuid.BasePlanGuid) ? oRecGuid.BasePlanGuid : string.Empty,
                        Status = isActive ? PowerPlanStatus.Active : PowerPlanStatus.Available
                    };

                    _backend.PopulateSchemeSettings(plan);
                    AssignPlanMetadata(plan);
                    plans.Add(plan);
                }

                // 3. Ultimate Performance template check
                bool hasUlt = plans.Any(p => p.Name.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase) ||
                                             p.Guid.Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase));
                if (!hasUlt)
                {
                    bool isWindows10Or11 = Environment.OSVersion.Version.Major >= 10;
                    var ultPlan = new PowerPlanItem
                    {
                        Guid = UltimatePerformanceGuid,
                        SchemeGuid = new Guid(UltimatePerformanceGuid),
                        Name = "Ultimate Performance",
                        Description = "Provides ultimate performance on higher end PCs. Unlocks peak CPU frequency and eliminates micro-stutter.",
                        IsInstalled = false,
                        IsSupported = isWindows10Or11,
                        IsBuiltin = true,
                        Status = isWindows10Or11 ? PowerPlanStatus.AvailableToEnable : PowerPlanStatus.Unsupported,
                        BatteryImpact = "CRITICAL",
                        RiskLevel = "CAUTION"
                    };
                    plans.Add(ultPlan);
                }

                // 4. Register Creatable ERROR AI MAX PERFORMANCE Scheme if dedicated a1b00003-... is not yet installed
                bool hasAiMax = plans.Any(p =>
                    p.IsInstalled &&
                    (p.Guid.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Equals(AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase)));
                if (!hasAiMax)
                {
                    var aiMaxPlan = new PowerPlanItem
                    {
                        Guid = AI_MAX_PERF_GUID_STR,
                        SchemeGuid = AI_MAX_PERF_GUID,
                        Name = AI_MAX_PERF_PLAN_NAME,
                        Description = "Dedicated ERROR AI MAX PERFORMANCE scheme cloned from Windows Ultimate Performance: 100% CPU core unparking AC/DC, active cooling, zero throttling.",
                        PlanType = "AI_MAX_PERFORMANCE",
                        IsInstalled = false,
                        IsSupported = true,
                        IsCustomAiPlan = true,
                        IsErrorOptimizerOwned = true,
                        Status = PowerPlanStatus.Creatable,
                        BatteryImpact = "MAX PERFORMANCE",
                        RiskLevel = "SAFE"
                    };
                    AssignPlanMetadata(aiMaxPlan);
                    plans.Add(aiMaxPlan);
                }

                bool hasAiBattery = plans.Any(p => p.IsAiBatteryEfficiency || p.Guid.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase));
                if (!hasAiBattery)
                {
                    var aiBatPlan = new PowerPlanItem
                    {
                        Guid = AI_BATTERY_GUID_STR,
                        SchemeGuid = AI_BATTERY_GUID,
                        Name = AI_BATTERY_PLAN_NAME,
                        Description = "Adaptive power saver: 5% min state, capped 75-80% max state on battery, passive cooling, PCIe ASPM power saving.",
                        PlanType = "AI_BATTERY_EFFICIENCY",
                        IsInstalled = false,
                        IsSupported = true,
                        IsCustomAiPlan = true,
                        IsErrorOptimizerOwned = true,
                        Status = PowerPlanStatus.Creatable,
                        BatteryImpact = "BATTERY EFFICIENCY",
                        RiskLevel = "SAFE"
                    };
                    AssignPlanMetadata(aiBatPlan);
                    plans.Add(aiBatPlan);
                }

                return plans;
            }, ct);
        }

        private static List<(Guid Guid, string Name, string Description)> EnumerateSchemesDirectNative(CancellationToken ct)
        {
            var items = new List<(Guid Guid, string Name, string Description)>();

            uint index = 0;
            uint bufferSize = (uint)Marshal.SizeOf(typeof(Guid));
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);

            try
            {
                while (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, index, buffer, ref bufferSize) == 0)
                {
                    object? structObj = Marshal.PtrToStructure(buffer, typeof(Guid));
                    if (structObj is Guid schemeGuid)
                    {
                        items.Add((schemeGuid, ReadSchemeFriendlyName(schemeGuid), ReadSchemeDescription(schemeGuid)));
                    }

                    index++;
                    bufferSize = (uint)Marshal.SizeOf(typeof(Guid));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (items.Count == 0)
            {
                try
                {
                    var res = TaskExecutionSupervisor.ExecuteProcessAsync(GetPowercfgPath(), "/list", TimeSpan.FromSeconds(4), externalCt: ct).GetAwaiter().GetResult();
                    if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StandardOutput))
                    {
                        using var sr = new StringReader(res.StandardOutput);
                        string? line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (!line.Contains("GUID:", StringComparison.OrdinalIgnoreCase)) continue;
                            var (guid, name) = ParseSchemeLine(line);
                            if (string.IsNullOrEmpty(guid) || !Guid.TryParse(guid, out Guid sGuid)) continue;
                            items.Add((sGuid, name, GetSchemeDescription(sGuid)));
                        }
                    }
                }
                catch { }
            }

            return items;
        }

        /// <summary>
        /// Activates the exact target power scheme GUID, reading back and comparing against Windows PowerGetActiveScheme.
        /// If verification fails, rolls back to previous scheme.
        /// </summary>
        public async Task<PowerPlanOperationResult> ApplyPowerPlanAsync(string targetGuidStr, PowerPlanChangeSource source = PowerPlanChangeSource.USER_REQUEST, CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var result = new PowerPlanOperationResult { Source = source };

                if (string.IsNullOrWhiteSpace(targetGuidStr) || !Guid.TryParse(targetGuidStr, out Guid targetGuid))
                {
                    result.Success = false;
                    result.Message = $"Invalid power scheme GUID: '{targetGuidStr}'.";
                    return result;
                }

                string normalizedTargetGuid = NormalizeGuid(targetGuid.ToString());
                result.TargetSchemeGuid = normalizedTargetGuid;

                if (source == PowerPlanChangeSource.USER_REQUEST &&
                    normalizedTargetGuid.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                {
                    return await CreateOrGetAiMaxPerformancePlanAsync(ct).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    _isApplyingScheme = true;
                    LastTargetGuid = normalizedTargetGuid;
                    LastChangeSource = source;
                    LastChangeTimestamp = DateTime.UtcNow;
                }

                try
                {
                    // 1. Read Authoritative Current Scheme from Windows
                    var (currentGuid, currentName) = GetActiveSchemeNative();
                    string currentGuidStr = NormalizeGuid(currentGuid.ToString());
                    result.BeforeSchemeGuid = currentGuidStr;

                    lock (_lock)
                    {
                        _previousActiveSchemeGuid = currentGuidStr;
                        _previousActiveSchemeName = currentName;
                    }

                    // 1b. Verify target power scheme actually exists in Windows before attempting activation
                    var installedPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                    var matchingScheme = installedPlans.FirstOrDefault(p =>
                        p.IsInstalled &&
                        NormalizeGuid(p.Guid).Equals(normalizedTargetGuid, StringComparison.OrdinalIgnoreCase));

                    if (matchingScheme == null)
                    {
                        result.Success = false;
                        result.Verified = false;
                        result.ActiveSchemeVerified = false;
                        result.ActiveSchemeGuid = currentGuidStr;
                        result.ActiveSchemeName = currentName;
                        result.ReadbackSchemeGuid = currentGuidStr;
                        result.Message = $"Target power scheme '{normalizedTargetGuid}' is not installed in Windows; active plan remains '{currentName}' ({currentGuidStr}).";

                        AppendChangeLog(new PowerPlanChangeLogEntry
                        {
                            Timestamp = DateTime.UtcNow,
                            PreviousGuid = currentGuidStr,
                            PreviousName = currentName,
                            NewGuid = currentGuidStr,
                            NewName = currentName,
                            Source = source,
                            UserInitiated = (source == PowerPlanChangeSource.USER_REQUEST),
                            ThreadOrTask = Thread.CurrentThread.ManagedThreadId.ToString(),
                            Result = "NOT_FOUND",
                            Message = result.Message
                        });

                        lock (_lock) { LastActivationResult = result; }
                        return result;
                    }

                    result.RequestedSchemeName = matchingScheme.Name;

                    if (!targetGuidStr.Equals(currentGuidStr, StringComparison.OrdinalIgnoreCase) &&
                        !IsAiManagedScheme(currentGuidStr, currentName))
                    {
                        PersistBaselineScheme(currentGuidStr, currentName);
                    }

                    // 2. Check if already active
                    if (currentGuid.Equals(targetGuid))
                    {
                        result.Success = true;
                        result.AlreadyActive = true;
                        result.Verified = true;
                        result.ActiveSchemeVerified = true;
                        result.ActivationStatus = "ALREADY_OPTIMAL";
                        result.ActiveSchemeGuid = currentGuidStr;
                        result.ActiveSchemeName = currentName;
                        result.ReadbackSchemeGuid = currentGuidStr;
                        result.Message = $"Power scheme '{currentName}' is already active.";

                        if (source == PowerPlanChangeSource.USER_REQUEST || source == PowerPlanChangeSource.RESTORE)
                        {
                            if (!IsAiManagedScheme(currentGuidStr, currentName))
                            {
                                StopBackgroundEnforcement($"Switched to '{currentName}'.");
                                var stCfg = GetStartupConfig();
                                if (stCfg.AutoEnableOnStartup || stCfg.ContinuousEnforcement)
                                {
                                    stCfg.AutoEnableOnStartup = false;
                                    stCfg.ContinuousEnforcement = false;
                                    stCfg.LastStartupExecutionTime = DateTime.UtcNow;
                                    stCfg.LastStartupExecutionResult = source == PowerPlanChangeSource.RESTORE ? "RESTORED" : "USER_SWITCHED";
                                    stCfg.LastStartupExecutionMessage = $"Switched to '{currentName}'; governor stopped.";
                                    SaveStartupConfig(stCfg);
                                }
                            }
                            lock (_lock)
                            {
                                UserLock.UserSelectedPlanGuid = currentGuidStr;
                                UserLock.UserSelectedPlanName = currentName;
                                UserLock.UserSelectedTimestamp = DateTime.UtcNow;
                                UserLock.UserSelectionSource = source;
                            }
                        }

                        AppendChangeLog(new PowerPlanChangeLogEntry
                        {
                            Timestamp = DateTime.UtcNow,
                            PreviousGuid = currentGuidStr,
                            PreviousName = currentName,
                            NewGuid = currentGuidStr,
                            NewName = currentName,
                            Source = source,
                            UserInitiated = (source == PowerPlanChangeSource.USER_REQUEST),
                            ThreadOrTask = Thread.CurrentThread.ManagedThreadId.ToString(),
                            Result = "ALREADY_ACTIVE",
                            Message = result.Message
                        });

                        lock (_lock) { LastActivationResult = result; }
                        return result;
                    }

                    // 3. Activation Call via active backend
                    _backend.DemandMutation("activate power plan");
                    var (_, win32Ret, pcfgExit, pcfgErr) = await _backend.ActivateSchemeAsync(targetGuid, ct).ConfigureAwait(false);
                    result.Win32ErrorCode = win32Ret;
                    result.PowercfgExitCode = pcfgExit;
                    result.PowercfgStdErr = pcfgErr;

                    // 5. Authoritative Readback Verification directly from Windows
                    var (verifiedGuid, verifiedName) = GetActiveSchemeNative();
                    string verifiedGuidStr = NormalizeGuid(verifiedGuid.ToString());
                    result.ReadbackSchemeGuid = verifiedGuidStr;

                    if (verifiedGuid.Equals(targetGuid))
                    {
                        result.Success = true;
                        result.Verified = true;
                        result.ActiveSchemeVerified = true;
                        result.ActivationStatus = "APPLIED";
                        result.ActiveSchemeGuid = verifiedGuidStr;
                        result.ActiveSchemeName = verifiedName;
                        result.Message = $"Successfully activated and verified power scheme: {verifiedName} ({verifiedGuidStr})";

                        if (source == PowerPlanChangeSource.USER_REQUEST || source == PowerPlanChangeSource.RESTORE)
                        {
                            if (!IsAiManagedScheme(verifiedGuidStr, verifiedName))
                            {
                                StopBackgroundEnforcement($"Switched manually to '{verifiedName}'.");
                                var stCfg = GetStartupConfig();
                                if (stCfg.AutoEnableOnStartup || stCfg.ContinuousEnforcement)
                                {
                                    stCfg.AutoEnableOnStartup = false;
                                    stCfg.ContinuousEnforcement = false;
                                    stCfg.LastStartupExecutionTime = DateTime.UtcNow;
                                    stCfg.LastStartupExecutionResult = source == PowerPlanChangeSource.RESTORE ? "RESTORED" : "USER_SWITCHED";
                                    stCfg.LastStartupExecutionMessage = $"Switched manually to '{verifiedName}'; governor stopped.";
                                    SaveStartupConfig(stCfg);
                                }
                            }
                            lock (_lock)
                            {
                                UserLock.UserSelectedPlanGuid = verifiedGuidStr;
                                UserLock.UserSelectedPlanName = verifiedName;
                                UserLock.UserSelectedTimestamp = DateTime.UtcNow;
                                UserLock.UserSelectionSource = source;
                            }
                        }

                        AppendChangeLog(new PowerPlanChangeLogEntry
                        {
                            Timestamp = DateTime.UtcNow,
                            PreviousGuid = currentGuidStr,
                            PreviousName = currentName,
                            NewGuid = verifiedGuidStr,
                            NewName = verifiedName,
                            Source = source,
                            UserInitiated = (source == PowerPlanChangeSource.USER_REQUEST),
                            ThreadOrTask = Thread.CurrentThread.ManagedThreadId.ToString(),
                            Result = "SUCCESS",
                            Message = result.Message
                        });
                    }
                    else
                    {
                        // Rollback to previous scheme
                        if (currentGuid != Guid.Empty && !currentGuid.Equals(targetGuid))
                        {
                            await _backend.ActivateSchemeAsync(currentGuid, ct).ConfigureAwait(false);
                        }

                        var (rollbackActualGuid, rollbackActualName) = GetActiveSchemeNative();
                        string rollbackGuidStr = NormalizeGuid(rollbackActualGuid.ToString());
                        result.Success = false;
                        result.Verified = false;
                        result.ActiveSchemeVerified = false;
                        result.ActiveSchemeGuid = rollbackGuidStr;
                        result.ActiveSchemeName = rollbackActualName;
                        string errDetail = $"Win32={win32Ret}, powercfgExit={pcfgExit}" +
                            (string.IsNullOrWhiteSpace(result.PowercfgStdErr) ? string.Empty : $", err='{result.PowercfgStdErr}'");
                        result.Message = $"ACTIVATION FAILED ({errDetail}): Windows reports active scheme '{rollbackActualName}' ({rollbackGuidStr}), expected '{normalizedTargetGuid}'.";

                        AppendChangeLog(new PowerPlanChangeLogEntry
                        {
                            Timestamp = DateTime.UtcNow,
                            PreviousGuid = currentGuidStr,
                            PreviousName = currentName,
                            NewGuid = result.ActiveSchemeGuid,
                            NewName = result.ActiveSchemeName,
                            Source = source,
                            UserInitiated = (source == PowerPlanChangeSource.USER_REQUEST),
                            ThreadOrTask = Thread.CurrentThread.ManagedThreadId.ToString(),
                            Result = "FAILED",
                            Message = result.Message
                        });
                    }

                    lock (_lock) { LastActivationResult = result; }
                    return result;
                }
                finally
                {
                    lock (_lock)
                    {
                        _isApplyingScheme = false;
                    }
                }
            }, ct);
        }

        /// <summary>
        /// Creates or retrieves the dedicated ERROR AI MAX PERFORMANCE Windows power scheme
        /// (cloned from Windows Ultimate Performance), deduplicating any retired or extra Error Optimizer
        /// duplicates only after verification, enforcing 100% CPU Core Unparking AC/DC, and verifying activation.
        /// </summary>
        public async Task<PowerPlanOperationResult> CreateOrGetAiMaxPerformancePlanAsync(CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var hw = _backend.GetHostContext();
                var existingPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);

                var (retainedPlan, duplicateOwnedPlans) = SelectAiMaxRetentionAndDuplicates(existingPlans);
                string planName = AI_MAX_PERF_PLAN_NAME;
                string planDesc = $"Dedicated maximum responsiveness policy cloned from Windows Ultimate Performance for {hw.CpuName} ({hw.PhysicalCores} Cores, {hw.RamTotalGb:F0}GB RAM).";

                string? targetGuidStr = null;
                string baseGuidStrUsed = UltimatePerformanceGuid;

                // 1. Reuse/repair existing dedicated ERROR AI MAX PERFORMANCE scheme if valid; delete cleanly only if owned & corrupt
                if (retainedPlan != null && Guid.TryParse(retainedPlan.Guid, out Guid retainedGuid))
                {
                    if (_backend.IsSchemeReadable(retainedGuid))
                    {
                        targetGuidStr = NormalizeGuid(retainedPlan.Guid);
                        baseGuidStrUsed = !string.IsNullOrWhiteSpace(retainedPlan.BasePlanGuid)
                            ? NormalizeGuid(retainedPlan.BasePlanGuid)
                            : UltimatePerformanceGuid;

                        if (!string.Equals(retainedPlan.Name, planName, StringComparison.Ordinal))
                        {
                            await _backend.SetSchemeMetadataAsync(retainedGuid, planName, planDesc, ct).ConfigureAwait(false);
                        }
                    }
                    else if (!IsBuiltinScheme(retainedPlan.Guid) && retainedPlan.IsErrorOptimizerOwned)
                    {
                        await DeleteOwnedSchemeSafeAsync(retainedGuid, existingPlans, ct).ConfigureAwait(false);
                        existingPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                    }
                }
                else if (_backend.SchemeExists(AI_MAX_PERF_GUID))
                {
                    // Untracked/unnamed scheme already occupying canonical GUID -> repair if readable, else replace
                    if (_backend.IsSchemeReadable(AI_MAX_PERF_GUID))
                    {
                        await _backend.SetSchemeMetadataAsync(AI_MAX_PERF_GUID, planName, planDesc, ct).ConfigureAwait(false);
                        targetGuidStr = AI_MAX_PERF_GUID_STR;
                    }
                    else
                    {
                        await DeleteOwnedSchemeSafeAsync(AI_MAX_PERF_GUID, existingPlans, ct).ConfigureAwait(false);
                        existingPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                    }
                }

                // 2. Create only when no valid ERROR AI MAX PERFORMANCE scheme exists (cloning Windows Ultimate Performance first)
                if (string.IsNullOrWhiteSpace(targetGuidStr))
                {
                    var candidateBases = SelectBaseSchemeCandidates(existingPlans, UltimatePerformanceGuid, hw.IsModernStandby, hw.IsLaptop, preferUltimateTemplate: true);
                    baseGuidStrUsed = candidateBases.FirstOrDefault() ?? UltimatePerformanceGuid;

                    var createRes = await CreateCustomPowerPlanAsync(baseGuidStrUsed, planName, planDesc, "AI_MAX_PERFORMANCE", AI_MAX_PERF_GUID_STR, ct).ConfigureAwait(false);
                    if (!createRes.Success)
                    {
                        lock (_lock) { LastActivationResult = createRes; }
                        return createRes;
                    }

                    targetGuidStr = createRes.TargetSchemeGuid;
                    if (!string.IsNullOrWhiteSpace(createRes.BaseSchemeUsed))
                        baseGuidStrUsed = createRes.BaseSchemeUsed;
                }

                // Apply the deterministic capability-aware AI Max profile:
                // 1) Activate plan & verify active GUID, 2) Apply settings & enforce 100% Core Unparking AC/DC, 3) Read back & verify.
                if (!Guid.TryParse(targetGuidStr, out Guid schemeGuid))
                    return new PowerPlanOperationResult { Message = $"Invalid AI Max Performance scheme GUID: '{targetGuidStr}'." };

                var (settings, activationResult) = await ApplyAiMaxProfileAsync(schemeGuid, targetGuidStr, hw, ct).ConfigureAwait(false);

                FinalizePlanSettingsVerification(
                    activationResult,
                    settings,
                    baseGuidStrUsed,
                    hw.IsModernStandby,
                    $"{AI_MAX_PERF_PLAN_NAME} ({activationResult.ActiveSchemeName})");

                bool coreParkingOk = AiMaxPerformanceProfile.AreMandatoryCoreParkingSettingsVerified(
                    settings,
                    out string coreParkingErr,
                    allowUnsupportedOnModernStandby: hw.IsModernStandby,
                    isDesktop: !hw.IsLaptop);
                if (!coreParkingOk)
                {
                    activationResult.Success = false;
                    activationResult.Verified = false;
                    activationResult.Message = string.IsNullOrWhiteSpace(activationResult.Message)
                        ? $"Mandatory 100% CPU Core Unparking (AC/DC) verification failed: {coreParkingErr}"
                        : $"{activationResult.Message} Mandatory CPU Core Unparking check failed: {coreParkingErr}";
                }

                if (activationResult.ParkedLogicalProcessors > 0)
                    activationResult.Message += $" Windows or firmware still reports {activationResult.ParkedLogicalProcessors} parked logical processor(s).";

                if (activationResult.Success && activationResult.Verified)
                {
                    RecordOwnership(new PowerPlanOwnershipRecord
                    {
                        Guid = targetGuidStr,
                        BasePlanGuid = baseGuidStrUsed,
                        Name = planName,
                        PlanType = "AI_MAX_PERFORMANCE",
                        Owner = "ErrorOptimizer",
                        CreationTime = DateTime.UtcNow,
                        Version = "4.0"
                    });

                    // Clean up retired legacy a1b00001-... and any extra Error Optimizer duplicates ONLY AFTER verified activation
                    if (duplicateOwnedPlans.Count > 0)
                    {
                        foreach (var dup in duplicateOwnedPlans)
                        {
                            if (!NormalizeGuid(dup.Guid).Equals(targetGuidStr, StringComparison.OrdinalIgnoreCase) &&
                                dup.IsErrorOptimizerOwned &&
                                !IsBuiltinScheme(dup.Guid) &&
                                Guid.TryParse(dup.Guid, out Guid dupGuid))
                            {
                                await DeleteOwnedSchemeSafeAsync(dupGuid, existingPlans, ct).ConfigureAwait(false);
                            }
                        }
                    }

                    ConfigureGovernorForActiveAiPlan(targetGuidStr, string.IsNullOrWhiteSpace(activationResult.ActiveSchemeName) ? planName : activationResult.ActiveSchemeName);
                }

                lock (_lock) { LastActivationResult = activationResult; }
                return activationResult;
            }, ct);
        }

        /// <summary>
        /// Executes the complete AI Power Plan optimization workflow on startup/sign-in:
        /// selects ERROR AI MAX PERFORMANCE (AC / heavy workload) or Battery Efficiency (DC battery),
        /// applies & readback-verifies settings without redundant writes, starts background governor,
        /// and reports structured Planned/Executed/Verified/AlreadyOptimized/Skipped/Blocked/Failed counts.
        /// </summary>
        public async Task<StartupEngineExecutionSummary> ExecuteStartupPowerOptimizationAsync(CancellationToken ct = default)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var summary = new StartupEngineExecutionSummary
            {
                EngineId = "AI.PowerPlan",
                Enabled = true,
                Participated = true
            };
            summary.CanonicalTargets.Add("PowerPlan:Scheme");
            summary.CanonicalTargets.Add("PowerPlan:ProcessorPowerManagement");

            var (blocked, blockReason) = _backend.EvaluatePowerPlanSafety();
            if (blocked)
            {
                sw.Stop();
                summary.Status = "PARTIAL";
                summary.Blocked = 1;
                summary.Planned = 1;
                summary.DurationMs = sw.ElapsedMilliseconds;
                summary.Errors.Add(blockReason);
                summary.Summary = $"Blocked by Safety/Defender protection: {blockReason}";
                return summary;
            }

            using var lease = TargetExecutionCoordinator.Instance.TryAcquire("PowerPlan:Scheme", TimeSpan.FromSeconds(8));
            if (lease == null)
            {
                sw.Stop();
                summary.Status = "ALREADY_OPTIMIZED";
                summary.Skipped = 1;
                summary.Planned = 1;
                summary.DurationMs = sw.ElapsedMilliseconds;
                summary.Summary = "Deferred: PowerPlan:Scheme target is currently owned by a concurrent optimization workflow.";
                return summary;
            }

            try
            {
                // Respect explicit manual user plan selection if locked to a non-AI scheme
                UserPowerPlanLock userLock;
                lock (_lock) { userLock = UserLock; }
                var (curGuid, curName) = GetActiveSchemeNative();
                string curGuidStr = NormalizeGuid(curGuid.ToString());
                if (userLock.IsLocked &&
                    (userLock.UserSelectionSource == PowerPlanChangeSource.USER_REQUEST || userLock.UserSelectionSource == PowerPlanChangeSource.RESTORE) &&
                    !IsAiManagedScheme(userLock.UserSelectedPlanGuid, userLock.UserSelectedPlanName) &&
                    curGuidStr.Equals(NormalizeGuid(userLock.UserSelectedPlanGuid), StringComparison.OrdinalIgnoreCase))
                {
                    StartBackgroundEnforcement();
                    sw.Stop();
                    summary.Status = "ALREADY_OPTIMIZED";
                    summary.Planned = 1;
                    summary.Skipped = 1;
                    summary.DurationMs = sw.ElapsedMilliseconds;
                    summary.Summary = $"Respected explicit manual user power scheme '{curName}'.";
                    summary.Details.Add(summary.Summary);
                    return summary;
                }

                var hw = _backend.GetHostContext();
                bool isOnBattery = hw.IsLaptop && !hw.IsOnAcPower;
                bool hasHeavyWorkload = hw.HasHeavyWorkload;

                PowerPlanOperationResult opRes = (isOnBattery && !hasHeavyWorkload)
                    ? await CreateOrGetAiBatteryEfficiencyPlanAsync(ct).ConfigureAwait(false)
                    : await CreateOrGetAiMaxPerformancePlanAsync(ct).ConfigureAwait(false);

                sw.Stop();
                int settingTotal = opRes.VerifiedSettings.Count;
                int settingAlready = opRes.VerifiedSettings.Count(s => s.Supported && s.AlreadyOptimized && s.Verified);
                int settingExec = opRes.VerifiedSettings.Count(s => s.Supported && !s.AlreadyOptimized && s.Applied);
                int settingVer = opRes.VerifiedSettings.Count(s => s.Supported && s.Verified);
                int settingSkip = opRes.VerifiedSettings.Count(s => !s.Supported);
                int settingFail = opRes.VerifiedSettings.Count(s => s.Supported && !s.Verified);

                int schemePlanned = 1;
                int schemeAlready = (opRes.AlreadyActive && opRes.ActiveSchemeVerified) ? 1 : 0;
                int schemeExec = (!opRes.AlreadyActive && opRes.Success) ? 1 : 0;
                int schemeVer = opRes.ActiveSchemeVerified ? 1 : 0;
                int schemeFail = opRes.Success && opRes.ActiveSchemeVerified ? 0 : 1;

                summary.Planned = schemePlanned + settingTotal;
                summary.AlreadyOptimized = schemeAlready + settingAlready;
                summary.Executed = schemeExec + settingExec;
                summary.Verified = schemeVer + settingVer;
                summary.Skipped = settingSkip;
                summary.Failed = schemeFail + settingFail;
                summary.DurationMs = sw.ElapsedMilliseconds;

                if (!opRes.Success || !opRes.ActiveSchemeVerified)
                {
                    summary.Status = "FAILED";
                    summary.Errors.Add(opRes.Message);
                    summary.Summary = string.IsNullOrWhiteSpace(opRes.Message)
                        ? "Failed to activate & verify AI power plan."
                        : opRes.Message;
                }
                else
                {
                    StartBackgroundEnforcement(opRes.ActiveSchemeGuid, opRes.ActiveSchemeName);
                    summary.Status = summary.Failed > 0
                        ? "PARTIAL"
                        : summary.Executed > 0
                            ? "SUCCEEDED"
                            : "ALREADY_OPTIMIZED";
                    summary.Summary = $"AI Power Plan '{opRes.ActiveSchemeName}' active & verified ({summary.Verified}/{summary.Planned} verified; {summary.AlreadyOptimized} already optimal, {summary.Executed} updated, {summary.Skipped} unsupported).";
                    summary.Details.Add(summary.Summary);
                }
                return summary;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                summary.Status = "FAILED";
                summary.Failed++;
                summary.DurationMs = sw.ElapsedMilliseconds;
                summary.Errors.Add(ex.Message);
                summary.Summary = $"AI Power Plan startup optimization exception: {ex.Message}";
                return summary;
            }
        }

        /// <summary>
        /// Creates or retrieves the Error Optimizer AI — Battery Efficiency Windows power scheme,
        /// applies machine-specific tuned battery-saving settings, and activates it.
        /// Enforces explicit AC and DC values for every managed setting, exceeding Balanced efficiency while maintaining responsiveness.
        /// </summary>
        public async Task<PowerPlanOperationResult> CreateOrGetAiBatteryEfficiencyPlanAsync(CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var hwReport = HardwareAnalyzer.Instance.Collect(forceRefresh: true);
                var existingPlans = await DiscoverPowerPlansAsync(ct);
                bool isModernStandby = HardwareAnalyzer.IsModernStandbyPlatform();

                // Check if an AI Battery Efficiency plan already exists
                var existingBattery = existingPlans.FirstOrDefault(p =>
                    (p.Guid.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                     p.IsAiBatteryEfficiency ||
                     (p.IsErrorOptimizerOwned && p.Name.Contains("Battery Efficiency", StringComparison.OrdinalIgnoreCase))) &&
                    p.IsInstalled);

                string targetGuidStr;
                string baseGuidStrUsed = BalancedGuid;

                if (existingBattery != null)
                {
                    targetGuidStr = existingBattery.Guid;
                    baseGuidStrUsed = existingBattery.BasePlanGuid ?? (isModernStandby ? BalancedGuid : PowerSaverGuid);
                    if (Guid.TryParse(targetGuidStr, out Guid batGuid))
                    {
                        PowerWriteFriendlyName(IntPtr.Zero, ref batGuid, IntPtr.Zero, IntPtr.Zero, AI_BATTERY_PLAN_NAME, (uint)((AI_BATTERY_PLAN_NAME.Length + 1) * 2));
                        await TaskExecutionSupervisor.ExecuteProcessAsync(
                            GetPowercfgPath(),
                            $"-changename {targetGuidStr} \"{AI_BATTERY_PLAN_NAME}\"",
                            TimeSpan.FromSeconds(3),
                            externalCt: ct
                        );
                    }
                }
                else
                {
                    // Choose base scheme: Modern Standby requires Balanced; traditional S3 systems can use Power Saver if present
                    if (isModernStandby)
                    {
                        baseGuidStrUsed = BalancedGuid;
                    }
                    else
                    {
                        var saverPlan = existingPlans.FirstOrDefault(p => (p.Guid.Equals(PowerSaverGuid, StringComparison.OrdinalIgnoreCase) || p.Name.Equals("Power Saver", StringComparison.OrdinalIgnoreCase)) && p.IsInstalled);
                        baseGuidStrUsed = saverPlan?.Guid ?? BalancedGuid;
                    }

                    string planName = AI_BATTERY_PLAN_NAME;
                    string planDesc = $"Calibrated battery efficiency policy for {hwReport.CpuName} ({hwReport.PhysicalCores} Cores, {hwReport.RamTotalGb:F0}GB RAM).";

                    var createRes = await CreateCustomPowerPlanAsync(baseGuidStrUsed, planName, planDesc, "AI_BATTERY_EFFICIENCY", AI_BATTERY_GUID_STR, ct);
                    if (!createRes.Success) return createRes;
                    targetGuidStr = createRes.TargetSchemeGuid;
                }

                RecordOwnership(new PowerPlanOwnershipRecord
                {
                    Guid = targetGuidStr,
                    BasePlanGuid = baseGuidStrUsed,
                    Name = AI_BATTERY_PLAN_NAME,
                    PlanType = "AI_BATTERY_EFFICIENCY",
                    Owner = "ErrorOptimizer"
                });

                // Configure hardware-aware battery settings (explicit AC and DC values for every managed setting)
                var settings = new List<PowerPlanSettingItem>();
                if (Guid.TryParse(targetGuidStr, out Guid schemeGuid))
                {
                    // 1. Processor Min/Max: AC 5% min, 100% max; DC 5% min, 80% max (cuts top voltage tier while preserving UI responsiveness)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PROCTHROTTLEMIN, "Minimum Processor State", 5, 5, ct));
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PROCTHROTTLEMAX, "Maximum Processor State", 100, 80, ct));

                    // 2. System Cooling Policy: AC 1 (Active), DC 0 (Passive - reduces fan power on DC)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_SYSCOOLPOL, "System Cooling Policy", 1, 0, ct));

                    // 3. Processor Boost: AC 1 (Enabled), DC 0 (Disabled on DC - eliminates wattage spikes)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PERFBOOSTMODE, "Processor Performance Boost Mode", 1, 0, ct));

                    // 4. Energy Performance Preference (EPP): AC 50 (Balanced), DC 85 (Energy Saving on DC)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PERFEPP, "Energy Performance Preference", 50, 85, ct));

                    // 5. Core Parking: AC 50%, DC 25% (Park idle cores aggressively on DC)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_CPMINCORES, "Core Parking Minimum Cores", 50, 25, ct));

                    // 6. Disk Idle Timeout: AC 1200 (20 min), DC 180 (3 min)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_DISK_SUBGROUP, GUID_DISKIDLE, "Turn Off Hard Disk After", 1200, 180, ct));

                    // 7. PCIe ASPM: AC 1 (Moderate), DC 2 (Maximum Power Saving on DC)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PCIEXPRESS_SETTINGS_SUBGROUP, GUID_ASPM, "PCI Express Link State Power Management", 1, 2, ct));

                    // 8. Video Idle Timeout: AC 600 (10 min), DC 120 (2 min)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_VIDEO_SUBGROUP, GUID_VIDEOIDLE, "Turn Off Display After", 600, 120, ct));

                    // 9. Sleep Standby Timeout: AC 1800 (30 min), DC 300 (5 min)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_SLEEP_SUBGROUP, GUID_STANDBYIDLE, "Sleep After", 1800, 300, ct));

                    // 10. Wireless Adapter Power Saving: AC 0 (Maximum Performance), DC 3 (Maximum Power Saving on DC)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_WIRELESS_SUBGROUP, GUID_WIRELESS_POWERSAVE, "Wireless Adapter Power Saving Mode", 0, 3, ct));

                    // 11. USB Selective Suspend: AC 1 (Enabled), DC 1 (Enabled)
                    settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_USB_SUBGROUP, GUID_USB_SELECTIVE_SUSPEND, "USB Selective Suspend", 1, 1, ct));
                }

                // Activate the newly created plan
                var activationResult = await ApplyPowerPlanAsync(targetGuidStr, PowerPlanChangeSource.AI_POLICY, ct);
                FinalizePlanSettingsVerification(
                    activationResult,
                    settings,
                    baseGuidStrUsed,
                    isModernStandby,
                    $"AI Battery Efficiency ({activationResult.ActiveSchemeName})");

                LockActivation:
                if (activationResult.Success && activationResult.Verified)
                {
                    ConfigureGovernorForActiveAiPlan(targetGuidStr, activationResult.ActiveSchemeName);
                }

                lock (_lock) { LastActivationResult = activationResult; }
                return activationResult;
            }, ct);
        }

        /// <summary>
        /// Legacy alias routing to CreateOrGetAiMaxPerformancePlanAsync.
        /// </summary>
        public async Task<PowerPlanOperationResult> CreateCustomAiPlanAsync(CancellationToken ct = default)
        {
            return await CreateOrGetAiMaxPerformancePlanAsync(ct);
        }

        /// <summary>
        /// Creates (or idempotently repairs/reuses when <paramref name="desiredGuidStr"/> already exists) a named custom
        /// power plan duplicated from the first valid installed base scheme candidate, verified on readback, and ownership tagged.
        /// </summary>
        public async Task<PowerPlanOperationResult> CreateCustomPowerPlanAsync(
            string baseSchemeGuidStr,
            string planName,
            string planDesc,
            string planType = "CUSTOM",
            string? desiredGuidStr = null,
            CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var result = new PowerPlanOperationResult();
                string requestedBase = NormalizeGuid(baseSchemeGuidStr);
                if (string.IsNullOrWhiteSpace(planName)) planName = "Error Optimizer Custom Performance";
                if (string.IsNullOrWhiteSpace(planDesc)) planDesc = "Custom calibrated Windows power plan.";

                _backend.DemandMutation("create power plan");

                var installedPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                Guid desiredGuid = Guid.Empty;
                bool hasDesiredGuid = !string.IsNullOrWhiteSpace(desiredGuidStr) && Guid.TryParse(desiredGuidStr, out desiredGuid);
                string normDesired = hasDesiredGuid ? NormalizeGuid(desiredGuid.ToString()) : string.Empty;

                // 0. If the target GUID already exists in Windows, reuse/repair instead of failing on -duplicatescheme collision
                if (hasDesiredGuid && _backend.SchemeExists(desiredGuid))
                {
                    if (_backend.IsSchemeReadable(desiredGuid))
                    {
                        await _backend.SetSchemeMetadataAsync(desiredGuid, planName, planDesc, ct).ConfigureAwait(false);
                        string reusedBase = !string.IsNullOrWhiteSpace(requestedBase) ? requestedBase : BalancedGuid;
                        RecordOwnership(new PowerPlanOwnershipRecord
                        {
                            Guid = normDesired,
                            BasePlanGuid = reusedBase,
                            Name = planName,
                            PlanType = planType,
                            Owner = "ErrorOptimizer",
                            CreationTime = DateTime.UtcNow,
                            Version = "4.0"
                        });

                        result.Success = true;
                        result.Verified = true;
                        result.TargetSchemeGuid = normDesired;
                        result.ActiveSchemeGuid = normDesired;
                        result.ActiveSchemeName = planName;
                        result.BaseSchemeUsed = reusedBase;
                        result.Message = $"Power plan '{planName}' verified and reused ({normDesired}).";
                        return result;
                    }

                    if (!IsBuiltinScheme(normDesired))
                    {
                        await DeleteOwnedSchemeSafeAsync(desiredGuid, installedPlans, ct).ConfigureAwait(false);
                        installedPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                    }
                }

                // 1. Ordered candidate base schemes (AI Max prefers Windows Ultimate Performance template first, with safe fallbacks)
                bool preferUltimateTemplate = string.Equals(requestedBase, UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                                              string.Equals(planType, "AI_MAX_PERFORMANCE", StringComparison.OrdinalIgnoreCase);
                var hwCtx = _backend.GetHostContext();
                var candidateBases = SelectBaseSchemeCandidates(
                    installedPlans,
                    requestedBase,
                    hwCtx.IsModernStandby,
                    hwCtx.IsLaptop,
                    preferUltimateTemplate: preferUltimateTemplate);
                if (candidateBases.Count == 0 && !string.IsNullOrWhiteSpace(requestedBase))
                {
                    candidateBases.Add(requestedBase);
                }

                Guid newSchemeGuid = Guid.Empty;
                string usedBaseGuidStr = candidateBases.FirstOrDefault() ?? BalancedGuid;
                string? lastDupErr = null;
                int? lastDupExit = null;

                foreach (string candidateBaseStr in candidateBases)
                {
                    if (!Guid.TryParse(candidateBaseStr, out Guid candidateBaseGuid))
                        continue;

                    var (dupOk, candidateCreated, exitCode, stdErr) = await _backend.DuplicateSchemeAsync(
                        candidateBaseGuid,
                        hasDesiredGuid ? desiredGuid : null,
                        ct).ConfigureAwait(false);
                    lastDupExit = exitCode;
                    if (!string.IsNullOrWhiteSpace(stdErr))
                        lastDupErr = stdErr;

                    if (dupOk && candidateCreated != Guid.Empty && _backend.SchemeExists(candidateCreated) && _backend.IsSchemeReadable(candidateCreated))
                    {
                        newSchemeGuid = candidateCreated;
                        usedBaseGuidStr = candidateBaseStr;
                        break;
                    }

                    // Clean up partial corrupt scheme before trying next base
                    if (candidateCreated != Guid.Empty && !IsBuiltinScheme(NormalizeGuid(candidateCreated.ToString())))
                    {
                        await DeleteOwnedSchemeSafeAsync(candidateCreated, installedPlans, ct).ConfigureAwait(false);
                    }
                }

                if (newSchemeGuid == Guid.Empty)
                {
                    result.Success = false;
                    result.PowercfgExitCode = lastDupExit;
                    result.PowercfgStdErr = lastDupErr;
                    result.Message = string.IsNullOrWhiteSpace(lastDupErr)
                        ? "Windows failed to duplicate base power scheme."
                        : $"Windows failed to duplicate base power scheme: {lastDupErr}";
                    return result;
                }

                string newGuidStr = NormalizeGuid(newSchemeGuid.ToString());

                // 4. Persist Ownership Record immediately
                RecordOwnership(new PowerPlanOwnershipRecord
                {
                    Guid = newGuidStr,
                    BasePlanGuid = usedBaseGuidStr,
                    Name = planName,
                    PlanType = planType,
                    Owner = "ErrorOptimizer",
                    CreationTime = DateTime.UtcNow,
                    Version = "4.0"
                });

                // 5. Rename Scheme via active backend
                await _backend.SetSchemeMetadataAsync(newSchemeGuid, planName, planDesc, ct).ConfigureAwait(false);

                result.Success = true;
                result.Verified = true;
                result.TargetSchemeGuid = newGuidStr;
                result.ActiveSchemeGuid = newGuidStr;
                result.ActiveSchemeName = planName;
                result.BaseSchemeUsed = usedBaseGuidStr;
                result.Message = $"Custom power plan '{planName}' created successfully ({newGuidStr}).";

                return result;
            }, ct);
        }

        /// <summary>
        /// Creates a user-configured Windows power plan from a chosen base scheme, applies and verifies
        /// processor min/max states and cooling policy via readback, and activates the new scheme.
        /// </summary>
        public async Task<PowerPlanOperationResult> CreateConfiguredCustomPlanAsync(
            string? baseScheme,
            string planName,
            int cpuMinPercent,
            int cpuMaxPercent,
            string? coolingPolicy,
            CancellationToken ct = default)
        {
            string trimmedName = string.IsNullOrWhiteSpace(planName) ? "Error Optimizer Custom Performance" : planName.Trim();
            int clampedMin = Math.Clamp(cpuMinPercent, 0, 100);
            int clampedMax = Math.Clamp(Math.Max(clampedMin, cpuMaxPercent), 0, 100);
            bool isPassive = string.Equals(coolingPolicy?.Trim(), "Passive", StringComparison.OrdinalIgnoreCase);

            string baseLower = (baseScheme ?? string.Empty).Trim().ToLowerInvariant();
            string baseGuid = baseLower switch
            {
                var s when s.Contains("ultimate") => UltimatePerformanceGuid,
                var s when s.Contains("high") => HighPerformanceGuid,
                var s when s.Contains("saver") => PowerSaverGuid,
                var s when s.Contains("balanced") => BalancedGuid,
                _ => string.IsNullOrWhiteSpace(NormalizeGuid(baseScheme ?? string.Empty)) ? HighPerformanceGuid : NormalizeGuid(baseScheme!)
            };

            string desc = $"User-configured Windows power scheme ({clampedMin}%-{clampedMax}% CPU, {(isPassive ? "Passive" : "Active")} cooling).";
            var existingPlans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
            var existingSameName = existingPlans.FirstOrDefault(p =>
                p.IsInstalled &&
                p.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase));

            string? targetGuidStr = existingSameName?.Guid;
            if (string.IsNullOrWhiteSpace(targetGuidStr))
            {
                var created = await CreateCustomPowerPlanAsync(baseGuid, trimmedName, desc, "CUSTOM_USER", null, ct).ConfigureAwait(false);
                if (!created.Success || string.IsNullOrWhiteSpace(created.TargetSchemeGuid))
                {
                    return created;
                }
                targetGuidStr = created.TargetSchemeGuid;
            }

            var settings = new List<PowerPlanSettingItem>();
            if (Guid.TryParse(targetGuidStr, out Guid schemeGuid))
            {
                settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PROCTHROTTLEMIN, "Minimum Processor State", (uint)clampedMin, (uint)clampedMin, ct).ConfigureAwait(false));
                settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_PROCTHROTTLEMAX, "Maximum Processor State", (uint)clampedMax, (uint)clampedMax, ct).ConfigureAwait(false));
                uint coolVal = isPassive ? 0u : 1u;
                settings.Add(await ApplyAndVerifySettingAsync(schemeGuid, GUID_PROCESSOR_SETTINGS_SUBGROUP, GUID_SYSCOOLPOL, "System Cooling Policy", coolVal, coolVal, ct).ConfigureAwait(false));
            }

            var activationResult = await ApplyPowerPlanAsync(targetGuidStr, PowerPlanChangeSource.USER_REQUEST, ct).ConfigureAwait(false);
            FinalizePlanSettingsVerification(
                activationResult,
                settings,
                baseGuid,
                HardwareAnalyzer.IsModernStandbyPlatform(),
                $"Custom power plan '{trimmedName}' ({clampedMin}%-{clampedMax}% CPU, {(isPassive ? "Passive" : "Active")} cooling)");
            lock (_lock) { LastActivationResult = activationResult; }
            return activationResult;
        }

        public static void FinalizePlanSettingsVerification(
            PowerPlanOperationResult activationResult,
            List<PowerPlanSettingItem> settings,
            string? baseSchemeUsed,
            bool isModernStandby,
            string planLabel)
        {
            activationResult.VerifiedSettings = settings;
            activationResult.SettingsTotal = settings.Count;
            activationResult.VerifiedSettingNames = settings.Where(s => s.Verified).Select(s => s.Name).ToList();
            activationResult.UnsupportedSettingNames = settings.Where(s => !s.Supported).Select(s => s.Name).ToList();
            activationResult.PlatformConstrainedSettingNames = settings
                .Where(s => s.Supported && !s.Verified && s.PlatformConstrained)
                .Select(s => $"{s.Name} (AC={s.CurrentAC}%, DC={s.CurrentDC}%, Max={s.MaxValue}%)")
                .ToList();
            activationResult.FailedSettingNames = settings
                .Where(s => s.Supported && !s.Verified && !s.PlatformConstrained)
                .Select(s => s.Name)
                .ToList();
            activationResult.SettingsVerified = activationResult.VerifiedSettingNames.Count;
            activationResult.SettingsUnsupported = activationResult.UnsupportedSettingNames.Count;
            activationResult.SettingsPlatformConstrained = activationResult.PlatformConstrainedSettingNames.Count;
            activationResult.SettingsFailed = activationResult.FailedSettingNames.Count;
            activationResult.BaseSchemeUsed = baseSchemeUsed;
            activationResult.ModernStandbyDetected = isModernStandby;
            activationResult.ActiveSchemeVerified = activationResult.Verified;

            if (!activationResult.Success || !activationResult.Verified)
            {
                activationResult.ActivationStatus = "FAILED";
                return;
            }

            if (activationResult.SettingsTotal > 0 &&
                (activationResult.SettingsUnsupported > 0 || activationResult.SettingsPlatformConstrained > 0 || activationResult.SettingsFailed > 0))
            {
                bool onlyPlatformConstrained = activationResult.SettingsUnsupported == 0 &&
                                               activationResult.SettingsFailed == 0 &&
                                               activationResult.SettingsPlatformConstrained > 0;
                activationResult.ActivationStatus = onlyPlatformConstrained ? "PLATFORM_CONSTRAINED" : "PARTIALLY_APPLIED";
                var parts = new List<string>
                {
                    $"{activationResult.SettingsVerified}/{activationResult.SettingsTotal} settings confirmed"
                };
                if (activationResult.SettingsPlatformConstrained > 0)
                    parts.Add($"{activationResult.SettingsPlatformConstrained} applied with platform limit: {string.Join(", ", activationResult.PlatformConstrainedSettingNames)}");
                if (activationResult.SettingsUnsupported > 0)
                    parts.Add($"{activationResult.SettingsUnsupported} unsupported: {string.Join(", ", activationResult.UnsupportedSettingNames)}");
                if (activationResult.SettingsFailed > 0)
                    parts.Add($"{activationResult.SettingsFailed} failed: {string.Join(", ", activationResult.FailedSettingNames)}");

                string statusPrefix = onlyPlatformConstrained ? "Applied with Platform Limit" : "Partial setting verification";
                activationResult.Message = $"{planLabel} active scheme verified. {statusPrefix} — {string.Join("; ", parts)}.";
            }
            else if (activationResult.SettingsTotal > 0)
            {
                bool changedValues = settings.Any(s => s.Applied && !s.AlreadyOptimized);
                activationResult.ActivationStatus = activationResult.AlreadyActive && !changedValues ? "ALREADY_OPTIMAL" : "APPLIED";
                activationResult.Message = $"{planLabel} activated and verified ({activationResult.SettingsVerified}/{activationResult.SettingsTotal} settings confirmed).";
            }
            else
            {
                activationResult.ActivationStatus = activationResult.AlreadyActive ? "ALREADY_OPTIMAL" : "APPLIED";
            }
        }

        /// <summary>
        /// Updates a specific AC/DC power setting on a scheme, verifies readback value, and returns verified status.
        /// </summary>
        public async Task<PowerPlanOperationResult> UpdatePlanSettingAsync(
            string schemeGuidStr,
            Guid subGroupGuid,
            Guid settingGuid,
            string settingName,
            uint targetAC,
            uint targetDC,
            CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var result = new PowerPlanOperationResult();
                string normGuid = NormalizeGuid(schemeGuidStr);

                if (!Guid.TryParse(normGuid, out Guid schemeGuid))
                {
                    result.Success = false;
                    result.Message = $"Invalid scheme GUID: '{schemeGuidStr}'.";
                    return result;
                }

                uint retAc = PowerWriteACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, targetAC);
                uint retDc = PowerWriteDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, targetDC);

                // Also call powercfg -setacvalueindex and -setdcvalueindex to sync with shell
                await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-setacvalueindex {normGuid} {subGroupGuid} {settingGuid} {targetAC}",
                    TimeSpan.FromSeconds(3),
                    externalCt: ct
                );
                await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-setdcvalueindex {normGuid} {subGroupGuid} {settingGuid} {targetDC}",
                    TimeSpan.FromSeconds(3),
                    externalCt: ct
                );

                // Readback verification
                uint readAc = 0, readDc = 0;
                uint readRetAc = PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, out readAc);
                uint readRetDc = PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroupGuid, ref settingGuid, out readDc);

                bool verified = (readRetAc == 0 && readAc == targetAC) && (readRetDc == 0 && readDc == targetDC);

                result.Success = verified;
                result.Verified = verified;
                result.TargetSchemeGuid = normGuid;
                result.Message = verified
                    ? $"Setting '{settingName}' applied and verified: AC={readAc}, DC={readDc}."
                    : $"Verification failed for '{settingName}': AC target={targetAC}/read={readAc}, DC target={targetDC}/read={readDc}.";

                result.VerifiedSettings.Add(new PowerPlanSettingItem
                {
                    SettingGuid = settingGuid,
                    SubgroupGuid = subGroupGuid,
                    Name = settingName,
                    CurrentAC = readAc,
                    TargetAC = targetAC,
                    CurrentDC = readDc,
                    TargetDC = targetDC,
                    Applied = (retAc == 0 && retDc == 0),
                    Verified = verified
                });

                return result;
            }, ct);
        }

        /// <summary>
        /// Deletes a custom power scheme created by Error Optimizer.
        /// Windows/OEM/Builtin plans are strictly protected from deletion.
        /// </summary>
        public async Task<PowerPlanOperationResult> DeleteCustomAiPlanAsync(string guidStr, CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var result = new PowerPlanOperationResult();
                string normGuid = NormalizeGuid(guidStr);

                if (!Guid.TryParse(normGuid, out Guid schemeGuid))
                {
                    result.Success = false;
                    result.Message = "Invalid GUID.";
                    return result;
                }

                // Protected: Never delete Windows built-in or OEM standard plans
                if (IsBuiltinScheme(normGuid))
                {
                    result.Success = false;
                    result.Message = "Cannot delete: Windows built-in power schemes are protected.";
                    return result;
                }

                // Verify Error Optimizer ownership
                var owned = GetOwnershipRecords();
                if (!owned.ContainsKey(normGuid))
                {
                    result.Success = false;
                    result.Message = "Cannot delete: Plan is not owned by Error Optimizer.";
                    return result;
                }

                // If this plan was configured for startup auto-apply, clear it immediately
                var startupConfig = GetStartupConfig();
                if (normGuid.Equals(NormalizeGuid(startupConfig.StartupPowerPlanGuid), StringComparison.OrdinalIgnoreCase))
                {
                    startupConfig.StartupPowerPlanGuid = string.Empty;
                    startupConfig.StartupPowerPlanName = string.Empty;
                    startupConfig.AutoEnableOnStartup = false;
                    startupConfig.LastStartupExecutionResult = "PLAN DELETED";
                    startupConfig.LastStartupExecutionMessage = "Startup power plan was deleted by user.";
                    SaveStartupConfig(startupConfig);
                }

                // If currently active, switch back to Balanced first
                var (currentGuid, _) = GetActiveSchemeNative();
                if (currentGuid.Equals(schemeGuid))
                {
                    await ApplyPowerPlanAsync(BalancedGuid, PowerPlanChangeSource.RESTORE, ct);
                }

                // Delete via Native Win32 API
                uint delRet = PowerDeleteScheme(IntPtr.Zero, ref schemeGuid);

                // Fallback CLI delete
                if (delRet != 0)
                {
                    await TaskExecutionSupervisor.ExecuteProcessAsync(
                        GetPowercfgPath(),
                        $"-deletescheme {normGuid}",
                        TimeSpan.FromSeconds(5),
                        externalCt: ct
                    );
                }

                RemoveOwnership(normGuid);

                // Verify deletion from Windows
                var remainingPlans = await DiscoverPowerPlansAsync(ct);
                bool stillExists = remainingPlans.Any(p => p.Guid.Equals(normGuid, StringComparison.OrdinalIgnoreCase) && p.IsInstalled);

                if (!stillExists)
                {
                    result.Success = true;
                    result.Verified = true;
                    result.Message = "Custom power plan deleted and verified removed from Windows.";
                }
                else
                {
                    result.Success = false;
                    result.Verified = false;
                    result.Message = "Warning: Windows still reports the power scheme after deletion.";
                }

                return result;
            }, ct);
        }

        #region Startup Auto-Apply Configuration & Execution

        public StartupPowerPlanConfig GetStartupConfig() => _backend.GetStartupConfig();

        public void SaveStartupConfig(StartupPowerPlanConfig config) => _backend.SaveStartupConfig(config);

        private static StartupPowerPlanConfig GetStartupConfigDirect()
        {
            var config = new StartupPowerPlanConfig();
            try
            {
                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(REG_POWER_CONFIG_KEY, writable: false, out _, out _);
                if (key != null)
                {
                    config.StartupPowerPlanGuid = key.GetValue("StartupPowerPlanGuid")?.ToString() ?? string.Empty;
                    config.StartupPowerPlanName = key.GetValue("StartupPowerPlanName")?.ToString() ?? string.Empty;
                    config.AutoEnableOnStartup = (key.GetValue("AutoEnableOnStartup")?.ToString() ?? "0") == "1";
                    config.ContinuousEnforcement = (key.GetValue("ContinuousEnforcement")?.ToString() ?? "0") == "1";
                    config.LastStartupExecutionResult = key.GetValue("LastStartupExecutionResult")?.ToString() ?? "READY";
                    config.LastStartupExecutionMessage = key.GetValue("LastStartupExecutionMessage")?.ToString() ?? string.Empty;
                    if (DateTime.TryParse(key.GetValue("LastStartupExecutionTime")?.ToString(), out var dt))
                    {
                        config.LastStartupExecutionTime = dt;
                    }
                }
            }
            catch { }
            return config;
        }

        private static void SaveStartupConfigDirect(StartupPowerPlanConfig config)
        {
            try
            {
                using var key = Session0RegistryHelper.CreateCurrentUserSubKey(REG_POWER_CONFIG_KEY, out _, out _);
                if (key != null)
                {
                    key.SetValue("StartupPowerPlanGuid", config.StartupPowerPlanGuid ?? string.Empty);
                    key.SetValue("StartupPowerPlanName", config.StartupPowerPlanName ?? string.Empty);
                    key.SetValue("AutoEnableOnStartup", config.AutoEnableOnStartup ? "1" : "0");
                    key.SetValue("ContinuousEnforcement", config.ContinuousEnforcement ? "1" : "0");
                    key.SetValue("LastStartupExecutionResult", config.LastStartupExecutionResult ?? "READY");
                    key.SetValue("LastStartupExecutionMessage", config.LastStartupExecutionMessage ?? string.Empty);
                    if (config.LastStartupExecutionTime.HasValue)
                    {
                        key.SetValue("LastStartupExecutionTime", config.LastStartupExecutionTime.Value.ToString("o"));
                    }
                }
            }
            catch { }
        }

        public bool IsBackgroundEnforcementRunning
        {
            get
            {
                lock (_lock)
                {
                    return _enforcementTask != null &&
                           !_enforcementTask.IsCompleted &&
                           _enforcementCts != null &&
                           !_enforcementCts.IsCancellationRequested;
                }
            }
        }

        private void ConfigureGovernorForActiveAiPlan(string planGuid, string planName)
        {
            string normGuid = NormalizeGuid(planGuid);
            var cfg = GetStartupConfig();
            cfg.StartupPowerPlanGuid = normGuid;
            cfg.StartupPowerPlanName = string.IsNullOrWhiteSpace(planName) ? "Error Optimizer AI Plan" : planName;
            cfg.AutoEnableOnStartup = true;
            cfg.ContinuousEnforcement = true;
            cfg.LastStartupExecutionTime = DateTime.UtcNow;
            cfg.LastStartupExecutionResult = "ACTIVE & GOVERNED";
            cfg.LastStartupExecutionMessage = $"Active AI scheme '{cfg.StartupPowerPlanName}' governed cleanly.";
            SaveStartupConfig(cfg);

            lock (_lock)
            {
                _governorTargetGuid = normGuid;
                _governorTargetName = cfg.StartupPowerPlanName;
                _governorLastError = null;
                _governorLastAction = $"Started governor for '{cfg.StartupPowerPlanName}'";
                UserLock.UserSelectedPlanGuid = normGuid;
                UserLock.UserSelectedPlanName = cfg.StartupPowerPlanName;
                UserLock.UserSelectedTimestamp = DateTime.UtcNow;
                UserLock.UserSelectionSource = PowerPlanChangeSource.AI_POLICY;
            }

            StartBackgroundEnforcement(normGuid, cfg.StartupPowerPlanName);
        }

        public void StartBackgroundEnforcement(string? targetGuid = null, string? targetName = null)
        {
            var (aiEnabled, _, _) = _backend.GetAiPolicyState();
            if (!aiEnabled)
            {
                StopBackgroundEnforcement("Master AI Optimization is disabled.");
                return;
            }

            lock (_lock)
            {
                if (!string.IsNullOrWhiteSpace(targetGuid))
                {
                    _governorTargetGuid = NormalizeGuid(targetGuid);
                    if (!string.IsNullOrWhiteSpace(targetName))
                        _governorTargetName = targetName;
                }
                else if (string.IsNullOrWhiteSpace(_governorTargetGuid))
                {
                    var cfg = GetStartupConfig();
                    if (!string.IsNullOrWhiteSpace(cfg.StartupPowerPlanGuid))
                    {
                        _governorTargetGuid = NormalizeGuid(cfg.StartupPowerPlanGuid);
                        _governorTargetName = cfg.StartupPowerPlanName;
                    }
                }

                if (_enforcementTask != null && !_enforcementTask.IsCompleted &&
                    _enforcementCts != null && !_enforcementCts.IsCancellationRequested)
                {
                    return;
                }

                try { _enforcementCts?.Dispose(); } catch { }
                var cts = new CancellationTokenSource();
                _enforcementCts = cts;
                _governorLastError = null;
                _enforcementTask = Task.Run(() => BackgroundEnforcementLoopAsync(cts.Token));
            }
        }

        public void StopBackgroundEnforcement(string? reason = null)
        {
            CancellationTokenSource? oldCts;
            lock (_lock)
            {
                oldCts = _enforcementCts;
                _enforcementCts = null;
                _enforcementTask = null;
                _governorTargetGuid = null;
                _governorTargetName = null;
                if (!string.IsNullOrWhiteSpace(reason))
                    _governorLastAction = reason;
                else
                    _governorLastAction = "Governor stopped.";
            }

            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }
            }
        }

        private async Task BackgroundEnforcementLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    bool keepRunning = await ReconcileGovernorTickAsync(ct).ConfigureAwait(false);
                    if (!keepRunning)
                        break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (_lock)
                    {
                        _governorLastError = ex.Message;
                        _governorLastAction = $"Governor error: {ex.Message}";
                    }
                }

                try { await Task.Delay(10000, ct); } // Check every 10 seconds
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>
        /// Runs a single bounded governor reconciliation tick: restores the active AI plan after external switches
        /// and idempotently reconciles drifted ERROR AI MAX PERFORMANCE settings without redundant writes.
        /// Returns false when AI Optimization or AI Power Plan policy is disabled and monitoring should stop.
        /// </summary>
        internal async Task<bool> ReconcileGovernorTickAsync(CancellationToken ct = default)
        {
            var (aiEnabled, powerPlanFeatureEnabled, powerPlanPolicyEnabled) = _backend.GetAiPolicyState();
            if (!aiEnabled || !powerPlanFeatureEnabled)
            {
                lock (_lock)
                {
                    _governorLastAction = !aiEnabled
                        ? "Governor stopped because Master AI Optimization is disabled."
                        : "Governor stopped because AI Power Plan feature is disabled.";
                    _enforcementTask = null;
                }
                return false;
            }

            bool applying;
            string? lockedGuid;
            PowerPlanChangeSource lockedSource;
            string? inMemTargetGuid;
            lock (_lock)
            {
                applying = _isApplyingScheme;
                lockedGuid = UserLock.UserSelectedPlanGuid;
                lockedSource = UserLock.UserSelectionSource;
                inMemTargetGuid = _governorTargetGuid;
                _governorLastCheckUtc = DateTime.UtcNow;
            }

            var config = GetStartupConfig();
            string? effectiveTarget = !string.IsNullOrWhiteSpace(inMemTargetGuid)
                ? inMemTargetGuid
                : ((config.AutoEnableOnStartup || config.ContinuousEnforcement) && !string.IsNullOrWhiteSpace(config.StartupPowerPlanGuid)
                    ? NormalizeGuid(config.StartupPowerPlanGuid)
                    : null);

            if (!string.IsNullOrWhiteSpace(effectiveTarget) &&
                NormalizeGuid(effectiveTarget).Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) &&
                _backend.SchemeExists(AI_MAX_PERF_GUID))
            {
                effectiveTarget = AI_MAX_PERF_GUID_STR;
                config.StartupPowerPlanGuid = AI_MAX_PERF_GUID_STR;
                config.StartupPowerPlanName = AI_MAX_PERF_PLAN_NAME;
                SaveStartupConfig(config);
                lock (_lock)
                {
                    _governorTargetGuid = AI_MAX_PERF_GUID_STR;
                    _governorTargetName = AI_MAX_PERF_PLAN_NAME;
                }
            }

            // Enforce when an AI plan target is armed (either via ContinuousEnforcement or explicit PowerPlan policy)
            if (!applying && !string.IsNullOrWhiteSpace(effectiveTarget) &&
                (powerPlanPolicyEnabled || config.ContinuousEnforcement || !string.IsNullOrWhiteSpace(inMemTargetGuid)))
            {
                string targetGuidStr = NormalizeGuid(effectiveTarget);

                // Respect an explicit manual user selection when it differs from the governor plan
                bool overriddenByUser = !string.IsNullOrWhiteSpace(lockedGuid) &&
                                        (lockedSource == PowerPlanChangeSource.USER_REQUEST || lockedSource == PowerPlanChangeSource.RESTORE) &&
                                        !NormalizeGuid(lockedGuid).Equals(targetGuidStr, StringComparison.OrdinalIgnoreCase);

                if (!overriddenByUser)
                {
                    var (currentGuid, _) = GetActiveSchemeNative();
                    string currentGuidStr = NormalizeGuid(currentGuid.ToString());

                    if (!currentGuidStr.Equals(targetGuidStr, StringComparison.OrdinalIgnoreCase))
                    {
                        var applyResult = await ApplyPowerPlanAsync(targetGuidStr, PowerPlanChangeSource.AI_POLICY, ct).ConfigureAwait(false);
                        if (applyResult.Success && applyResult.Verified)
                        {
                            if (targetGuidStr.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                            {
                                await ReconcileDriftedAiMaxSettingsAsync(AI_MAX_PERF_GUID, AI_MAX_PERF_GUID_STR, ct).ConfigureAwait(false);
                            }

                            lock (_lock)
                            {
                                _governorLastError = null;
                                _governorLastAction = $"Re-enforced '{applyResult.ActiveSchemeName}' after external change.";
                            }
                            config.LastStartupExecutionTime = DateTime.UtcNow;
                            config.LastStartupExecutionResult = "ENFORCED & VERIFIED";
                            config.LastStartupExecutionMessage = $"AI Power Plan automatically re-enforced '{applyResult.ActiveSchemeName}' after detecting external change.";
                            SaveStartupConfig(config);
                        }
                        else
                        {
                            lock (_lock)
                            {
                                _governorLastError = applyResult.Message;
                                _governorLastAction = $"Enforcement failed: {applyResult.Message}";
                            }
                        }
                    }
                    else if (targetGuidStr.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                    {
                        var (anyDrifted, reconciled) = await ReconcileDriftedAiMaxSettingsAsync(AI_MAX_PERF_GUID, AI_MAX_PERF_GUID_STR, ct).ConfigureAwait(false);
                        if (anyDrifted)
                        {
                            var hwReconcile = _backend.GetHostContext();
                            bool coreParkingOk = AiMaxPerformanceProfile.AreMandatoryCoreParkingSettingsVerified(
                                reconciled,
                                out string coreErr,
                                allowUnsupportedOnModernStandby: hwReconcile.IsModernStandby,
                                isDesktop: !hwReconcile.IsLaptop);
                            lock (_lock)
                            {
                                _governorLastError = coreParkingOk ? null : coreErr;
                                _governorLastAction = coreParkingOk
                                    ? $"Reconciled drifted settings on '{AI_MAX_PERF_PLAN_NAME}'."
                                    : $"Partial reconciliation on '{AI_MAX_PERF_PLAN_NAME}': {coreErr}";
                            }
                        }
                    }
                }
            }

            return true;
        }

        public async Task<PowerPlanOperationResult> SetStartupAutoEnableAsync(string targetGuidStr, bool enable, CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var result = new PowerPlanOperationResult();
                string normGuid = NormalizeGuid(targetGuidStr);
                var config = GetStartupConfig();

                if (enable)
                {
                    if (string.IsNullOrWhiteSpace(normGuid) || !Guid.TryParse(normGuid, out Guid parsedGuid))
                    {
                        result.Success = false;
                        result.Message = $"Invalid target GUID: '{targetGuidStr}'.";
                        return result;
                    }

                    var plans = await DiscoverPowerPlansAsync(ct);
                    var match = plans.FirstOrDefault(p => p.Guid.Equals(normGuid, StringComparison.OrdinalIgnoreCase));
                    if (match == null || !match.IsInstalled)
                    {
                        result.Success = false;
                        result.Message = $"Power plan '{normGuid}' is not installed in Windows.";
                        return result;
                    }

                    config.StartupPowerPlanGuid = normGuid;
                    config.StartupPowerPlanName = match.Name;
                    config.AutoEnableOnStartup = true;
                    config.LastStartupExecutionResult = "READY";
                    config.LastStartupExecutionMessage = $"Configured to auto-activate '{match.Name}' on startup.";
                    SaveStartupConfig(config);

                    result.Success = true;
                    result.Verified = true;
                    result.TargetSchemeGuid = normGuid;
                    result.Message = $"Power plan '{match.Name}' is configured to Auto-Enable on Windows Startup.";
                }
                else
                {
                    config.StartupPowerPlanGuid = string.Empty;
                    config.StartupPowerPlanName = string.Empty;
                    config.AutoEnableOnStartup = false;
                    config.LastStartupExecutionResult = "DISABLED";
                    config.LastStartupExecutionMessage = "Startup auto-apply is disabled.";
                    SaveStartupConfig(config);

                    result.Success = true;
                    result.Verified = true;
                    result.Message = "Startup auto-enable disabled.";
                }

                return result;
            }, ct);
        }

        public async Task<PowerPlanOperationResult> InitializeStartupAutoApplyAsync(CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var config = GetStartupConfig();
                if (!config.AutoEnableOnStartup || string.IsNullOrWhiteSpace(config.StartupPowerPlanGuid))
                {
                    return new PowerPlanOperationResult
                    {
                        Success = true,
                        Message = "Startup auto-apply is disabled or not configured."
                    };
                }

                // Bounded startup readiness delay on live Windows subsystem; zero extra wait under unit tests
                if (_backend is LivePowerPlanBackend)
                    await Task.Delay(800, ct);

                string targetGuidStr = NormalizeGuid(config.StartupPowerPlanGuid);

                // Dedicated ERROR AI MAX PERFORMANCE (including migrating retired a1b00001-...):
                // creates/activates plan, reconciles all settings & mandatory 100% Core Unparking AC/DC idempotently, and arms governor.
                if (targetGuidStr.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                    targetGuidStr.Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                {
                    var aiMaxRes = await CreateOrGetAiMaxPerformancePlanAsync(ct).ConfigureAwait(false);
                    var updatedCfg = GetStartupConfig();
                    updatedCfg.LastStartupExecutionTime = DateTime.UtcNow;
                    if (aiMaxRes.Success && aiMaxRes.Verified)
                    {
                        updatedCfg.StartupPowerPlanGuid = AI_MAX_PERF_GUID_STR;
                        updatedCfg.StartupPowerPlanName = AI_MAX_PERF_PLAN_NAME;
                        updatedCfg.LastStartupExecutionResult = "ACTIVE & VERIFIED";
                        updatedCfg.LastStartupExecutionMessage = $"Successfully activated and reconciled '{AI_MAX_PERF_PLAN_NAME}' on startup.";
                    }
                    else
                    {
                        updatedCfg.LastStartupExecutionResult = "STARTUP POWER PLAN FAILED";
                        updatedCfg.LastStartupExecutionMessage = aiMaxRes.Message;
                    }
                    SaveStartupConfig(updatedCfg);
                    return aiMaxRes;
                }

                var plans = await DiscoverPowerPlansAsync(ct);
                var match = plans.FirstOrDefault(p => p.Guid.Equals(targetGuidStr, StringComparison.OrdinalIgnoreCase) && p.IsInstalled);

                if (match == null)
                {
                    config.AutoEnableOnStartup = false;
                    config.LastStartupExecutionTime = DateTime.UtcNow;
                    config.LastStartupExecutionResult = "STARTUP POWER PLAN UNAVAILABLE";
                    config.LastStartupExecutionMessage = $"Saved power plan '{config.StartupPowerPlanName}' ({targetGuidStr}) was deleted or is no longer present in Windows.";
                    SaveStartupConfig(config);

                    return new PowerPlanOperationResult
                    {
                        Success = false,
                        Message = config.LastStartupExecutionMessage,
                        TargetSchemeGuid = targetGuidStr
                    };
                }

                var (currentGuid, currentName) = GetActiveSchemeNative();
                if (currentGuid.ToString().Equals(targetGuidStr, StringComparison.OrdinalIgnoreCase))
                {
                    config.LastStartupExecutionTime = DateTime.UtcNow;
                    config.LastStartupExecutionResult = "ALREADY ACTIVE & VERIFIED";
                    config.LastStartupExecutionMessage = $"Power plan '{match.Name}' was already active upon startup.";
                    SaveStartupConfig(config);

                    return new PowerPlanOperationResult
                    {
                        Success = true,
                        AlreadyActive = true,
                        Verified = true,
                        ActiveSchemeGuid = targetGuidStr,
                        ActiveSchemeName = match.Name,
                        Message = config.LastStartupExecutionMessage
                    };
                }

                // Attempt activation with max 3 bounded retries
                PowerPlanOperationResult? lastResult = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    lastResult = await ApplyPowerPlanAsync(targetGuidStr, PowerPlanChangeSource.STARTUP, ct);
                    if (lastResult.Success && lastResult.Verified)
                    {
                        config.LastStartupExecutionTime = DateTime.UtcNow;
                        config.LastStartupExecutionResult = "ACTIVE & VERIFIED";
                        config.LastStartupExecutionMessage = $"Successfully auto-activated '{match.Name}' on startup (Attempt {attempt}).";
                        SaveStartupConfig(config);
                        StartBackgroundEnforcement();
                        return lastResult;
                    }

                    await Task.Delay(500, ct);
                }

                config.LastStartupExecutionTime = DateTime.UtcNow;
                config.LastStartupExecutionResult = "STARTUP POWER PLAN FAILED";
                config.LastStartupExecutionMessage = $"Failed to activate '{match.Name}' on startup after 3 attempts. (Windows reported: {lastResult?.ActiveSchemeName})";
                SaveStartupConfig(config);

                return lastResult ?? new PowerPlanOperationResult
                {
                    Success = false,
                    Message = config.LastStartupExecutionMessage,
                    TargetSchemeGuid = targetGuidStr
                };
            }, ct);
        }

        #endregion

        /// <summary>
        /// Restores the previously active power plan GUID saved before the last change.
        /// </summary>
        public async Task<OptimizationExecutionResult> ApplyAiMaxPerformanceAcAsync(CancellationToken ct = default)
        {
            var res = await CreateOrGetAiMaxPerformancePlanAsync(ct);
            return new OptimizationExecutionResult
            {
                Success = res.Success,
                RecommendationId = "rec.power.ai_max_performance_ac",
                OperationId = "PowerPlan:ProcessorPowerManagement",
                Message = res.Success
                    ? res.Message
                    : $"Failed to activate AI Max Performance plan: {res.Message}",
                LifecycleState = res.Success ? RecommendationLifecycle.Verified : RecommendationLifecycle.Failed,
                Verified = res.Verified,
                RestartRequired = false,
                BeforeState = "Standard Windows Power Scheme",
                AfterState = res.ActiveSchemeName
            };
        }

        public async Task<OptimizationExecutionResult> ApplyAiBatteryEfficiencyDcAsync(CancellationToken ct = default)
        {
            var res = await CreateOrGetAiBatteryEfficiencyPlanAsync(ct);
            return new OptimizationExecutionResult
            {
                Success = res.Success,
                RecommendationId = "rec.power.battery_efficiency_dc",
                OperationId = "PowerPlan:AcDcTransition",
                Message = res.Success
                    ? $"AI Battery Efficiency plan activated and verified ({res.ActiveSchemeName}). CPU throttle capping and passive cooling policy confirmed."
                    : $"Failed to activate AI Battery Efficiency plan: {res.Message}",
                LifecycleState = res.Success ? RecommendationLifecycle.Verified : RecommendationLifecycle.Failed,
                Verified = res.Verified,
                RestartRequired = false,
                BeforeState = "High Power Draw Scheme",
                AfterState = res.ActiveSchemeName
            };
        }

        public async Task<OptimizationExecutionResult> RestoreOriginalWindowsPlanAsync(CancellationToken ct = default)
        {
            var res = await RestorePreviousPowerPlanAsync(ct);
            return new OptimizationExecutionResult
            {
                Success = res.Success,
                RecommendationId = "rec.power.restore_original",
                OperationId = "PowerPlan:Scheme",
                Message = res.Success
                    ? $"Restored previous Windows power scheme ({res.ActiveSchemeName}) successfully."
                    : $"Failed to restore power scheme: {res.Message}",
                LifecycleState = res.Success ? RecommendationLifecycle.Restored : RecommendationLifecycle.Failed,
                Verified = res.Verified,
                RestartRequired = false,
                BeforeState = "Error Optimizer AI Plan",
                AfterState = res.ActiveSchemeName
            };
        }

        public async Task<bool> IsCurrentSchemeAiManagedAsync(CancellationToken ct = default)
        {
            try
            {
                var (guid, name) = await GetActiveSchemeAsync(ct).ConfigureAwait(false);
                if (IsAiManagedScheme(guid, name))
                    return true;

                var plans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
                return plans.Any(p => p.IsActive && (p.IsErrorOptimizerOwned || p.IsAiMaxPerformance || p.IsAiBatteryEfficiency));
            }
            catch
            {
                return false;
            }
        }

        public async Task<PowerPlanOperationResult> RestorePreviousPowerPlanAsync(CancellationToken ct = default)
        {
            StopBackgroundEnforcement("Restoring previous Windows power scheme.");
            var cfg = GetStartupConfig();
            if (cfg.AutoEnableOnStartup || cfg.ContinuousEnforcement)
            {
                cfg.AutoEnableOnStartup = false;
                cfg.ContinuousEnforcement = false;
                cfg.LastStartupExecutionTime = DateTime.UtcNow;
                cfg.LastStartupExecutionResult = "RESTORED";
                cfg.LastStartupExecutionMessage = "Governor stopped on user restore.";
                SaveStartupConfig(cfg);
            }

            var aiMaxSnapshot = LoadAiMaxSnapshot();
            string? candidate = aiMaxSnapshot?.PreviousSchemeGuid;
            if (string.IsNullOrWhiteSpace(candidate))
            {
                lock (_lock)
                {
                    candidate = _previousActiveSchemeGuid;
                }
            }

            if (string.IsNullOrWhiteSpace(candidate) || IsAiManagedScheme(candidate, null))
            {
                candidate = LoadPersistedBaselineSchemeGuid();
            }

            var plans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
            string targetGuid = BalancedGuid;

            if (!string.IsNullOrWhiteSpace(candidate) && !IsAiManagedScheme(candidate, null))
            {
                var match = plans.FirstOrDefault(p =>
                    p.IsInstalled &&
                    NormalizeGuid(p.Guid).Equals(NormalizeGuid(candidate), StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    targetGuid = match.Guid;
                }
            }
            else if (plans.FirstOrDefault(p => p.IsInstalled && !p.IsErrorOptimizerOwned &&
                     NormalizeGuid(p.Guid).Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase)) == null)
            {
                targetGuid = plans.FirstOrDefault(p => p.IsInstalled && !p.IsErrorOptimizerOwned)?.Guid ?? BalancedGuid;
            }

            var res = await ApplyPowerPlanAsync(targetGuid, PowerPlanChangeSource.RESTORE, ct).ConfigureAwait(false);
            if (res.Success && aiMaxSnapshot != null)
                RestoreAiMaxSettings(aiMaxSnapshot, res);
            lock (_lock) { LastActivationResult = res; }
            return res;
        }

        /// <summary>
        /// Restores and verifies the standard Windows Balanced power scheme.
        /// </summary>
        public async Task<PowerPlanOperationResult> RestoreBalancedPlanAsync(CancellationToken ct = default)
        {
            StopBackgroundEnforcement("Restoring Balanced Windows power scheme.");
            var cfg = GetStartupConfig();
            if (cfg.AutoEnableOnStartup || cfg.ContinuousEnforcement)
            {
                cfg.AutoEnableOnStartup = false;
                cfg.ContinuousEnforcement = false;
                cfg.LastStartupExecutionTime = DateTime.UtcNow;
                cfg.LastStartupExecutionResult = "RESTORED_BALANCED";
                cfg.LastStartupExecutionMessage = "Balanced scheme restored; governor stopped.";
                SaveStartupConfig(cfg);
            }

            var plans = await DiscoverPowerPlansAsync(ct).ConfigureAwait(false);
            var balancedPlan = plans.FirstOrDefault(p =>
                p.IsInstalled &&
                (NormalizeGuid(p.Guid).Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase) ||
                 p.Name.Equals("Balanced", StringComparison.OrdinalIgnoreCase)));

            var aiMaxSnapshot = LoadAiMaxSnapshot();
            string targetGuid = balancedPlan?.Guid ?? BalancedGuid;
            var res = await ApplyPowerPlanAsync(targetGuid, PowerPlanChangeSource.RESTORE, ct).ConfigureAwait(false);
            if (res.Success && aiMaxSnapshot != null)
                RestoreAiMaxSettings(aiMaxSnapshot, res);
            lock (_lock) { LastActivationResult = res; }
            return res;
        }

        /// <summary>
        /// Enables the Ultimate Performance power scheme if supported on this PC.
        /// </summary>
        public async Task<PowerPlanOperationResult> EnableUltimatePerformanceAsync(CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                // Check if already installed
                var plans = await DiscoverPowerPlansAsync(ct);
                var existingUlt = plans.FirstOrDefault(p => p.Name.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && p.IsInstalled);
                if (existingUlt != null)
                {
                    return await ApplyPowerPlanAsync(existingUlt.Guid, PowerPlanChangeSource.USER_REQUEST, ct);
                }

                // Duplicate the well-known Ultimate Performance template
                var dupRes = await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-duplicatescheme {UltimatePerformanceGuid}",
                    TimeSpan.FromSeconds(8),
                    externalCt: ct
                );

                if (dupRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(dupRes.StandardOutput))
                {
                    var (parsedGuidStr, _) = ParseSchemeLine(dupRes.StandardOutput);
                    if (!string.IsNullOrEmpty(parsedGuidStr))
                    {
                        return await ApplyPowerPlanAsync(parsedGuidStr, PowerPlanChangeSource.USER_REQUEST, ct);
                    }
                }

                return await ApplyPowerPlanAsync(UltimatePerformanceGuid, PowerPlanChangeSource.USER_REQUEST, ct);
            }, ct);
        }

        public PowerPlanRecommendation GenerateRecommendation(List<PowerPlanItem> plans)
        {
            var hw = HardwareAnalyzer.Instance.Collect();
            return HardwareAnalyzer.Instance.Recommend(hw, plans);
        }

        #region Helpers & Native Read/Write

        internal static (PowerPlanItem? Retained, List<PowerPlanItem> DuplicatesToDelete) SelectAiMaxRetentionAndDuplicates(
            IEnumerable<PowerPlanItem> plans)
        {
            var installedMatches = plans.Where(p =>
                    p.IsInstalled &&
                    !IsBuiltinScheme(p.Guid) &&
                    (NormalizeGuid(p.Guid).Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                     NormalizeGuid(p.Guid).Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Equals(AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase) ||
                     p.Name.Equals(LEGACY_AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase) ||
                     (p.IsErrorOptimizerOwned &&
                      (p.PlanType == "AI_MAX_PERFORMANCE" ||
                       p.Name.Contains("Max Performance", StringComparison.OrdinalIgnoreCase) ||
                       p.Name.Contains("AI Performance", StringComparison.OrdinalIgnoreCase)))))
                .ToList();

            if (installedMatches.Count == 0)
                return (null, new List<PowerPlanItem>());

            // Retain ONLY the dedicated ERROR AI MAX PERFORMANCE canonical GUID (a1b00003-...).
            // Retired legacy plans (a1b00001-...) and extra duplicates are returned in DuplicatesToDelete
            // so they are safely removed ONLY AFTER the new dedicated plan is activated and verified.
            var retained = installedMatches.FirstOrDefault(p =>
                NormalizeGuid(p.Guid).Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase));

            string retainedGuid = retained != null ? NormalizeGuid(retained.Guid) : string.Empty;
            var duplicates = installedMatches
                .Where(p => p.IsErrorOptimizerOwned &&
                            (string.IsNullOrEmpty(retainedGuid) ||
                             !NormalizeGuid(p.Guid).Equals(retainedGuid, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            return (retained, duplicates);
        }

        internal static List<string> SelectBaseSchemeCandidates(
            IEnumerable<PowerPlanItem> installedPlans,
            string? requestedBaseGuid,
            bool isModernStandby,
            bool isLaptop,
            bool preferUltimateTemplate = false)
        {
            var allPlans = installedPlans.ToList();
            var installed = allPlans.Where(p => p.IsInstalled && !string.IsNullOrWhiteSpace(p.Guid)).ToList();
            var candidates = new List<string>();

            void AddGuidIfMissing(string? guid)
            {
                string norm = NormalizeGuid(guid ?? string.Empty);
                if (string.IsNullOrWhiteSpace(norm)) return;
                if (!candidates.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(norm);
            }

            void AddIfInstalled(string? guid)
            {
                string norm = NormalizeGuid(guid ?? string.Empty);
                if (string.IsNullOrWhiteSpace(norm)) return;
                if (installed.Any(p => NormalizeGuid(p.Guid).Equals(norm, StringComparison.OrdinalIgnoreCase)) &&
                    !candidates.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(norm);
                }
            }

            var ultInstalled = installed.FirstOrDefault(p =>
                NormalizeGuid(p.Guid).Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase));
            var highInstalled = installed.FirstOrDefault(p =>
                NormalizeGuid(p.Guid).Equals(HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                NormalizeGuid(p.Guid).Equals(HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("High performance", StringComparison.OrdinalIgnoreCase));

            if (preferUltimateTemplate)
            {
                // ERROR AI MAX PERFORMANCE ALWAYS tries Windows Ultimate Performance template first,
                // then falls back safely to High performance -> Balanced -> non-AI OEM scheme if cloning fails.
                AddIfInstalled(ultInstalled?.Guid);
                AddGuidIfMissing(UltimatePerformanceGuid);
                AddIfInstalled(highInstalled?.Guid);
                AddIfInstalled(BalancedGuid);
            }
            else
            {
                AddIfInstalled(requestedBaseGuid);

                if (isModernStandby || isLaptop)
                {
                    AddIfInstalled(BalancedGuid);
                }
                else
                {
                    AddIfInstalled(ultInstalled?.Guid);
                    AddIfInstalled(highInstalled?.Guid);
                    AddIfInstalled(BalancedGuid);
                }
            }

            // Active non-AI plan, then any installed non-AI plan, then any installed plan as absolute last resort
            foreach (var p in installed.Where(p => p.IsActive && !p.IsErrorOptimizerOwned)) AddIfInstalled(p.Guid);
            foreach (var p in installed.Where(p => !p.IsErrorOptimizerOwned)) AddIfInstalled(p.Guid);
            foreach (var p in installed) AddIfInstalled(p.Guid);

            return candidates;
        }

        private static bool SchemeExistsInWindowsNative(Guid targetGuid)
        {
            if (targetGuid == Guid.Empty) return false;

            uint index = 0;
            uint bufferSize = (uint)Marshal.SizeOf(typeof(Guid));
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                while (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, index, buffer, ref bufferSize) == 0)
                {
                    object? structObj = Marshal.PtrToStructure(buffer, typeof(Guid));
                    if (structObj is Guid g && g.Equals(targetGuid))
                        return true;
                    index++;
                    bufferSize = (uint)Marshal.SizeOf(typeof(Guid));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return false;
        }

        private static bool IsSchemeReadableNative(Guid schemeGuid)
        {
            if (schemeGuid == Guid.Empty) return false;
            Guid subGroup = GUID_PROCESSOR_SETTINGS_SUBGROUP;
            Guid maxGuid = GUID_PROCTHROTTLEMAX;
            return PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref maxGuid, out _) == 0 &&
                   PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref maxGuid, out _) == 0;
        }

        private static async Task<(bool Success, Guid CreatedGuid, int? ExitCode, string? StdErr)> DuplicateSchemeDirectNativeAsync(
            Guid baseSchemeGuid, Guid? desiredGuid, CancellationToken ct)
        {
            string candidateBaseStr = NormalizeGuid(baseSchemeGuid.ToString());
            string normDesired = desiredGuid.HasValue && desiredGuid.Value != Guid.Empty
                ? NormalizeGuid(desiredGuid.Value.ToString())
                : string.Empty;
            bool hasDesiredGuid = !string.IsNullOrWhiteSpace(normDesired);

            Guid candidateCreated = Guid.Empty;
            int? lastDupExit = null;
            string? lastDupErr = null;

            // 1a. Explicit destination GUID duplication via powercfg
            if (hasDesiredGuid && !SchemeExistsInWindowsNative(desiredGuid!.Value))
            {
                var dupCliWithDest = await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-duplicatescheme {candidateBaseStr} {normDesired}",
                    TimeSpan.FromSeconds(8),
                    externalCt: ct
                ).ConfigureAwait(false);
                lastDupExit = dupCliWithDest.ExitCode;
                if (!string.IsNullOrWhiteSpace(dupCliWithDest.StandardError))
                    lastDupErr = dupCliWithDest.StandardError.Trim();

                if (dupCliWithDest.ExitCode == 0)
                {
                    var (parsedGuidStr, _) = ParseSchemeLine(dupCliWithDest.StandardOutput);
                    candidateCreated = Guid.TryParse(parsedGuidStr, out Guid pg) ? pg : desiredGuid.Value;
                }
                else if (SchemeExistsInWindowsNative(desiredGuid.Value) && IsSchemeReadableNative(desiredGuid.Value))
                {
                    candidateCreated = desiredGuid.Value;
                }
            }

            // 1b. Native Win32 duplicate
            if (candidateCreated == Guid.Empty)
            {
                IntPtr pDest;
                uint nativeDup = PowerDuplicateScheme(IntPtr.Zero, ref baseSchemeGuid, out pDest);
                if (nativeDup == 0 && pDest != IntPtr.Zero)
                {
                    try
                    {
                        object? structObj = Marshal.PtrToStructure(pDest, typeof(Guid));
                        if (structObj is Guid g) candidateCreated = g;
                    }
                    finally
                    {
                        LocalFree(pDest);
                    }
                }
            }

            // 1c. Fallback CLI duplicate without explicit destination GUID
            if (candidateCreated == Guid.Empty)
            {
                var dupRes = await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-duplicatescheme {candidateBaseStr}",
                    TimeSpan.FromSeconds(8),
                    externalCt: ct
                ).ConfigureAwait(false);
                lastDupExit = dupRes.ExitCode;
                if (!string.IsNullOrWhiteSpace(dupRes.StandardError))
                    lastDupErr = dupRes.StandardError.Trim();

                if (dupRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(dupRes.StandardOutput))
                {
                    var (parsedGuidStr, _) = ParseSchemeLine(dupRes.StandardOutput);
                    if (Guid.TryParse(parsedGuidStr, out Guid parsedGuid))
                    {
                        candidateCreated = parsedGuid;
                    }
                }
            }

            return (candidateCreated != Guid.Empty, candidateCreated, lastDupExit, lastDupErr);
        }

        private static async Task<(bool Activated, uint Win32Error, int? PowercfgExitCode, string? PowercfgStdErr)> ActivateSchemeDirectNativeAsync(
            Guid targetGuid, CancellationToken ct)
        {
            string normalizedTargetGuid = NormalizeGuid(targetGuid.ToString());
            uint win32Ret = PowerSetActiveScheme(IntPtr.Zero, ref targetGuid);
            var pcfgRes = await TaskExecutionSupervisor.ExecuteProcessAsync(
                GetPowercfgPath(),
                $"/setactive {normalizedTargetGuid}",
                TimeSpan.FromSeconds(5),
                externalCt: ct
            ).ConfigureAwait(false);
            string? pcfgErr = string.IsNullOrWhiteSpace(pcfgRes.StandardError) ? null : pcfgRes.StandardError.Trim();
            return (win32Ret == 0 || pcfgRes.ExitCode == 0, win32Ret, pcfgRes.ExitCode, pcfgErr);
        }

        private static async Task RepairSchemeMetadataDirectNativeAsync(Guid schemeGuid, string name, string desc, CancellationToken ct)
        {
            PowerWriteFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, name, (uint)((name.Length + 1) * 2));
            PowerWriteDescription(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, desc, (uint)((desc.Length + 1) * 2));

            string normGuid = NormalizeGuid(schemeGuid.ToString());
            await TaskExecutionSupervisor.ExecuteProcessAsync(
                GetPowercfgPath(),
                $"-changename {normGuid} \"{name}\" \"{desc}\"",
                TimeSpan.FromSeconds(4),
                externalCt: ct
            ).ConfigureAwait(false);
        }

        private static async Task DeleteSchemeDirectNativeAsync(Guid schemeGuid, CancellationToken ct)
        {
            string normGuid = NormalizeGuid(schemeGuid.ToString());
            uint delRet = PowerDeleteScheme(IntPtr.Zero, ref schemeGuid);
            if (delRet != 0)
            {
                await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-deletescheme {normGuid}",
                    TimeSpan.FromSeconds(4),
                    externalCt: ct
                ).ConfigureAwait(false);
            }
        }

        private async Task DeleteOwnedSchemeSafeAsync(Guid schemeGuid, IEnumerable<PowerPlanItem> knownPlans, CancellationToken ct)
        {
            string normGuid = NormalizeGuid(schemeGuid.ToString());
            if (string.IsNullOrWhiteSpace(normGuid) || IsBuiltinScheme(normGuid))
                return;

            // Safety guard: never delete schemes not owned by Error Optimizer
            var owned = GetOwnershipRecords();
            bool explicitlyOwned = owned.ContainsKey(normGuid) ||
                                   normGuid.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                                   normGuid.Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                                   normGuid.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                                   knownPlans.Any(p => NormalizeGuid(p.Guid).Equals(normGuid, StringComparison.OrdinalIgnoreCase) && p.IsErrorOptimizerOwned);
            if (!explicitlyOwned)
                return;

            var (activeGuid, _) = GetActiveSchemeNative();
            if (activeGuid.Equals(schemeGuid))
            {
                string? fallback = knownPlans
                    .Where(p => p.IsInstalled && !NormalizeGuid(p.Guid).Equals(normGuid, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => NormalizeGuid(p.Guid).Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(p => NormalizeGuid(p.Guid).Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(p => !p.IsErrorOptimizerOwned)
                    .Select(p => p.Guid)
                    .FirstOrDefault() ?? BalancedGuid;

                if (Guid.TryParse(fallback, out Guid fbGuid))
                {
                    await _backend.ActivateSchemeAsync(fbGuid, ct).ConfigureAwait(false);
                }
            }

            await _backend.DeleteSchemeAsync(schemeGuid, ct).ConfigureAwait(false);
            RemoveOwnership(normGuid);
        }

        public static string NormalizeGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid)) return string.Empty;
            return guid.Trim().Trim('{', '}').ToLowerInvariant();
        }

        private static bool IsBuiltinScheme(string guidStr)
        {
            return guidStr.Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase) ||
                   guidStr.Equals(HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                   guidStr.Equals(HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase) ||
                   guidStr.Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                   guidStr.Equals(PowerSaverGuid, StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadSchemeFriendlyName(Guid schemeGuid)
        {
            uint bufferSize = 0;
            PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref bufferSize);
            if (bufferSize > 0)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    if (PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref bufferSize) == 0)
                    {
                        string name = Marshal.PtrToStringUni(buffer) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(name)) return name;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            string norm = NormalizeGuid(schemeGuid.ToString());
            if (norm.Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase)) return "Balanced";
            if (norm.Equals(HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) || norm.Equals(HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase)) return "High performance";
            if (norm.Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase)) return "Ultimate Performance";
            if (norm.Equals(PowerSaverGuid, StringComparison.OrdinalIgnoreCase)) return "Power saver";

            return "Windows Power Scheme";
        }

        private static string ReadSchemeDescription(Guid schemeGuid)
        {
            uint bufferSize = 0;
            PowerReadDescription(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref bufferSize);
            if (bufferSize > 0)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    if (PowerReadDescription(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref bufferSize) == 0)
                    {
                        string desc = Marshal.PtrToStringUni(buffer) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(desc)) return desc;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            return "Windows configured power and performance scheme.";
        }

        private static string GetSchemeDescription(Guid schemeGuid)
        {
            return ReadSchemeDescription(schemeGuid);
        }

        private static void PopulateSchemeSettings(PowerPlanItem plan)
        {
            try
            {
                Guid schemeGuid = plan.SchemeGuid;
                Guid subGroup = GUID_PROCESSOR_SETTINGS_SUBGROUP;

                // Processor Throttle Min
                Guid minGuid = GUID_PROCTHROTTLEMIN;
                if (PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref minGuid, out uint acMin) == 0 &&
                    PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref minGuid, out uint dcMin) == 0)
                {
                    plan.Settings.Add(new PowerPlanSettingItem
                    {
                        SettingGuid = minGuid,
                        SubgroupGuid = subGroup,
                        Name = "Minimum Processor State",
                        Description = "Sets the minimum performance state (frequency) of processor cores.",
                        CurrentAC = acMin,
                        TargetAC = acMin,
                        CurrentDC = dcMin,
                        TargetDC = dcMin,
                        MinValue = 0,
                        MaxValue = 100,
                        Unit = "%",
                        Supported = true,
                        Applied = true,
                        Verified = true
                    });
                }

                // Processor Throttle Max
                Guid maxGuid = GUID_PROCTHROTTLEMAX;
                if (PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref maxGuid, out uint acMax) == 0 &&
                    PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref maxGuid, out uint dcMax) == 0)
                {
                    plan.Settings.Add(new PowerPlanSettingItem
                    {
                        SettingGuid = maxGuid,
                        SubgroupGuid = subGroup,
                        Name = "Maximum Processor State",
                        Description = "Sets the maximum performance state (frequency) of processor cores.",
                        CurrentAC = acMax,
                        TargetAC = acMax,
                        CurrentDC = dcMax,
                        TargetDC = dcMax,
                        MinValue = 0,
                        MaxValue = 100,
                        Unit = "%",
                        Supported = true,
                        Applied = true,
                        Verified = true
                    });
                }

                // System Cooling Policy (0 = Passive, 1 = Active)
                Guid coolGuid = GUID_SYSCOOLPOL;
                if (PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref coolGuid, out uint acCool) == 0 &&
                    PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref coolGuid, out uint dcCool) == 0)
                {
                    plan.Settings.Add(new PowerPlanSettingItem
                    {
                        SettingGuid = coolGuid,
                        SubgroupGuid = subGroup,
                        Name = "System Cooling Policy",
                        Description = "0 = Active (Increase fan before throttling), 1 = Passive (Throttle before fan).",
                        CurrentAC = acCool,
                        TargetAC = acCool,
                        CurrentDC = dcCool,
                        TargetDC = dcCool,
                        MinValue = 0,
                        MaxValue = 1,
                        Unit = "",
                        Supported = true,
                        Applied = true,
                        Verified = true
                    });
                }

                // Processor Performance Boost Mode (0 = Disabled, 1 = Enabled, 2 = Aggressive, 3 = Efficient, 4 = Efficient Aggressive)
                Guid boostGuid = GUID_PERFBOOSTMODE;
                if (PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref boostGuid, out uint acBoost) == 0 &&
                    PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref boostGuid, out uint dcBoost) == 0)
                {
                    plan.Settings.Add(new PowerPlanSettingItem
                    {
                        SettingGuid = boostGuid,
                        SubgroupGuid = subGroup,
                        Name = "Processor Performance Boost Mode",
                        Description = "Controls dynamic CPU turbo frequency behavior (0=Disabled, 1=Enabled, 2=Aggressive).",
                        CurrentAC = acBoost,
                        TargetAC = acBoost,
                        CurrentDC = dcBoost,
                        TargetDC = dcBoost,
                        MinValue = 0,
                        MaxValue = 4,
                        Unit = "",
                        Supported = true,
                        Applied = true,
                        Verified = true
                    });
                }
            }
            catch { }
        }

        private static async Task<PowerPlanSettingItem> ApplyAndVerifySettingAsync(
            Guid schemeGuid,
            Guid subGroup,
            Guid settingGuid,
            string name,
            uint targetAC,
            uint targetDC,
            CancellationToken ct = default)
        {
            var item = new PowerPlanSettingItem
            {
                SettingGuid = settingGuid,
                SubgroupGuid = subGroup,
                Name = name,
                TargetAC = targetAC,
                TargetDC = targetDC
            };

            string schemeGuidStr = NormalizeGuid(schemeGuid.ToString());
            string subGroupStr = NormalizeGuid(subGroup.ToString());
            string settingGuidStr = NormalizeGuid(settingGuid.ToString());

            // 0. Check Windows-reported setting existence & hardware/platform bounds before mutating
            uint preAc = 0, preDc = 0;
            uint preRetAc = PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, out preAc);
            uint preRetDc = PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, out preDc);
            if (preRetAc != 0 && preRetDc != 0)
            {
                item.Supported = false;
                item.Applied = false;
                item.Verified = false;
                item.Description = $"Hardware, firmware, or Windows build does not expose setting '{settingGuidStr}' (AC={preRetAc}, DC={preRetDc}).";
                return item;
            }

            uint effectiveAC = targetAC;
            uint effectiveDC = targetDC;
            bool clampedToPlatformMax = false;
            try
            {
                if (PowerIsSettingRangeDefined(ref subGroup, ref settingGuid))
                {
                    uint rMin = PowerReadValueMin(IntPtr.Zero, ref subGroup, ref settingGuid, out uint minVal);
                    uint rMax = PowerReadValueMax(IntPtr.Zero, ref subGroup, ref settingGuid, out uint maxVal);
                    if (rMin == 0 && rMax == 0 && maxVal >= minVal)
                    {
                        item.MinValue = minVal;
                        item.MaxValue = maxVal;
                        effectiveAC = Math.Clamp(targetAC, minVal, maxVal);
                        effectiveDC = Math.Clamp(targetDC, minVal, maxVal);
                        clampedToPlatformMax = (effectiveAC != targetAC || effectiveDC != targetDC);
                    }
                }
            }
            catch { }

            item.TargetAC = effectiveAC;
            item.TargetDC = effectiveDC;

            if (preRetAc == 0 && preAc == effectiveAC && preRetDc == 0 && preDc == effectiveDC)
            {
                item.Supported = true;
                item.CurrentAC = preAc;
                item.CurrentDC = preDc;
                item.Applied = true;
                item.AlreadyOptimized = true;
                item.Verified = true;
                item.Description = clampedToPlatformMax
                    ? $"Already optimized at platform limit (AC={preAc}, DC={preDc}; range {item.MinValue}..{item.MaxValue})"
                    : $"Already optimized (AC={preAc}, DC={preDc})";
                return item;
            }

            // 1. Write via Win32 PowrProf API
            uint retAc = PowerWriteACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, effectiveAC);
            uint retDc = PowerWriteDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, effectiveDC);

            // 2. Also invoke powercfg -setacvalueindex & -setdcvalueindex for persistent registry committing
            try
            {
                await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-setacvalueindex {schemeGuidStr} {subGroupStr} {settingGuidStr} {effectiveAC}",
                    TimeSpan.FromSeconds(3),
                    externalCt: ct
                );
                await TaskExecutionSupervisor.ExecuteProcessAsync(
                    GetPowercfgPath(),
                    $"-setdcvalueindex {schemeGuidStr} {subGroupStr} {settingGuidStr} {effectiveDC}",
                    TimeSpan.FromSeconds(3),
                    externalCt: ct
                );
            }
            catch { }

            // 3. Readback Verification directly from Windows
            uint readAc = 0, readDc = 0;
            uint readRetAc = PowerReadACValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, out readAc);
            uint readRetDc = PowerReadDCValueIndex(IntPtr.Zero, ref schemeGuid, ref subGroup, ref settingGuid, out readDc);

            bool acReadOk = (readRetAc == 0);
            bool dcReadOk = (readRetDc == 0);

            if (!acReadOk && !dcReadOk)
            {
                item.Supported = false;
                item.Applied = false;
                item.Verified = false;
                item.Description = $"Hardware, firmware or Windows build does not expose this setting index (AC={readRetAc}, DC={readRetDc}).";
                return item;
            }

            item.Supported = true;
            item.CurrentAC = acReadOk ? readAc : effectiveAC;
            item.CurrentDC = dcReadOk ? readDc : effectiveDC;
            item.Applied = (retAc == 0 && retDc == 0);
            item.Verified = (acReadOk && readAc == effectiveAC) && (dcReadOk && readDc == effectiveDC);

            if (!item.Verified)
            {
                item.Description = $"Write/readback mismatch (win32Ac={retAc}, win32Dc={retDc}): AC={(acReadOk ? readAc.ToString() : "err")}/{effectiveAC}, DC={(dcReadOk ? readDc.ToString() : "err")}/{effectiveDC}";
            }
            else if (clampedToPlatformMax)
            {
                item.Description = $"Verified at platform limit (AC={readAc}, DC={readDc}; range {item.MinValue}..{item.MaxValue}, requested AC={targetAC}, DC={targetDC})";
            }
            else
            {
                item.Description = $"Verified (AC={readAc}, DC={readDc})";
            }

            return item;
        }

        private static void ApplyAndVerifySetting(
            Guid schemeGuid,
            Guid subGroup,
            Guid settingGuid,
            string name,
            uint targetAC,
            uint targetDC,
            List<PowerPlanSettingItem> resultList)
        {
            var item = ApplyAndVerifySettingAsync(schemeGuid, subGroup, settingGuid, name, targetAC, targetDC).GetAwaiter().GetResult();
            resultList.Add(item);
        }

        public void AssignMetadataExternal(PowerPlanItem plan) => AssignPlanMetadata(plan);

        private static void AssignPlanMetadata(PowerPlanItem plan)
        {
            if (plan.IsAiBatteryEfficiency)
            {
                plan.PerformanceProfileText = "AI BATTERY EFFICIENCY";
                plan.AcPerformanceProfile = "BALANCED EFFICIENCY";
                plan.DcPerformanceProfile = "MAX BATTERY EFFICIENCY";
                plan.BatteryImpact = "BATTERY EFFICIENCY";
                plan.RiskLevel = "SAFE";
                return;
            }

            if (plan.IsAiMaxPerformance)
            {
                plan.PerformanceProfileText = "AI MAX PERFORMANCE";
                plan.AcPerformanceProfile = "MAX PERFORMANCE";
                plan.DcPerformanceProfile = "PERFORMANCE / BATTERY LIMITED";
                plan.BatteryImpact = "MAX PERFORMANCE";
                plan.RiskLevel = "SAFE";
                return;
            }

            if (plan.IsErrorOptimizerOwned)
            {
                plan.PerformanceProfileText = "CUSTOM PERFORMANCE PROFILE";
                plan.AcPerformanceProfile = "CUSTOM AC";
                plan.DcPerformanceProfile = "CUSTOM DC";
                plan.BatteryImpact = "CUSTOM";
                plan.RiskLevel = "SAFE";
                return;
            }

            if (plan.Guid.Equals(BalancedGuid, StringComparison.OrdinalIgnoreCase) || plan.Name.Equals("Balanced", StringComparison.OrdinalIgnoreCase))
            {
                plan.PerformanceProfileText = "BALANCED ENERGY PROFILE";
                plan.AcPerformanceProfile = "BALANCED";
                plan.DcPerformanceProfile = "BALANCED EFFICIENCY";
                plan.BatteryImpact = "BALANCED";
                plan.RiskLevel = "SAFE";
            }
            else if (plan.Guid.Equals(HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                     plan.Guid.Equals(HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase) ||
                     plan.Name.Equals("High performance", StringComparison.OrdinalIgnoreCase))
            {
                plan.PerformanceProfileText = "HIGH PERFORMANCE PROFILE";
                plan.AcPerformanceProfile = "HIGH PERFORMANCE";
                plan.DcPerformanceProfile = "HIGH PERFORMANCE";
                plan.BatteryImpact = "HIGH PERFORMANCE";
                plan.RiskLevel = "LOW RISK";
            }
            else if (plan.Name.Equals("Ultimate Performance", StringComparison.OrdinalIgnoreCase) ||
                     plan.Guid.Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase))
            {
                plan.PerformanceProfileText = "MAXIMUM PERFORMANCE PROFILE";
                plan.AcPerformanceProfile = "MAX PERFORMANCE";
                plan.DcPerformanceProfile = "MAX PERFORMANCE";
                plan.BatteryImpact = "MAX PERFORMANCE";
                plan.RiskLevel = "CAUTION";
            }
            else if (plan.Guid.Equals(PowerSaverGuid, StringComparison.OrdinalIgnoreCase) || plan.Name.Equals("Power Saver", StringComparison.OrdinalIgnoreCase))
            {
                plan.PerformanceProfileText = "POWER SAVER PROFILE";
                plan.AcPerformanceProfile = "ENERGY SAVER";
                plan.DcPerformanceProfile = "MAX BATTERY SAVINGS";
                plan.BatteryImpact = "POWER SAVER";
                plan.RiskLevel = "SAFE";
            }
            else
            {
                plan.PerformanceProfileText = "CUSTOM PERFORMANCE PROFILE";
                plan.AcPerformanceProfile = "CUSTOM AC";
                plan.DcPerformanceProfile = "CUSTOM DC";
                plan.BatteryImpact = "CUSTOM";
                plan.RiskLevel = "LOW RISK";
            }
        }

        #region Ownership Registry Management

        private Dictionary<string, PowerPlanOwnershipRecord> GetOwnershipRecords() =>
            _backend.GetOwnershipRecords();

        private void RecordOwnership(PowerPlanOwnershipRecord record) =>
            _backend.SaveOwnershipRecord(record);

        private void RemoveOwnership(string guid) =>
            _backend.RemoveOwnershipRecord(NormalizeGuid(guid));

        private static Dictionary<string, PowerPlanOwnershipRecord> GetOwnershipRecordsDirect()
        {
            var map = new Dictionary<string, PowerPlanOwnershipRecord>(StringComparer.OrdinalIgnoreCase);

            // 1. Load shared cross-process ownership metadata (shared between LocalSystem Service & interactive Host)
            try
            {
                lock (_sharedStoreLock)
                {
                    string path = GetSharedOwnershipFilePath(readOnly: true);
                    if (File.Exists(path))
                    {
                        string json = File.ReadAllText(path);
                        var shared = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, PowerPlanOwnershipRecord>>(
                            json,
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (shared != null)
                        {
                            foreach (var kv in shared)
                            {
                                string norm = NormalizeGuid(kv.Key);
                                kv.Value.Guid = norm;
                                map[norm] = kv.Value;
                            }
                        }
                    }
                }
            }
            catch { }

            // 2. Merge current-hive HKCU entries
            try
            {
                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(REG_AI_PLANS_KEY, writable: false, out _, out _);
                if (key != null)
                {
                    foreach (var val in key.GetValueNames())
                    {
                        string norm = NormalizeGuid(val);
                        string? data = key.GetValue(val)?.ToString();

                        if (!string.IsNullOrWhiteSpace(data) && data.TrimStart().StartsWith("{"))
                        {
                            try
                            {
                                var rec = System.Text.Json.JsonSerializer.Deserialize<PowerPlanOwnershipRecord>(data, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                                if (rec != null)
                                {
                                    rec.Guid = norm;
                                    map[norm] = rec;
                                    continue;
                                }
                            }
                            catch { }
                        }

                        map[norm] = new PowerPlanOwnershipRecord
                        {
                            Guid = norm,
                            Name = "Error Optimizer AI — Max Performance",
                            PlanType = "AI_MAX_PERFORMANCE",
                            Version = "3.0"
                        };
                    }
                }
            }
            catch { }
            return map;
        }

        private static void RecordOwnershipDirect(PowerPlanOwnershipRecord record)
        {
            string norm = NormalizeGuid(record.Guid);
            record.Guid = norm;

            try
            {
                lock (_sharedStoreLock)
                {
                    var all = GetOwnershipRecordsDirect();
                    all[norm] = record;
                    string path = GetSharedOwnershipFilePath(readOnly: false);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(all));
                }
            }
            catch { }

            try
            {
                using var key = Session0RegistryHelper.CreateCurrentUserSubKey(REG_AI_PLANS_KEY, out _, out _);
                string json = System.Text.Json.JsonSerializer.Serialize(record);
                key?.SetValue(norm, json);
            }
            catch { }
        }

        private static void RemoveOwnershipDirect(string guid)
        {
            string norm = NormalizeGuid(guid);

            try
            {
                lock (_sharedStoreLock)
                {
                    var all = GetOwnershipRecordsDirect();
                    if (all.Remove(norm))
                    {
                        string path = GetSharedOwnershipFilePath(readOnly: false);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(all));
                    }
                }
            }
            catch { }

            try
            {
                using var key = Session0RegistryHelper.OpenCurrentUserSubKey(REG_AI_PLANS_KEY, writable: true, out _, out _);
                key?.DeleteValue(norm, false);
            }
            catch { }
        }

        private static string GetSharedOwnershipFilePath(bool readOnly) =>
            readOnly
                ? BiosOptimizer.Core.Common.AppEnvironment.ResolveDataReadPath("ai-power-plans.json")
                : Path.Combine(BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory(), "ai-power-plans.json");

        private static string GetSharedBaselineFilePath(bool readOnly) =>
            readOnly
                ? BiosOptimizer.Core.Common.AppEnvironment.ResolveDataReadPath("power-baseline.json")
                : Path.Combine(BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory(), "power-baseline.json");

        private bool IsAiManagedScheme(string? guid, string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) &&
                (name.Contains("Error Optimizer", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(LEGACY_AI_MAX_PERF_PLAN_NAME, StringComparison.OrdinalIgnoreCase) ||
                 name.Equals(AI_BATTERY_PLAN_NAME, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(guid))
                return false;

            string norm = NormalizeGuid(guid);
            if (norm.Equals(AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                norm.Equals(LEGACY_AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase) ||
                norm.Equals(AI_BATTERY_GUID_STR, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return GetOwnershipRecords().ContainsKey(norm);
        }

        private void PersistBaselineScheme(string guid, string name) =>
            _backend.SaveBaselineScheme(NormalizeGuid(guid), name);

        private string? LoadPersistedBaselineSchemeGuid() =>
            _backend.LoadBaselineSchemeGuid();

        private static void PersistBaselineSchemeDirect(string guid, string name)
        {
            try
            {
                lock (_sharedStoreLock)
                {
                    string path = GetSharedBaselineFilePath(readOnly: false);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    string json = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        BaselineGuid = NormalizeGuid(guid),
                        BaselineName = name,
                        SavedAtUtc = DateTime.UtcNow
                    });
                    File.WriteAllText(path, json);
                }
            }
            catch { }
        }

        private static string? LoadPersistedBaselineSchemeGuidDirect()
        {
            try
            {
                lock (_sharedStoreLock)
                {
                    string path = GetSharedBaselineFilePath(readOnly: true);
                    if (!File.Exists(path)) return null;
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("BaselineGuid", out var g) && g.ValueKind == System.Text.Json.JsonValueKind.String)
                        return g.GetString();
                }
            }
            catch { }
            return null;
        }

        #endregion

        private static (string guid, string name) ParseSchemeLine(string line)
        {
            int guidIdx = line.IndexOf("GUID:", StringComparison.OrdinalIgnoreCase);
            if (guidIdx < 0) return (string.Empty, string.Empty);

            string after = line.Substring(guidIdx + 5).Trim();
            int openParen = after.IndexOf('(');
            int closeParen = after.LastIndexOf(')');

            string guid = openParen > 0 ? after.Substring(0, openParen).Trim() : after.Trim();
            string name = "Windows Scheme";
            if (openParen >= 0 && closeParen > openParen)
            {
                name = after.Substring(openParen + 1, closeParen - openParen - 1).Trim();
            }

            return (NormalizeGuid(guid), name);
        }

        private static string GetPowercfgPath()
        {
            string systemPath = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
            return File.Exists(systemPath) ? systemPath : "powercfg.exe";
        }

        #endregion
    }
}


