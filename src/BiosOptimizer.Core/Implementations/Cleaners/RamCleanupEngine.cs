#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using BiosOptimizer.Core.Implementations.Memory;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.Implementations.Cleaners;

public sealed class StandbyCleanupDetailedResult
{
    public bool Succeeded { get; set; }
    public bool RequiresAdmin { get; set; }
    public bool StandbyPurged { get; set; }
    public bool WorkingSetsTrimmed { get; set; }
    public long AvailableBeforeBytes { get; set; }
    public long AvailableAfterBytes { get; set; }
    public long StandbyBeforeBytes { get; set; }
    public long StandbyAfterBytes { get; set; }
    public long StandbyReclaimedBytes { get; set; }
    public long WorkingSetReclaimedBytes { get; set; }
    public long TotalReclaimedBytes { get; set; }
    public string Message { get; set; } = string.Empty;
}

public class RamCleanupEngine : ICleanerEngine
{
    public string EngineId => "ram-cleanup";
    public string DisplayName => "RAM & Standby Memory Cleanup";

    public CleanupScanDto Scan()
    {
        var provider = WindowsMemoryListProvider.Instance;
        var snap = provider.GetCurrentSnapshot();
        long standbyOrTrim = snap.IsNativeKernelQueried && snap.StandbyCacheBytes > 0
            ? snap.StandbyCacheBytes
            : 0;

        return new CleanupScanDto
        {
            Category = "RAM",
            IsSafeToClean = provider.IsSupported,
            TotalSizeInBytes = standbyOrTrim,
            FileCount = 0,
            ScannedPaths = new List<string>
            {
                snap.IsNativeKernelQueried
                    ? $"Standby Cache: {snap.StandbyFormatted} · Available: {snap.AvailableFormatted}"
                    : $"Available Physical RAM: {snap.AvailableFormatted} (Kernel Standby List requires SeProfileSingleProcessPrivilege)"
            }
        };
    }

    public StandbyCleanupDetailedResult CleanWithDetails(CancellationToken ct = default, bool purgeStandbyOnly = false)
    {
        var provider = WindowsMemoryListProvider.Instance;
        var before = provider.GetCurrentSnapshot();

        var detail = new StandbyCleanupDetailedResult
        {
            AvailableBeforeBytes = before.AvailableBytes,
            StandbyBeforeBytes = before.StandbyCacheBytes
        };

        // Guard against evicting cached textures/projects during active workloads or healthy RAM usage (<80%)
        var pressure = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
        if (pressure.IsActiveWorkloadProtected || pressure.PhysicalLoadPercent < 80.0)
        {
            detail.Succeeded = true;
            detail.AvailableAfterBytes = before.AvailableBytes;
            detail.StandbyAfterBytes = before.StandbyCacheBytes;
            detail.TotalReclaimedBytes = 0;
            detail.Message = pressure.IsActiveWorkloadProtected
                ? $"Preserved Standby cache for active protected workload ({pressure.ActiveWorkloadName})."
                : $"Memory headroom is healthy ({pressure.PhysicalLoadPercent:F0}% used); Standby cache preserved to avoid page-fault stutters.";
            return detail;
        }

        MemoryCleanupResult? standbyRes = null;
        if (provider.IsSupported)
        {
            try
            {
                bool useLowPriOnly = provider.IsLowPriorityStandbySupported;
                standbyRes = provider.ExecuteStandbyPurgeAsync(lowPriorityOnly: useLowPriOnly, ct).GetAwaiter().GetResult();
                detail.StandbyPurged = standbyRes.Succeeded;
            }
            catch (Exception ex)
            {
                standbyRes = new MemoryCleanupResult { Succeeded = false, IsSupported = true, SummaryMessage = ex.Message };
            }
        }
        else
        {
            detail.RequiresAdmin = true;
        }

        MemoryCleanupResult? wsRes = null;
        if (!purgeStandbyOnly)
        {
            try
            {
                wsRes = provider.ExecuteWorkingSetTrimAsync(ct).GetAwaiter().GetResult();
                detail.WorkingSetsTrimmed = wsRes.Succeeded;
            }
            catch { }
        }

        var after = provider.GetCurrentSnapshot();
        detail.AvailableAfterBytes = after.AvailableBytes;
        detail.StandbyAfterBytes = after.StandbyCacheBytes;

        long standbyDelta = (before.IsNativeKernelQueried && after.IsNativeKernelQueried && before.StandbyCacheBytes >= 0 && after.StandbyCacheBytes >= 0)
            ? Math.Max(0, before.StandbyCacheBytes - after.StandbyCacheBytes)
            : 0;
        long wsDelta = wsRes?.ReclaimedBytes ?? 0;

        detail.StandbyReclaimedBytes = standbyDelta;
        detail.WorkingSetReclaimedBytes = Math.Max(wsDelta, 0);
        // Report ONLY verified kernel-measured Standby Cache reclaimed (never unverified working-set / available RAM fluctuations)
        detail.TotalReclaimedBytes = standbyDelta;

        if (detail.StandbyPurged)
        {
            detail.Succeeded = true;
            detail.RequiresAdmin = false;
            detail.Message = detail.StandbyReclaimedBytes > 0
                ? $"Standby list purged: {MemorySnapshot.FormatBytes(before.StandbyCacheBytes)} -> {MemorySnapshot.FormatBytes(after.StandbyCacheBytes)} ({MemorySnapshot.FormatBytes(detail.StandbyReclaimedBytes)} reclaimed)."
                : $"Standby list already minimal ({MemorySnapshot.FormatBytes(after.StandbyCacheBytes)} standby cache; no measurable RAM reclaimed).";
        }
        else
        {
            detail.Succeeded = false;
            detail.RequiresAdmin = true;
            detail.Message = detail.WorkingSetsTrimmed
                ? $"Trimmed non-elevated background working sets ({MemorySnapshot.FormatBytes(detail.WorkingSetReclaimedBytes)}), but Administrator privilege (SeProfileSingleProcessPrivilege) is required to purge the Windows Standby List."
                : "Administrator privilege (SeProfileSingleProcessPrivilege) or connected background service is required to purge Windows Standby List.";
        }

        return detail;
    }

    public long Clean()
    {
        var details = CleanWithDetails();
        return details.TotalReclaimedBytes;
    }
}
