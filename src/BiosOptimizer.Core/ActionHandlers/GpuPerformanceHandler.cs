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
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            string prevGpu = "VALUE DID NOT EXIST";
            string prevSched = "VALUE DID NOT EXIST";
            string prevSfio = "VALUE DID NOT EXIST";
            string prevPri = "VALUE DID NOT EXIST";
            using (var readKey = hklm64.OpenSubKey(MmcssGamesKey, false))
            {
                prevGpu = readKey?.GetValue("GPU Priority")?.ToString() ?? "VALUE DID NOT EXIST";
                prevSched = readKey?.GetValue("Scheduling Category")?.ToString() ?? "VALUE DID NOT EXIST";
                prevSfio = readKey?.GetValue("SFIO Priority")?.ToString() ?? "VALUE DID NOT EXIST";
                prevPri = readKey?.GetValue("Priority")?.ToString() ?? "VALUE DID NOT EXIST";
            }

            string profileName = entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual";
            var bkTx1 = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureRegistryTweak(
                profileName,
                "MMCSS Games Scheduling Category",
                "HKLM",
                MmcssGamesKey,
                "Scheduling Category",
                prevSched,
                "String",
                "High",
                "SAFE");
            var bkTx2 = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureRegistryTweak(
                profileName,
                "MMCSS Games SFIO Priority",
                "HKLM",
                MmcssGamesKey,
                "SFIO Priority",
                prevSfio,
                "String",
                "High",
                "SAFE");
            if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx1, out string bkErr1))
            {
                return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = bkErr1 };
            }
            if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx2, out string bkErr2))
            {
                return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = bkErr2 };
            }

            using var writeKey = hklm64.CreateSubKey(MmcssGamesKey, true);
            if (writeKey == null)
            {
                return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = "Unable to open MMCSS Games registry key." };
            }

            // Microsoft MMCSS Documented Behavior:
            // 1. GPU Priority is not currently used by Windows MMCSS. We set 8 as standard task default without claiming GPU scheduling improvements.
            // 2. For Scheduling Category = High, thread Priority is always treated as 2 by the NT scheduler.
            // 3. SFIO Priority = High boosts scheduled file I/O thread priority for streaming assets.
            writeKey.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
            writeKey.SetValue("Priority", 2, RegistryValueKind.DWord);
            writeKey.SetValue("Scheduling Category", "High", RegistryValueKind.String);
            writeKey.SetValue("SFIO Priority", "High", RegistryValueKind.String);

            if (GetCurrentValueDisplay(entry).Contains("Scheduling=High, SFIO=High"))
            {
                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = "GPUPerformance",
                    DisplayName = "Configured MMCSS Games Multimedia Scheduling (High Category / SFIO High) — Verified"
                };
            }

            return new OptimizationResult { Status = ResultStatus.Failed, ItemId = "GPUPerformance", Message = "Registry readback verification failed." };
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
