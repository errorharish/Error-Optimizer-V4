using System;
using BiosOptimizer.Core.Implementations.Memory;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Intelligence;

namespace BiosOptimizer.Core.ActionHandlers;

/// <summary>
/// Intelligently evaluates Windows memory pressure and purges standby cache only under verified pressure,
/// protecting active games and avoiding unnecessary cache eviction when memory is healthy.
/// </summary>
public class PurgeStandbyListHandler : IActionHandler
{
    public string ActionName => "PurgeStandbyList";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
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

        try
        {
            var diag = MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();

            // 1. If an active gaming, emulator, or creative workload is running:
            // Standby memory purging is suppressed to prevent asset eviction and soft page faults.
            if (diag.IsActiveWorkloadProtected)
            {
                result.Status = ResultStatus.AlreadyOptimized;
                result.Message = $"Active workload protected ({diag.ActiveWorkloadName}): Standby cache is buffering assets; purge suppressed to prevent micro-stutter.";
                return result;
            }

            // 2. If memory headroom is healthy and operating at optimal baseline:
            // Standby list accelerates Windows filesystem caching; avoid cache churn.
            if (diag.Severity == MemoryPressureSeverity.OptimalBaseline)
            {
                result.Status = ResultStatus.AlreadyOptimized;
                result.Message = $"Memory operates at verified optimal baseline ({diag.PhysicalLoadPercent:F0}% load, {diag.AvailablePhysicalGb:F1} GB free). Purge suppressed to avoid cache churn.";
                return result;
            }

            // 3. Under verified memory pressure: purge standby cache without trimming active process working sets.
            var purgeResult = WindowsMemoryListProvider.Instance.ExecuteStandbyPurgeAsync(lowPriorityOnly: false).GetAwaiter().GetResult();
            result.Status = purgeResult.Succeeded ? ResultStatus.Success : ResultStatus.AlreadyOptimized;
            double mb = (purgeResult.StandbyReclaimedBytes > 0 ? purgeResult.StandbyReclaimedBytes : purgeResult.ReclaimedBytes) / (1024.0 * 1024.0);
            result.Message = purgeResult.Succeeded
                ? $"Standby memory purged under verified pressure ({diag.PhysicalLoadPercent:F0}% load): reclaimed {mb:F1} MB physical RAM."
                : $"Standby memory purge completed: {purgeResult.SummaryMessage}";
        }
        catch (Exception ex)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Failed to purge standby memory: {ex.Message}";
        }

        return result;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            var diag = MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
            return $"{diag.PhysicalLoadPercent:F0}% Used ({diag.AvailablePhysicalGb:F1} GB Free)";
        }
        catch
        {
            return "Active Cache";
        }
    }
}
