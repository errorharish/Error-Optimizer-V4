#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Bridges the Background Process & Service Management Engine with SafetyKernel (R01-R28, S01-S07).
    /// Fails closed on any veto or evaluation exception.
    /// </summary>
    public class SafetyKernelAdapter
    {
        private static readonly Lazy<SafetyKernelAdapter> _instance =
            new(() => new SafetyKernelAdapter());
        public static SafetyKernelAdapter Instance => _instance.Value;

        private readonly SafetyKernel _safetyKernel;

        public SafetyKernelAdapter(SafetyKernel? safetyKernel = null)
        {
            _safetyKernel = safetyKernel ?? SafetyKernel.Instance;
        }

        public bool ValidateProcessKill(
            ProcessStableIdentity identity,
            bool isGamingActive,
            bool isEditingActive,
            out string ruleCode,
            out string reason,
            IReadOnlyDictionary<int, ProcessIdentityDto>? processTree = null)
        {
            ruleCode = string.Empty;
            reason = string.Empty;

            if (identity == null)
            {
                ruleCode = "R01";
                reason = "Null process identity reference (fail-closed).";
                return false;
            }

            try
            {
                var dto = new ProcessIdentityDto
                {
                    ProcessId = identity.ProcessId,
                    ProcessName = identity.ProcessName,
                    ExecutablePath = identity.ExecutablePath,
                    StartTime = identity.StartTimeUtc,
                    ParentProcessId = identity.ParentProcessId,
                    ParentProcessName = identity.ParentProcessName
                };

                var verdict = _safetyKernel.EvaluateProcessKill(
                    dto,
                    isGamingActive,
                    isEditingActive,
                    out ruleCode,
                    out reason,
                    processTree);

                if (verdict == SafetyVerdict.Deny)
                {
                    reason = $"SafetyKernel Veto ({ruleCode}): {reason}";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                ruleCode = "SAFETY_KERNEL_EXCEPTION";
                reason = $"SafetyKernel evaluation exception ({ex.Message}). Fail closed.";
                return false;
            }
        }

        public bool ValidateServiceStop(
            string serviceName,
            uint serviceType,
            uint controlsAccepted,
            uint startType,
            bool hasRunningDependents,
            bool isGamingActive,
            bool isEditingActive,
            out string ruleCode,
            out string reason)
        {
            return ValidateServiceStop(
                serviceName,
                serviceType,
                controlsAccepted,
                startType,
                hasRunningDependents,
                isGamingActive,
                isEditingActive,
                allowClosedAppServiceGovernance: false,
                out ruleCode,
                out reason);
        }

        public bool ValidateServiceStop(
            string serviceName,
            uint serviceType,
            uint controlsAccepted,
            uint startType,
            bool hasRunningDependents,
            bool isGamingActive,
            bool isEditingActive,
            bool allowClosedAppServiceGovernance,
            out string ruleCode,
            out string reason,
            string? displayName = null,
            string? binaryPath = null,
            string? publisher = null)
        {
            ruleCode = string.Empty;
            reason = string.Empty;

            try
            {
                var verdict = _safetyKernel.EvaluateServiceStop(
                    serviceName,
                    serviceType,
                    controlsAccepted,
                    startType,
                    hasRunningDependents,
                    isGamingActive,
                    isEditingActive,
                    allowClosedAppServiceGovernance,
                    out ruleCode,
                    out reason,
                    displayName,
                    binaryPath,
                    publisher);

                if (verdict == SafetyVerdict.Deny)
                {
                    reason = $"SafetyKernel Service Veto ({ruleCode}): {reason}";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                ruleCode = "SAFETY_KERNEL_SERVICE_EXCEPTION";
                reason = $"SafetyKernel service evaluation exception ({ex.Message}). Fail closed.";
                return false;
            }
        }
    }
}
