using System;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;

namespace BiosOptimizer.Core.ActionHandlers;

public class GpuPerformanceHandler : IActionHandler
{
    public string ActionName => "SetGpuPerformance";

    private const string MmcssGamesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (string.IsNullOrWhiteSpace(context?.HardwareProfile?.GPU)) return TargetState.NotApplicable;
        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
            "HKLM", MmcssGamesKey, "GPU Priority", RegistryValueKind.DWord, allowCreateSubKey: true);
        if (probe.RequiresAdmin) return TargetState.RequiresAdmin;
        if (probe.PermissionDeniedByAcl || !probe.CanWrite) return TargetState.Protected;
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        string current = GetCurrentValueDisplay(entry);
        if (current.Contains("Scheduling=High, SFIO=High"))
        {
            return new OptimizationResult
            {
                Status = ResultStatus.AlreadyOptimized,
                ItemId = "GPUPerformance",
                DisplayName = "MMCSS Games multimedia scheduling and SFIO priority already optimized"
            };
        }

        try
        {
            // U1: MMCSS Tasks\Games has a single owner (GpuRegistryValueEngine). It captures BackupManager
            // backups for exactly the values it changes (Scheduling Category, SFIO Priority) and verifies by readback.
            // 'Priority' (treated as 2 under High) and 'GPU Priority' (unused) are no longer overwritten.
            var (ok, msg) = BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.Instance.ApplyAuthoritativeMmcssGames();
            if (ok && GetCurrentValueDisplay(entry).Contains("Scheduling=High, SFIO=High"))
            {
                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = "GPUPerformance",
                    DisplayName = "Configured MMCSS Games Multimedia Scheduling (High Category / SFIO High) — Verified"
                };
            }

            return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = ok ? "Registry readback verification failed." : msg };
        }
        catch (UnauthorizedAccessException)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = "Administrator privilege required to configure MMCSS Games scheduling." };
        }
        catch (Exception ex)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = ex.Message };
        }
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm64.OpenSubKey(MmcssGamesKey, false);
            if (key != null)
            {
                string? sched = key.GetValue("Scheduling Category")?.ToString();
                string? sfio = key.GetValue("SFIO Priority")?.ToString();
                if (string.Equals(sched, "High", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(sfio, "High", StringComparison.OrdinalIgnoreCase))
                {
                    return "Scheduling=High, SFIO=High (MMCSS Active)";
                }
                return $"Scheduling={sched ?? "default"}, SFIO={sfio ?? "default"}";
            }
        }
        catch { }
        return "Default";
    }
}
