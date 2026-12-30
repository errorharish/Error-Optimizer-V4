using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;

namespace BiosOptimizer.Core.ActionHandlers;

public class PowerPlanOptimizationHandler : IActionHandler
{
    public string ActionName => "SetPowerPlan";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (entry == null) return TargetState.NotApplicable;

        var (_, targetGuid) = ParseTarget(entry);

        // Safety gate for laptops on battery
        if (context != null && context.IsLaptop && context.HasBattery && context.MachineProfile?.IsOnBattery == true)
        {
            if (targetGuid.Equals(PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                targetGuid.Equals(PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase))
                return TargetState.NotApplicable;
        }

        // Modern Standby (S0ix) laptops/PCs often strip S3 High Performance schemes
        if (HardwareAnalyzer.IsModernStandbyPlatform() &&
            targetGuid.Equals(PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase))
        {
            var plans = PowerPlanEngine.Instance.DiscoverPowerPlansAsync().GetAwaiter().GetResult();
            bool hasHighPerf = plans.Any(p => p.IsInstalled &&
                (p.Guid.Equals(PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
                 p.Name.Equals("High performance", StringComparison.OrdinalIgnoreCase)));
            if (!hasHighPerf)
                return TargetState.NotApplicable;
        }

        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var result = new OptimizationResult
        {
            ItemId = entry.Id,
            ActionName = ActionName,
            Category = entry.Category,
            DisplayName = entry.DisplayName
        };

        var (targetName, targetGuid) = ParseTarget(entry);
        var (currentGuid, currentName) = PowerPlanEngine.Instance.GetActiveSchemeNative();
        string currentGuidStr = PowerPlanEngine.NormalizeGuid(currentGuid.ToString());

        // 1. Check if already active (only when live scheme GUID was actually queried)
        if (currentGuid != Guid.Empty &&
            !string.IsNullOrEmpty(currentGuidStr) &&
            (currentGuidStr.Equals(targetGuid, StringComparison.OrdinalIgnoreCase) ||
             (!string.IsNullOrEmpty(targetName) && currentName.Equals(targetName, StringComparison.OrdinalIgnoreCase)) ||
             AppOwnedPlanSatisfiesTarget(currentGuidStr, targetGuid)))
        {
            result.Status = ResultStatus.AlreadyOptimized;
            result.Message = $"Power scheme is already set to {currentName} ({currentGuidStr}).";
            return result;
        }

        // 2. Resolve installed plan or create if needed
        var plans = PowerPlanEngine.Instance.DiscoverPowerPlansAsync().GetAwaiter().GetResult();
        var match = plans.FirstOrDefault(p => p.Guid.Equals(targetGuid, StringComparison.OrdinalIgnoreCase) && p.IsInstalled)
                 ?? plans.FirstOrDefault(p => !string.IsNullOrEmpty(targetName) && p.Name.IndexOf(targetName, StringComparison.OrdinalIgnoreCase) >= 0 && p.IsInstalled);

        string guidToApply = match?.Guid ?? targetGuid;

        // 2. Capture and verify before state in Universal Backup Manager BEFORE activating or creating any scheme
        var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CapturePowerPlanTweak(
            entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
            targetName,
            currentGuidStr,
            guidToApply,
            "SAFE"
        );
        if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
        {
            result.Status = ResultStatus.Failed;
            result.Message = bkErr;
            return result;
        }

        // If target is Ultimate Performance and not yet installed, enable it
        if ((match == null || !match.IsInstalled) && targetGuid.Equals(PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase))
        {
            var enableRes = PowerPlanEngine.Instance.EnableUltimatePerformanceAsync().GetAwaiter().GetResult();
            if (enableRes.Success && enableRes.Verified)
            {
                result.Status = ResultStatus.Success;
                result.Message = $"Activated {enableRes.ActiveSchemeName} ({enableRes.ActiveSchemeGuid}) - Verified.";
                return result;
            }
        }

        // Apply and Verify via canonical PowerPlanEngine
        var applyRes = PowerPlanEngine.Instance.ApplyPowerPlanAsync(guidToApply, PowerPlanChangeSource.USER_REQUEST).GetAwaiter().GetResult();
        if (applyRes.Success && applyRes.Verified)
        {
            result.Status = ResultStatus.Success;
            result.Message = $"Activated {applyRes.ActiveSchemeName} ({applyRes.ActiveSchemeGuid}) - Verified.";
            return result;
        }

        result.Status = ResultStatus.Failed;
        result.Message = applyRes.Message;
        return result;
    }

    /// <summary>
    /// The active scheme is the app's own AI Max Performance plan (created, tuned and verified by the canonical
    /// PowerPlanEngine from an Ultimate/High-Performance base) and the requested target is a stock Ultimate or
    /// High Performance plan. That target is already satisfied: switching away would displace the app's own tuned
    /// plan and make two owners fight over the single active-scheme setting.
    /// </summary>
    public static bool AppOwnedPlanSatisfiesTarget(string? currentGuid, string? targetGuid)
    {
        if (string.IsNullOrWhiteSpace(currentGuid) || string.IsNullOrWhiteSpace(targetGuid)) return false;
        if (!PowerPlanEngine.NormalizeGuid(currentGuid).Equals(PowerPlanEngine.AI_MAX_PERF_GUID_STR, StringComparison.OrdinalIgnoreCase))
            return false;
        string t = PowerPlanEngine.NormalizeGuid(targetGuid);
        return t.Equals(PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
               t.Equals(PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
               t.Equals(PowerPlanEngine.HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase);
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        var (guid, name) = PowerPlanEngine.Instance.GetActiveSchemeNative();
        string guidStr = PowerPlanEngine.NormalizeGuid(guid.ToString());
        return !string.IsNullOrEmpty(name) ? $"{name} ({guidStr})" : guidStr;
    }

    private static (string targetName, string targetGuid) ParseTarget(OptimizationEntry entry)
    {
        string valStr = entry.Value?.ToString()?.Trim() ?? "";
        string tgtStr = entry.Target?.Trim() ?? "";

        string guid = "";
        string name = "";

        if (Guid.TryParse(valStr, out _)) guid = PowerPlanEngine.NormalizeGuid(valStr);
        else if (Guid.TryParse(tgtStr, out _)) guid = PowerPlanEngine.NormalizeGuid(tgtStr);

        if (string.IsNullOrEmpty(guid))
        {
            if (tgtStr.IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0 || valStr.IndexOf("Ultimate", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                guid = PowerPlanEngine.UltimatePerformanceGuid;
                name = "Ultimate Performance";
            }
            else if (tgtStr.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0 || valStr.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                guid = PowerPlanEngine.HighPerformanceGuid;
                name = "High Performance";
            }
            else if (tgtStr.IndexOf("Balanced", StringComparison.OrdinalIgnoreCase) >= 0 || valStr.IndexOf("Balanced", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                guid = PowerPlanEngine.BalancedGuid;
                name = "Balanced";
            }
            else
            {
                guid = PowerPlanEngine.HighPerformanceGuid;
                name = "High Performance";
            }
        }
        else
        {
            if (guid.Equals(PowerPlanEngine.UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase)) name = "Ultimate Performance";
            else if (guid.Equals(PowerPlanEngine.HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) || guid.Equals(PowerPlanEngine.HighPerformanceAltGuid, StringComparison.OrdinalIgnoreCase)) name = "High Performance";
            else if (guid.Equals(PowerPlanEngine.BalancedGuid, StringComparison.OrdinalIgnoreCase)) name = "Balanced";
            else if (guid.Equals(PowerPlanEngine.PowerSaverGuid, StringComparison.OrdinalIgnoreCase)) name = "Power Saver";
            else name = !string.IsNullOrEmpty(tgtStr) && !Guid.TryParse(tgtStr, out _) ? tgtStr : "Custom Power Plan";
        }

        return (name, guid);
    }

    public class PowerSchemeInfo
    {
        public string Guid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    public static List<PowerSchemeInfo> ListAllSchemes()
    {
        var plans = PowerPlanEngine.Instance.DiscoverPowerPlansAsync().GetAwaiter().GetResult();
        return plans.Select(p => new PowerSchemeInfo
        {
            Guid = p.Guid,
            Name = p.Name,
            IsActive = p.IsActive
        }).ToList();
    }
}


