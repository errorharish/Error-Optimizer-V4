#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.Core.V4.Safety;

namespace BiosOptimizer.Core.V4.Apex
{
    /// <summary>
    /// Non-bypassable SafetyKernel & Safety Policy gate for APEX Optimization.
    /// Enforces R01–R28, S01–S07, NeverTouchServices, ManualOnlyServices, HardProtectRegistry
    /// (Windows Defender, Secure Boot, BitLocker, TPM), and ProtectedApplicationPolicy.
    /// </summary>
    public sealed class ApexSafetyValidator
    {
        private static readonly Lazy<ApexSafetyValidator> _instance = new(() => new ApexSafetyValidator());
        public static ApexSafetyValidator Instance => _instance.Value;

        private readonly ProtectedProcessPolicy _processPolicy = new();

        public static readonly HashSet<string> NeverTouchServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "WinDefend", "SecurityHealthService", "mpssvc", "wscsvc", "Sense", "WdNisSvc",
            "AudioSrv", "AudioEndpointBuilder", "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay",
            "Power", "EventLog", "EventSystem", "BrokerInfrastructure", "SystemEventsBroker",
            "TimeBrokerSvc", "Schedule", "CryptSvc", "Dhcp", "Dnscache", "netprofm", "nsi",
            "Winmgmt", "LSM", "FontCache", "StateRepository", "ProfSvc", "gpsvc",
            "LanmanWorkstation", "LanmanServer", "Themes", "WlanSvc", "WwanSvc", "NlaSvc", "Netman",
            "BDESVC", "TBS", "TrustedInstaller", "WSearch", "SysMain"
        };

        public static readonly HashSet<string> ManualOnlyServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "UsoSvc", "wuauserv", "BITS", "DoSvc"
        };

        public static readonly HashSet<string> ProtectedPeripheralTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "logitech", "lghub", "razer", "synapse", "corsair", "icue", "steelseries", "elgato", "streamdeck"
        };

        private static readonly string[] ProtectedSecurityAndBootRegTokens =
        {
            @"BCD00000000",
            @"HARDWARE\DESCRIPTION",
            @"SAM\SAM",
            @"\SECURITY\",
            @"\WINDOWS DEFENDER",
            @"\POLICIES\MICROSOFT\WINDOWS DEFENDER",
            @"\SYSTEM\CURRENTCONTROLSET\CONTROL\SECUREBOOT",
            @"\SYSTEM\CURRENTCONTROLSET\SERVICES\WINDEFEND",
            @"\SYSTEM\CURRENTCONTROLSET\SERVICES\SECURITYHEALTHSERVICE",
            @"\SYSTEM\CURRENTCONTROLSET\SERVICES\MPSSVC",
            @"\SYSTEM\CURRENTCONTROLSET\SERVICES\TPM",
            @"\POLICIES\MICROSOFT\FVE", // BitLocker FVE policies
            @"\SYSTEM\CURRENTCONTROLSET\CONTROL\BITLOCKER"
        };

        public bool ValidateCandidate(ApexCandidateDto? candidate, out string explanation)
        {
            explanation = string.Empty;

            if (candidate == null ||
                string.IsNullOrWhiteSpace(candidate.CandidateId) ||
                string.IsNullOrWhiteSpace(candidate.ActionType) ||
                string.IsNullOrWhiteSpace(candidate.Target))
            {
                explanation = "[SAFETY KERNEL FAIL-CLOSED] Candidate has missing or ambiguous action/target definition.";
                return false;
            }

            string action = ApexRuntimeServices.NormalizeActionName(candidate.ActionType, candidate.Target);
            string target = candidate.Target.Trim();

            if (candidate.CandidateId.Equals(BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase) &&
                action.Equals("WindowsUpdateControl", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 1. Disallow empty/generic targets or security-sensitive security/boot/TPM/BitLocker/Defender strings
            if (action.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase) ||
                candidate.Category == ApexCategory.SystemIntegrity)
            {
                if (NeverTouchServices.Contains(target) || ProtectedApplicationPolicy.Instance.IsServiceProtected(target, candidate.DisplayName))
                {
                    explanation = $"[SAFETY INVARIANT R20] Service '{target}' is protected (Defender/Core OS/Audio/Security/Driver) and cannot be modified.";
                    return false;
                }

                if (ManualOnlyServices.Contains(target))
                {
                    string val = ApexRuntimeServices.ExtractScalarString(candidate.TargetValue);
                    if (val.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        explanation = $"[SAFETY INVARIANT S04] Service '{target}' must remain Manual/Demand-start and cannot be Disabled.";
                        return false;
                    }
                }
            }

            // 2. Scheduled Task & Startup Protection
            if (action.Equals("DisableScheduledTask", StringComparison.OrdinalIgnoreCase))
            {
                if (ProtectedApplicationPolicy.Instance.IsScheduledTaskProtected(target, candidate.DisplayName) ||
                    target.Contains("Defender", StringComparison.OrdinalIgnoreCase) ||
                    target.Contains("BitLocker", StringComparison.OrdinalIgnoreCase) ||
                    target.Contains("TPM", StringComparison.OrdinalIgnoreCase))
                {
                    explanation = $"[SAFETY INVARIANT S05] Scheduled task '{target}' is protected system/security infrastructure.";
                    return false;
                }
            }

            if (action.Equals("DisableStartupEntry", StringComparison.OrdinalIgnoreCase))
            {
                if (ProtectedApplicationPolicy.Instance.IsStartupEntryProtected(target, null, null, null) ||
                    target.Contains("SecurityHealth", StringComparison.OrdinalIgnoreCase) ||
                    target.Contains("WindowsDefender", StringComparison.OrdinalIgnoreCase))
                {
                    explanation = $"[SAFETY INVARIANT S06] Startup entry '{target}' is protected security or hardware controller software.";
                    return false;
                }
            }

            // 3. Process / Peripheral Protection
            if (action.Equals("SetProcessPriority", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("ProcessTerminate", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var sig in ProtectedPeripheralTokens)
                {
                    if (target.Contains(sig, StringComparison.OrdinalIgnoreCase) ||
                        candidate.DisplayName.Contains(sig, StringComparison.OrdinalIgnoreCase))
                    {
                        if (action.Equals("ProcessTerminate", StringComparison.OrdinalIgnoreCase))
                        {
                            explanation = $"[SAFETY INVARIANT S06] Peripheral controller '{target}' is protected.";
                            return false;
                        }
                    }
                }

                string procName = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target[..^4] : target;
                if (action.Equals("ProcessTerminate", StringComparison.OrdinalIgnoreCase) && _processPolicy.IsProtectedProcess(procName))
                {
                    explanation = $"[SAFETY KERNEL R01-R28] Process '{target}' is protected.";
                    return false;
                }
            }

            // 4. HardProtectRegistry + Defender/SecureBoot/BitLocker/TPM/SAM/BCD Protection
            if (action.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase))
            {
                if (HardProtectRegistry.IsRegressiveRegistryWrite(target, ApexRuntimeServices.ExtractScalarString(candidate.TargetValue), out string regReason))
                {
                    explanation = $"[HARDPROTECT R02] {regReason}";
                    return false;
                }

                string upper = target.ToUpperInvariant();
                foreach (var tok in ProtectedSecurityAndBootRegTokens)
                {
                    if (upper.Contains(tok, StringComparison.Ordinal))
                    {
                        explanation = $"[SAFETY INVARIANT R02] Registry key '{target}' touches protected boot/security/Defender/BitLocker/TPM configuration.";
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
