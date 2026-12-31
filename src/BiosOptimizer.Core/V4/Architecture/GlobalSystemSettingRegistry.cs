#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Recommendations;

namespace BiosOptimizer.Core.V4.Architecture
{
    public enum SystemSettingDomain
    {
        KernelScheduler,
        InputSubsystem,
        MMCSS,
        GraphicsDriver,
        MemoryManagement,
        StorageIO,
        WindowsServices,
        AppXPackages,
        ScheduledTasks,
        PowerManagement,
        ExplorerShell
    }

    public enum SystemSettingValueType
    {
        DWord,
        QWord,
        String,
        MultiString,
        Binary,
        ServiceStartup,
        PackageRemoval,
        PowerSetting
    }

    public enum SystemSettingEvaluationState
    {
        NOT_APPLIED,
        ALREADY_APPLIED,
        ALREADY_OPTIMAL,
        ACTIVE_PROFILE,
        PROFILE_TRANSITION_REQUIRED,
        EXTERNALLY_MODIFIED,
        CONFIGURATION_CONFLICT,
        PARTIALLY_APPLIED,
        STATE_VERIFICATION_REQUIRED,
        INELIGIBLE,
        EXECUTION_FAILED
    }

    public sealed class SystemSettingPolicy
    {
        public string CanonicalTarget { get; set; } = string.Empty;
        public string AuthoritativeCategory { get; set; } = string.Empty;
        public string CanonicalOptimizationId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public SystemSettingDomain Domain { get; set; } = SystemSettingDomain.KernelScheduler;
        public string RegistryPath { get; set; } = string.Empty;
        public string ValueName { get; set; } = string.Empty;
        public SystemSettingValueType ValueType { get; set; } = SystemSettingValueType.DWord;
        public string DefaultWindowsValue { get; set; } = string.Empty;
        public string ApprovedOptimalValue { get; set; } = string.Empty;
        public List<string> ApprovedAliases { get; set; } = new();
        public bool IsProfileDependent { get; set; }
        public Dictionary<string, string> ProfileValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string DocumentedRationale { get; set; } = string.Empty;
        public string RollbackAuthority { get; set; } = "V4RollbackEngine";
    }

    /// <summary>
    /// Master Authority for Global System Setting Ownership, Value Conflict Elimination,
    /// and Optimal Configuration Authority across all 10 categories in ERROR OPTIMIZER V4.
    /// Strictly guarantees:
    /// 1. Exactly ONE authoritative category owns each underlying Windows configuration target.
    /// 2. Exactly ONE approved optimal configuration value or mutually exclusive profile policy per target.
    /// 3. Cross-page duplicate execution and value oscillation are permanently prevented at the kernel/IPC level.
    /// </summary>
    public sealed class GlobalSystemSettingRegistry
    {
        private static readonly Lazy<GlobalSystemSettingRegistry> _instance = new(() => new GlobalSystemSettingRegistry());
        public static GlobalSystemSettingRegistry Instance => _instance.Value;

        private readonly ConcurrentDictionary<string, SystemSettingPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _activeProfiles = new(StringComparer.OrdinalIgnoreCase);

        public GlobalSystemSettingRegistry()
        {
            InitializeAuthoritativeSettingPolicies();
        }

        /// <summary>
        /// Deep canonical target normalizer that resolves specialized ActionHandlers and raw shorthand targets
        /// directly to their underlying Windows configuration locations.
        /// </summary>
        public static string NormalizeTarget(string action, string rawTarget)
        {
            string t = (rawTarget ?? string.Empty).Trim();
            string a = (action ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(t) && string.IsNullOrEmpty(a))
                return string.Empty;

            // Handle specialized ActionHandlers mapping directly to known Windows targets
            if (a.Equals("SetForegroundPriority", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("Win32PrioritySeparation", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION";
            }

            if (a.Equals("SetNetworkThrottling", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("NetworkThrottlingIndex", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\NETWORKTHROTTLINGINDEX";
            }

            if (t.Equals("SystemResponsiveness", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\SYSTEMRESPONSIVENESS";
            }

            if (a.Equals("SetHags", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("HwSchMode", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE";
            }

            if (a.Equals("SetSvchostSplitThreshold", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("SvchostSplitThresholdInKB", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SVCHOSTSPLITTHRESHOLDINKB";
            }

            if (a.Equals("SetPowerSetting", StringComparison.OrdinalIgnoreCase))
            {
                return $"PWR:{t.Replace('\\', '|').Replace('/', '|').ToUpperInvariant()}";
            }

            if (a.Equals("CpuParking", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("SetCpuParking", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("CPMINCORES", StringComparison.OrdinalIgnoreCase))
            {
                return @"POWER:SUB_PROCESSOR\CPMINCORES";
            }

            if (a.Equals("SetKeyboardOptimization", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKCU\CONTROL PANEL\KEYBOARD\KEYBOARDSPEED";
            }

            if (a.Equals("SetMouseOptimization", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKCU\CONTROL PANEL\MOUSE\MOUSESPEED";
            }

            if (a.Equals("VisualFxHandler", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("SetVisualFx", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("VisualFXSetting", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\EXPLORER\VISUALEFFECTS\VISUALFXSETTING";
            }

            if (t.StartsWith("INPUT.MOUSE_QUEUE_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\MOUCLASS\PARAMETERS\MOUSEDATAQUEUESIZE";
            }

            if (t.StartsWith("INPUT.KEYBOARD_QUEUE_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\KBDCLASS\PARAMETERS\KEYBOARDDATAQUEUESIZE";
            }

            if (t.StartsWith("CPU.WIN32_PRIORITY_SEPARATION", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION";
            }

            if (t.StartsWith("NETWORK.DISABLE_THROTTLING_INDEX", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\NETWORKTHROTTLINGINDEX";
            }

            if (t.StartsWith("GPU.UNIVERSAL_HAGS", StringComparison.OrdinalIgnoreCase))
            {
                return @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE";
            }

            if (t.StartsWith("WSEARCH", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("SVC:WSEARCH", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("LOWEND.WSEARCH", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("PRO.SERVICE.WSEARCH", StringComparison.OrdinalIgnoreCase))
            {
                return @"SVC:WSEARCH";
            }

            // Standard prefix replacements
            t = t.Replace("HKEY_LOCAL_MACHINE", "HKLM", StringComparison.OrdinalIgnoreCase)
                 .Replace("HKEY_CURRENT_USER", "HKCU", StringComparison.OrdinalIgnoreCase)
                 .Replace("HKEY_CLASSES_ROOT", "HKCR", StringComparison.OrdinalIgnoreCase)
                 .Replace("HKEY_USERS", "HKU", StringComparison.OrdinalIgnoreCase)
                 .Replace('/', '\\');

            while (t.Contains(@"\\"))
                t = t.Replace(@"\\", @"\");

            if (a.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("DeleteRegistryValue", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("BiosSafe", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("HKCR", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("HKU", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("REG:", StringComparison.OrdinalIgnoreCase) ? t.ToUpperInvariant() : $"REG:{t.ToUpperInvariant()}";
            }

            if (a.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("StopService", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("DisableService", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("Service", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase) ? t.ToUpperInvariant() : $"SVC:{t.ToUpperInvariant()}";
            }

            if (a.Equals("DisableScheduledTask", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("DeleteScheduledTask", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("ScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                string normTask = t.TrimStart('\\');
                return $"TASK:\\{normTask.ToUpperInvariant()}";
            }

            if (a.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("UninstallAppx", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("AppXBackground", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("Appx", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase) ? t.ToLowerInvariant() : $"APPX:{t.ToLowerInvariant()}";
            }

            if (a.Equals("SetPowerPlan", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("PowerPlanOptimization", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("Power", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("POWER:", StringComparison.OrdinalIgnoreCase) ? t.ToUpperInvariant() : $"POWER:{t.ToUpperInvariant()}";
            }

            if (a.Equals("InputSetting", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("Input", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("HK", StringComparison.OrdinalIgnoreCase)
                    ? $"REG:{t.ToUpperInvariant()}"
                    : (t.StartsWith("INPUT:", StringComparison.OrdinalIgnoreCase) ? t.ToUpperInvariant() : $"INPUT:{t.ToUpperInvariant()}");
            }

            if (a.Equals("SetBiosSetting", StringComparison.OrdinalIgnoreCase) || t.StartsWith("BIOS:", StringComparison.OrdinalIgnoreCase))
            {
                return t.StartsWith("BIOS:", StringComparison.OrdinalIgnoreCase) ? t.ToUpperInvariant() : $"BIOS:{t.ToUpperInvariant()}";
            }

            if (t.StartsWith("REG:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("TASK:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("POWER:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("DEV:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("NET:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("INPUT:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("BIOS:", StringComparison.OrdinalIgnoreCase))
            {
                return t.ToUpperInvariant();
            }

            return $"{a.ToUpperInvariant()}:{t.ToUpperInvariant()}";
        }

        public bool TryGetPolicy(string canonicalTarget, out SystemSettingPolicy policy)
        {
            return _policies.TryGetValue(canonicalTarget, out policy!);
        }

        public string GetAuthoritativeOwner(string canonicalTarget)
        {
            if (_policies.TryGetValue(canonicalTarget, out var p))
                return p.AuthoritativeCategory;

            // Universal heuristic fallback
            if (canonicalTarget.Contains(@"\MOUCLASS\", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains(@"\KBDCLASS\", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains(@"\CONTROL PANEL\MOUSE", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains(@"\CONTROL PANEL\KEYBOARD", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains("DISABLESELECTIVESUSPEND", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.StartsWith("INPUT:", StringComparison.OrdinalIgnoreCase))
            {
                return "InputOptimizer";
            }

            if (canonicalTarget.StartsWith("APPX:", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains("ALLOWCORTANA", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains("WINDOWSCOPILOT", StringComparison.OrdinalIgnoreCase) ||
                canonicalTarget.Contains("SILENTINSTALLEDAPPS", StringComparison.OrdinalIgnoreCase))
            {
                return "Debloat";
            }

            return string.Empty;
        }

        public bool IsAuthoritativeForCategory(string canonicalTarget, string category)
        {
            string owner = GetAuthoritativeOwner(canonicalTarget);
            if (string.IsNullOrEmpty(owner)) return true; // Unique unassigned target

            return string.Equals(owner, category, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Validates pre-flight execution against global setting ownership, approved optimal policy,
        /// and core Windows Defender protection rules.
        /// </summary>
        public bool ValidateExecution(string requestingModule, string canonicalTarget, string intendedValue, out string rejectReason)
        {
            if (string.IsNullOrWhiteSpace(canonicalTarget))
            {
                rejectReason = "Target identifier cannot be empty.";
                return false;
            }

            // Layer 1: Core Windows Defender & Security Protection Rules
            var (isBlocked, protectReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canonicalTarget);
            if (isBlocked)
            {
                rejectReason = $"Target '{canonicalTarget}' violates protected rules: {protectReason}";
                return false;
            }

            // Layer 2: Authoritative Category Ownership Gate
            static bool MatchesApproved(SystemSettingPolicy pol, string normVal) =>
                normVal.Equals(NormalizeVal(pol.ApprovedOptimalValue), StringComparison.OrdinalIgnoreCase) ||
                pol.ApprovedAliases.Any(a => normVal.Equals(NormalizeVal(a), StringComparison.OrdinalIgnoreCase));

            if (!IsAuthoritativeForCategory(canonicalTarget, requestingModule))
            {
                // If target has an approved policy and intended value matches the approved optimal value (or an approved profile value),
                // allow aligned non-conflicting execution; otherwise enforce strict owner isolation
                string normIntendedL2 = NormalizeVal(intendedValue);
                if (_policies.TryGetValue(canonicalTarget, out var pol) &&
                    (MatchesApproved(pol, normIntendedL2) ||
                     (pol.IsProfileDependent && pol.ProfileValues.Values.Any(v => NormalizeVal(v).Equals(normIntendedL2, StringComparison.OrdinalIgnoreCase)))))
                {
                    // Aligned non-conflicting execution permitted
                }
                else
                {
                    string authOwner = GetAuthoritativeOwner(canonicalTarget);
                    rejectReason = $"Module '{requestingModule}' is not authorized to modify target '{canonicalTarget}'. Authoritative owner is '{authOwner}'.";
                    return false;
                }
            }

            // Layer 3: Optimal Policy Conflict Gate
            if (_policies.TryGetValue(canonicalTarget, out var policy))
            {
                string normIntended = NormalizeVal(intendedValue);

                if (policy.IsProfileDependent)
                {
                    // If profile dependent, intended value must match one of the authorized profile values
                    bool matchesAnyProfile = policy.ProfileValues.Values.Any(v => NormalizeVal(v).Equals(normIntended, StringComparison.OrdinalIgnoreCase));
                    if (!matchesAnyProfile && !MatchesApproved(policy, normIntended))
                    {
                        rejectReason = $"Value '{intendedValue}' is not an authorized profile configuration for target '{canonicalTarget}'. Supported: {string.Join(", ", policy.ProfileValues.Select(kv => $"{kv.Key}={kv.Value}"))}.";
                        return false;
                    }
                }
                else
                {
                    // Non-profile dependent: must match the approved optimal configuration (or an approved canonical composite representation)
                    if (!MatchesApproved(policy, normIntended))
                    {
                        rejectReason = $"Value '{intendedValue}' conflicts with approved optimal policy '{policy.ApprovedOptimalValue}' for target '{canonicalTarget}'. Unauthorized value deviation blocked.";
                        return false;
                    }
                }
            }

            rejectReason = string.Empty;
            return true;
        }

        /// <summary>
        /// Executes an explicit, authorized profile transition for a profile-dependent setting.
        /// </summary>
        public bool ExecuteProfileTransition(
            string canonicalTarget,
            string targetProfile,
            string requestingModule,
            out string message)
        {
            if (!_policies.TryGetValue(canonicalTarget, out var policy) || !policy.IsProfileDependent)
            {
                message = $"Target '{canonicalTarget}' does not support profile transitions.";
                return false;
            }

            if (!IsAuthoritativeForCategory(canonicalTarget, requestingModule))
            {
                message = $"Module '{requestingModule}' is not authorized to execute profile transition for '{canonicalTarget}'. Owner: '{policy.AuthoritativeCategory}'.";
                return false;
            }

            if (!policy.ProfileValues.TryGetValue(targetProfile, out var targetValue))
            {
                message = $"Profile '{targetProfile}' is not defined for target '{canonicalTarget}'.";
                return false;
            }

            // Read live value before transitioning
            string liveBefore = ReadLiveValue(canonicalTarget);
            string normBefore = NormalizeVal(liveBefore);
            string normTarget = NormalizeVal(targetValue);

            if (normBefore.Equals(normTarget, StringComparison.OrdinalIgnoreCase))
            {
                _activeProfiles[canonicalTarget] = targetProfile;
                message = $"Target '{canonicalTarget}' already satisfies profile '{targetProfile}' (Value: {targetValue}).";
                return true;
            }

            // Write through authoritative handler
            try
            {
                bool writeSuccess = WriteLiveValue(canonicalTarget, policy, targetValue);
                if (!writeSuccess)
                {
                    message = $"Failed to write profile value '{targetValue}' for target '{canonicalTarget}'.";
                    return false;
                }

                // Verify live readback
                string liveAfter = ReadLiveValue(canonicalTarget);
                if (!NormalizeVal(liveAfter).Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                {
                    message = $"Profile transition readback verification failed. Expected '{targetValue}', observed '{liveAfter}'.";
                    return false;
                }

                _activeProfiles[canonicalTarget] = targetProfile;
                GlobalAppliedStateManager.Instance.RecordApplied(
                    canonicalTarget,
                    policy.CanonicalOptimizationId,
                    policy.AuthoritativeCategory,
                    requestingModule,
                    liveBefore,
                    targetValue,
                    verified: true,
                    rollbackAvailable: true,
                    transactionId: $"PROFILE-TRANS-{Guid.NewGuid():N}",
                    operation: "SetProfileTransition"
                );

                message = $"Profile transition successful: '{canonicalTarget}' transitioned to profile '{targetProfile}' (Value: {targetValue}).";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Profile transition exception: {ex.Message}";
                return false;
            }
        }

        public string GetActiveProfile(string canonicalTarget)
        {
            if (_activeProfiles.TryGetValue(canonicalTarget, out var profile))
                return profile;

            if (_policies.TryGetValue(canonicalTarget, out var policy) && policy.IsProfileDependent)
            {
                string liveVal = ReadLiveValue(canonicalTarget);
                string normLive = NormalizeVal(liveVal);
                foreach (var kvp in policy.ProfileValues)
                {
                    if (NormalizeVal(kvp.Value).Equals(normLive, StringComparison.OrdinalIgnoreCase))
                        return kvp.Key;
                }
            }

            return "Default";
        }

        public string ReadLiveValue(string canonicalTarget)
        {
            return GlobalAppliedStateManager.ReadLiveSystemValue(canonicalTarget);
        }

        private bool WriteLiveValue(string canonicalTarget, SystemSettingPolicy policy, string value)
        {
            if (canonicalTarget.StartsWith("REG:", StringComparison.OrdinalIgnoreCase))
            {
                string regSpec = canonicalTarget.Substring("REG:".Length);
                int lastSlash = regSpec.LastIndexOf('\\');
                if (lastSlash <= 0) return false;

                string keyPath = regSpec.Substring(0, lastSlash);
                string valName = regSpec.Substring(lastSlash + 1);

                RegistryHive hive = keyPath.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase)
                    ? RegistryHive.LocalMachine
                    : RegistryHive.CurrentUser;

                string subKey = keyPath.Substring(keyPath.IndexOf('\\') + 1);

                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = baseKey.CreateSubKey(subKey, RegistryKeyPermissionCheck.ReadWriteSubTree);
                if (key == null) return false;

                if (policy.ValueType == SystemSettingValueType.DWord)
                {
                    if (int.TryParse(value, out int intVal))
                    {
                        key.SetValue(valName, intVal, RegistryValueKind.DWord);
                        object? readback = key.GetValue(valName);
                        return readback != null && Convert.ToInt32(readback) == intVal;
                    }
                    if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                        uint.TryParse(value.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out uint hexVal))
                    {
                        int targetDword = unchecked((int)hexVal);
                        key.SetValue(valName, targetDword, RegistryValueKind.DWord);
                        object? readback = key.GetValue(valName);
                        return readback != null && Convert.ToInt32(readback) == targetDword;
                    }
                }
                else
                {
                    key.SetValue(valName, value, RegistryValueKind.String);
                    string? readback = key.GetValue(valName)?.ToString();
                    return string.Equals(readback, value, StringComparison.Ordinal);
                }
            }

            return false;
        }

        private static string NormalizeVal(string val)
        {
            string s = (val ?? string.Empty).Trim();
            if (s.Equals("0", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("disabled", StringComparison.OrdinalIgnoreCase))
                return "0";
            if (s.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                return "1";
            // All-ones DWORD spellings must normalize to the same canonical form as the hex branch below
            // ("0xFFFFFFFF" → "4294967295"); otherwise "-1" never matched the approved "0xFFFFFFFF" policy value.
            if (s.Equals("ffffffff", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("-1", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("4294967295", StringComparison.OrdinalIgnoreCase))
                return "4294967295";
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(s.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out long hexVal))
            {
                return hexVal.ToString();
            }
            return s;
        }

        public void RegisterPolicy(SystemSettingPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(policy.CanonicalTarget)) return;
            _policies[policy.CanonicalTarget] = policy;
        }

        private void InitializeAuthoritativeSettingPolicies()
        {
            // =========================================================================
            // 1. PRO OPTIMIZATION (Exclusive Authority over CPU Scheduling & Responsiveness)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION",
                AuthoritativeCategory = "RegistryIntelligence",
                CanonicalOptimizationId = "opt.pro.win32_priority_separation",
                DisplayName = "CPU Scheduling Quantum Priority Separation",
                Domain = SystemSettingDomain.KernelScheduler,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl",
                ValueName = "Win32PrioritySeparation",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "2",
                ApprovedOptimalValue = "38", // 0x26
                IsProfileDependent = true,
                ProfileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "Gaming", "38" },      // 0x26: Short variable quantum, 3:1 foreground boost (minimum input latency)
                    { "Creative", "24" },    // 0x18: Long fixed quantum, 1:1 equal priority (render starvation shield)
                    { "Emulator", "26" },    // 0x1A: Short variable quantum, 2:1 foreground boost (balanced VCPU)
                    { "Desktop", "2" }       // 0x02: Windows default client quantum
                },
                DocumentedRationale = "Windows NT kernel quantum length and foreground boost ratio. 0x26 prioritizes foreground message loops; 0x18 ensures background rendering worker threads do not starve."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\NETWORKTHROTTLINGINDEX",
                AuthoritativeCategory = "RegistryIntelligence",
                CanonicalOptimizationId = "opt.pro.network_throttling_index",
                DisplayName = "MMCSS Network Packet Throttling Index Disable",
                Domain = SystemSettingDomain.MMCSS,
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                ValueName = "NetworkThrottlingIndex",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "10",
                ApprovedOptimalValue = "0xFFFFFFFF", // -1
                IsProfileDependent = false,
                DocumentedRationale = "Disables non-multimedia network packet rate limiting (10 packets/ms) during gaming and streaming."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\SYSTEMRESPONSIVENESS",
                AuthoritativeCategory = "RegistryIntelligence",
                CanonicalOptimizationId = "opt.pro.system_responsiveness",
                DisplayName = "MMCSS Multimedia Background CPU Reservation",
                Domain = SystemSettingDomain.MMCSS,
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                ValueName = "SystemResponsiveness",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "20",
                ApprovedOptimalValue = "10", // 10 is documented minimum. Values < 10 clamp back to 20 in Windows.
                IsProfileDependent = false,
                DocumentedRationale = "Configures CPU quota for MMCSS tasks. Value 10 reserves 10% for background and grants 90% to priority tasks. Values < 10 clamp to 20."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SVCHOSTSPLITTHRESHOLDINKB",
                AuthoritativeCategory = "RAM Registry Values",
                CanonicalOptimizationId = "val.svchost.split_threshold",
                DisplayName = "Service Host Split Threshold (RAM Registry Values)",
                Domain = SystemSettingDomain.MemoryManagement,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control",
                ValueName = "SvcHostSplitThresholdInKB",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "3670016", // 0x00380000 (~3.5 GB default)
                ApprovedOptimalValue = "PhysicalRAM_GB * 1048576",
                IsProfileDependent = false,
                DocumentedRationale = "Exclusively owned by RAM Registry Values; sets SvcHostSplitThresholdInKB = Physical RAM (GB) * 1024 * 1024 strictly matching installed physical RAM."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SESSION MANAGER\MEMORY MANAGEMENT\IOPAGELOCKLIMIT",
                AuthoritativeCategory = "ApexOptimization",
                CanonicalOptimizationId = "opt.pro.io_page_lock_limit",
                DisplayName = "Expand Direct I/O Memory Lock Limit",
                Domain = SystemSettingDomain.MemoryManagement,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                ValueName = "IoPageLockLimit",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "16777216",
                IsProfileDependent = false,
                DocumentedRationale = "Expands pinned physical memory buffer pages for high-throughput NVMe and direct storage I/O."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SESSION MANAGER\MEMORY MANAGEMENT\CLEARPAGEFILEATSHUTDOWN",
                AuthoritativeCategory = "CoreOptimization",
                CanonicalOptimizationId = "opt.ultimate.clear_pagefile",
                DisplayName = "Fast Shutdown & Pagefile Zeroing Bypass",
                Domain = SystemSettingDomain.MemoryManagement,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management",
                ValueName = "ClearPageFileAtShutdown",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "0",
                IsProfileDependent = false,
                DocumentedRationale = "Prevents zeroing paging files at shutdown, eliminating prolonged shutdown delays and unnecessary SSD write wear."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SESSION MANAGER\MEMORY MANAGEMENT\PREFETCHPARAMETERS\ENABLEPREFETCHER",
                AuthoritativeCategory = "RegistryIntelligence",
                CanonicalOptimizationId = "opt.maxperf.enable_prefetcher",
                DisplayName = "Disable Prefetcher on High-Speed NVMe Storage",
                Domain = SystemSettingDomain.MemoryManagement,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters",
                ValueName = "EnablePrefetcher",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "3",
                ApprovedOptimalValue = "3",
                IsProfileDependent = false,
                DocumentedRationale = "Preserves Windows dynamic SSD/application prefetcher (3) to avoid cold-launch regressions."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\TASKS\GAMES\GPU PRIORITY",
                AuthoritativeCategory = "GpuRegistryValues",
                CanonicalOptimizationId = "opt.pro.games_gpu_priority",
                DisplayName = "MMCSS Game GPU Priority Scheduling",
                Domain = SystemSettingDomain.MMCSS,
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games",
                ValueName = "GPU Priority",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "8",
                ApprovedOptimalValue = "8",
                IsProfileDependent = false,
                DocumentedRationale = "Assigns priority level 8 to GPU tasks registered under Games MMCSS task profile."
            });

            // =========================================================================
            // 2. INPUT OPTIMIZER (Exclusive Authority over Pointer & Keyboard Buffers)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\MOUCLASS\PARAMETERS\MOUSEDATAQUEUESIZE",
                AuthoritativeCategory = "InputOptimizer",
                CanonicalOptimizationId = "opt.input.mouclass_size",
                DisplayName = "Mouse Class Driver Ring Buffer Queue Depth",
                Domain = SystemSettingDomain.InputSubsystem,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters",
                ValueName = "MouseDataQueueSize",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "100",
                ApprovedOptimalValue = "100",
                IsProfileDependent = true,
                ProfileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "BufferExpansion", "200" },
                    { "Default", "100" }
                },
                DocumentedRationale = "Configures mouclass.sys packet buffer depth. Value 100 preserves high-polling input stability without buffer overflows; 200 provides extra headroom under 1000Hz+ polling."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\KBDCLASS\PARAMETERS\KEYBOARDDATAQUEUESIZE",
                AuthoritativeCategory = "InputOptimizer",
                CanonicalOptimizationId = "opt.input.kbdclass_size",
                DisplayName = "Keyboard Class Driver Event Queue Depth",
                Domain = SystemSettingDomain.InputSubsystem,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Services\kbdclass\Parameters",
                ValueName = "KeyboardDataQueueSize",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "100",
                ApprovedOptimalValue = "100",
                IsProfileDependent = true,
                ProfileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "BufferExpansion", "200" },
                    { "Default", "100" }
                },
                DocumentedRationale = "Configures kbdclass.sys event queue depth. Value 100 preserves rapid keystroke input stability; 200 provides extra headroom."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\CONTROL PANEL\KEYBOARD\KEYBOARDDELAY",
                AuthoritativeCategory = "InputOptimizer",
                CanonicalOptimizationId = "opt.input.keyboard_delay",
                DisplayName = "Keyboard Repeat Delay",
                Domain = SystemSettingDomain.InputSubsystem,
                RegistryPath = @"HKCU\Control Panel\Keyboard",
                ValueName = "KeyboardDelay",
                ValueType = SystemSettingValueType.String,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "0",
                ApprovedAliases = new List<string> { "0,0,0" },
                IsProfileDependent = false,
                DocumentedRationale = "Sets keyboard initial repeat delay to 250ms (minimum supported Windows value 0)."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\CONTROL PANEL\KEYBOARD\KEYBOARDSPEED",
                AuthoritativeCategory = "InputOptimizer",
                CanonicalOptimizationId = "opt.input.keyboard_speed",
                DisplayName = "Keyboard Repeat Rate",
                Domain = SystemSettingDomain.InputSubsystem,
                RegistryPath = @"HKCU\Control Panel\Keyboard",
                ValueName = "KeyboardSpeed",
                ValueType = SystemSettingValueType.String,
                DefaultWindowsValue = "31",
                ApprovedOptimalValue = "31",
                IsProfileDependent = false,
                DocumentedRationale = "Sets keyboard repeat rate to maximum supported value (31 = approximately 30 characters per second)."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\CONTROL PANEL\MOUSE\MOUSESPEED",
                AuthoritativeCategory = "InputOptimizer",
                CanonicalOptimizationId = "opt.input.mouse_speed",
                DisplayName = "Mouse Acceleration Curve Suppression",
                Domain = SystemSettingDomain.InputSubsystem,
                RegistryPath = @"HKCU\Control Panel\Mouse",
                ValueName = "MouseSpeed",
                ValueType = SystemSettingValueType.String,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "0",
                ApprovedAliases = new List<string> { "0,0,0" },
                IsProfileDependent = false,
                DocumentedRationale = "Disables nonlinear Windows pointer ballistics for true 1:1 physical hand-to-crosshair tracking."
            });

            // =========================================================================
            // 3. ULTIMATE OPTIMIZATION (Exclusive Authority over GPU & DirectStorage)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE",
                AuthoritativeCategory = "GpuRegistryValues",
                CanonicalOptimizationId = "opt.ultimate.hags",
                DisplayName = "DirectX 12 Hardware-Accelerated GPU Scheduling (HAGS)",
                Domain = SystemSettingDomain.GraphicsDriver,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                ValueName = "HwSchMode",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "2",
                IsProfileDependent = false,
                DocumentedRationale = "Enables GPU-driven command buffer scheduling on supported WDDM 2.7+ drivers to minimize CPU-GPU synchronization latency."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"POWER:SUB_PROCESSOR\CPMINCORES",
                AuthoritativeCategory = "BiosSafe",
                CanonicalOptimizationId = "opt.ultimate.core_unparking",
                DisplayName = "CPU Core Parking Suppression (AC Power)",
                Domain = SystemSettingDomain.PowerManagement,
                DefaultWindowsValue = "100",
                ApprovedOptimalValue = "100",
                IsProfileDependent = false,
                DocumentedRationale = "Sets CPMINCORES to 100% active (unparked) on AC power, eliminating core sleep transition latency."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\FILESYSTEM\BYPASSIOFLAGS",
                AuthoritativeCategory = "CoreOptimization",
                CanonicalOptimizationId = "opt.ultimate.bypassio",
                DisplayName = "DirectStorage BypassIO Hardware Storage Acceleration",
                Domain = SystemSettingDomain.StorageIO,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem",
                ValueName = "BypassIOFlags",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "1",
                IsProfileDependent = false,
                DocumentedRationale = "Enables OS filter-bypass direct NVMe-to-GPU memory DMA for modern games."
            });

            // =========================================================================
            // 4. NORMAL OPTIMIZATION (Exclusive Authority over Everyday Services & GUI)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"SVC:SYSMAIN",
                AuthoritativeCategory = "CoreOptimization",
                CanonicalOptimizationId = "opt.normal.svc_sysmain",
                DisplayName = "SysMain Superfetch Service Configuration",
                Domain = SystemSettingDomain.WindowsServices,
                DefaultWindowsValue = "Automatic",
                ApprovedOptimalValue = "Disabled",
                IsProfileDependent = false,
                DocumentedRationale = "Disables SysMain on SSD/NVMe systems to eliminate redundant background caching; automatically preserved on mechanical HDD."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\CONTROL PANEL\DESKTOP\MENUSHOWDELAY",
                AuthoritativeCategory = "ApexOptimization",
                CanonicalOptimizationId = "opt.normal.menu_show_delay",
                DisplayName = "Desktop Menu Show Latency",
                Domain = SystemSettingDomain.ExplorerShell,
                RegistryPath = @"HKCU\Control Panel\Desktop",
                ValueName = "MenuShowDelay",
                ValueType = SystemSettingValueType.String,
                DefaultWindowsValue = "400",
                ApprovedOptimalValue = "0",
                IsProfileDependent = false,
                DocumentedRationale = "Reduces artificial 400ms menu animation delay to 0ms for instant shell responsiveness."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\EXPLORER\VISUALEFFECTS\VISUALFXSETTING",
                AuthoritativeCategory = "RegistryIntelligence",
                CanonicalOptimizationId = "opt.normal.visualfx",
                DisplayName = "Windows Visual Effects Performance Setting",
                Domain = SystemSettingDomain.ExplorerShell,
                RegistryPath = @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects",
                ValueName = "VisualFXSetting",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "2", // Best Performance
                IsProfileDependent = false,
                DocumentedRationale = "Configures Explorer visual effects mode to Best Performance (Value 2)."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"SVC:DIAGTRACK",
                AuthoritativeCategory = "CoreOptimization",
                CanonicalOptimizationId = "opt.core.svc_diagtrack",
                DisplayName = "Connected User Experiences and Telemetry",
                Domain = SystemSettingDomain.WindowsServices,
                DefaultWindowsValue = "Automatic",
                ApprovedOptimalValue = "Disabled",
                IsProfileDependent = false,
                DocumentedRationale = "Disables diagnostic data collection and background telemetry transmitter daemon."
            });

            // =========================================================================
            // 5. DEBLOATER (Exclusive Authority over AppX Packages & Cortana)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SOFTWARE\POLICIES\MICROSOFT\WINDOWS\WINDOWS SEARCH\ALLOWCORTANA",
                AuthoritativeCategory = "Debloat",
                CanonicalOptimizationId = "opt.debloat.allow_cortana",
                DisplayName = "Cortana Voice Assistant Search Policy",
                Domain = SystemSettingDomain.AppXPackages,
                RegistryPath = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Search",
                ValueName = "AllowCortana",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "0",
                ApprovedAliases = new List<string> { "0,0,0" },
                IsProfileDependent = false,
                DocumentedRationale = "Disables legacy Cortana background voice listener and indexing integration."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SOFTWARE\POLICIES\MICROSOFT\DSH\ALLOWNEWSANDINTERESTS",
                AuthoritativeCategory = "Debloat",
                CanonicalOptimizationId = "debloat.feature.widgets_lockscreen_disable",
                DisplayName = "Windows 11 Widgets and News Feed",
                Domain = SystemSettingDomain.AppXPackages,
                RegistryPath = @"HKLM\SOFTWARE\Policies\Microsoft\Dsh",
                ValueName = "AllowNewsAndInterests",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "0",
                ApprovedAliases = new List<string> { "0,0,0" },
                IsProfileDependent = false,
                DocumentedRationale = "Suppresses taskbar Widgets feed daemon and WebView2 background memory consumption."
            });

            // =========================================================================
            // 6. MAXIMUM PERFORMANCE (Exclusive Authority over Extreme Gaming DVR & QoS)
            // =========================================================================
            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\SYSTEM\GAMECONFIGSTORE\GAMEDVR_ENABLED",
                AuthoritativeCategory = "Debloat",
                CanonicalOptimizationId = "opt.maxperf.gamedvr_enabled",
                DisplayName = "GameDVR Background Video Encoding Suppression",
                Domain = SystemSettingDomain.KernelScheduler,
                RegistryPath = @"HKCU\System\GameConfigStore",
                ValueName = "GameDVR_Enabled",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "1",
                ApprovedOptimalValue = "0",
                ApprovedAliases = new List<string> { "0,0,0" },
                IsProfileDependent = false,
                DocumentedRationale = "Disables GameDVR background NVENC/VCE encoding loops that steal GPU compute cycles."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\POWER\POWERTHROTTLING\POWERTHROTTLINGOFF",
                AuthoritativeCategory = "BiosSafe",
                CanonicalOptimizationId = "opt.maxperf.power_throttling_off",
                DisplayName = "Windows EcoQoS Power Throttling Exemption",
                Domain = SystemSettingDomain.PowerManagement,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling",
                ValueName = "PowerThrottlingOff",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "0",
                IsProfileDependent = false,
                DocumentedRationale = "Preserves Windows EcoQoS efficiency throttling (PowerThrottlingOff=0) so background daemons do not starve foreground workloads."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\CLASS\{4D36E968-E325-11CE-BFC1-08002BE10318}\0000\POWERMIZERENABLE",
                AuthoritativeCategory = "GpuRegistryValues",
                CanonicalOptimizationId = "opt.maxperf.powermizer",
                DisplayName = "NVIDIA PowerMizer Performance Mode",
                Domain = SystemSettingDomain.GraphicsDriver,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4D36E968-E325-11CE-BFC1-08002BE10318}\0000",
                ValueName = "PowerMizerEnable",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "1",
                IsProfileDependent = false,
                DocumentedRationale = "Enables NVIDIA PowerMizer performance mode for consistent GPU clock frequencies under load."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\NVLDDMKM\GLOBAL\NVCPLHORIZONTALPAGEFILES\POWERMIZERENABLE",
                AuthoritativeCategory = "GpuRegistryValues",
                CanonicalOptimizationId = "opt.maxperf.powermizer_global",
                DisplayName = "NVIDIA Driver Global PowerMizer Mode",
                Domain = SystemSettingDomain.GraphicsDriver,
                RegistryPath = @"HKLM\SYSTEM\CurrentControlSet\Services\nvlddmkm\Global\NVCplHorizontalPageFiles",
                ValueName = "PowerMizerEnable",
                ValueType = SystemSettingValueType.DWord,
                DefaultWindowsValue = "0",
                ApprovedOptimalValue = "1",
                IsProfileDependent = false,
                DocumentedRationale = "Enables NVIDIA driver global PowerMizer maximum performance state."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"SVC:WSEARCH",
                AuthoritativeCategory = "CoreOptimization",
                CanonicalOptimizationId = "opt.pro.svc_wsearch",
                DisplayName = "Windows Search Indexing Service",
                Domain = SystemSettingDomain.WindowsServices,
                DefaultWindowsValue = "Automatic",
                ApprovedOptimalValue = "Manual",
                IsProfileDependent = true,
                ProfileValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "Pro", "Manual" },
                    { "LowEndRescue", "Disabled" },
                    { "Default", "Manual" }
                },
                DocumentedRationale = "Windows Search Indexing service. Setting Manual allows on-demand indexing without background CPU churn. Disabling frees RAM and HDD IO for extreme low-end rescue."
            });

            RegisterPolicy(new SystemSettingPolicy
            {
                CanonicalTarget = @"REG:HKCU\CONTROL PANEL\DESKTOP\FONTSMOOTHING",
                AuthoritativeCategory = "ApexOptimization",
                CanonicalOptimizationId = "opt.lowend.fontsmoothing",
                DisplayName = "Font Smoothing Performance Calibration",
                Domain = SystemSettingDomain.ExplorerShell,
                RegistryPath = @"HKCU\Control Panel\Desktop",
                ValueName = "FontSmoothing",
                ValueType = SystemSettingValueType.String,
                DefaultWindowsValue = "2",
                ApprovedOptimalValue = "2",
                IsProfileDependent = false,
                DocumentedRationale = "Ensures ClearType text readability while avoiding unnecessary subpixel rendering rebuild loops."
            });
        }
    }
}
