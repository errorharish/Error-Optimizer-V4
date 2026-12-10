using System.Diagnostics;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

public class CpuAffinityHandler : IActionHandler
{
    public string ActionName => "SetCpuAffinity";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        // Block aggressive affinity if the machine has fewer than 4 physical cores
        if (context.PhysicalCoreCount > 0 && context.PhysicalCoreCount < 4)
        {
            return TargetState.NotApplicable;
        }

        if (string.IsNullOrWhiteSpace(entry.Target))
        {
            return TargetState.NotApplicable;
        }

        if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsProcessProtected(entry.Target) ||
            BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance
                .EvaluateProcessIdentity(entry.Target, null, null, false).IsProtected)
        {
            return TargetState.Protected;
        }

        var processes = Process.GetProcessesByName(entry.Target);
        if (processes.Length == 0)
        {
            return TargetState.NotAvailable;
        }
        
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var processName = entry.Target;
        if (BiosOptimizer.Core.V4.Safety.HardProtectRegistry.IsProcessProtected(processName) ||
            BiosOptimizer.Core.V4.Safety.ProtectedApplicationPolicy.Instance
                .EvaluateProcessIdentity(processName, null, null, false).IsProtected)
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Protected,
                ItemId = processName,
                DisplayName = entry.DisplayName,
                Message = $"Process '{processName}' is protected from manual CPU affinity pinning."
            };
        }

        var processes = Process.GetProcessesByName(processName);
        if (processes.Length == 0)
        {
            return new OptimizationResult 
            { 
                Status = ResultStatus.NotAvailable, 
                ItemId = processName,
                DisplayName = entry.DisplayName,
                Message = $"Target process '{processName}' is not currently running." 
            };
        }

        if (entry.Value == null || !long.TryParse(entry.Value.ToString(), out var targetMask) || targetMask <= 0)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, Message = "Invalid mask" };
        }

        var currentMaskStr = GetCurrentValueDisplay(entry);
        if (currentMaskStr == targetMask.ToString())
        {
            return new OptimizationResult { Status = ResultStatus.AlreadyOptimized, Message = "CPU Affinity already set" };
        }

        bool success = false;
        foreach (var p in processes)
        {
            try
            {
                long prevMask = (long)p.ProcessorAffinity;
                var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureTargetedGenericTweak(
                    entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
                    entry.Id is { Length: > 0 } id ? id : $"cpu.affinity.{processName}",
                    $"CPU Affinity ({processName} PID {p.Id})",
                    "CPU",
                    "ProcessAffinity",
                    prevMask.ToString(),
                    targetMask.ToString(),
                    "ProcessAffinityRestore",
                    canRollback: true,
                    riskLevel: "LOW",
                    targetKey: $"PID:{p.Id}:{processName}",
                    valueName: "ProcessorAffinity");
                if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out _))
                    continue;

                p.ProcessorAffinity = (IntPtr)targetMask;
                success = true;
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }

        if (success)
        {
            var newMaskStr = GetCurrentValueDisplay(entry);
            if (newMaskStr == targetMask.ToString())
            {
                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = processName,
                    DisplayName = $"Set {processName} CPU Affinity to {targetMask}"
                };
            }
        }

        return new OptimizationResult { Status = ResultStatus.Failed, ItemId = processName, Message = "Failed to set affinity" };
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        var processes = Process.GetProcessesByName(entry.Target);
        if (processes.Length > 0)
        {
            try { return ((long)processes[0].ProcessorAffinity).ToString(); } catch { }
        }
        return "Not Running";
    }
}
