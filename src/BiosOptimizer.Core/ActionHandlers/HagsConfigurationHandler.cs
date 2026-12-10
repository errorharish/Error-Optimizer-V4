using Microsoft.Win32;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

public class HagsConfigurationHandler : IActionHandler
{
    public string ActionName => "SetHags";

    private const string TargetKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string ValueName = "HwSchMode";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (!context.HardwareProfile.HagsSupported) return TargetState.NotApplicable;

        // Hardware guardrail (parity with MaximumPerformancePlanner): enabling HAGS (2) on <6GB VRAM causes VRAM oversubscription & stalls.
        long vramBytes = Math.Max(context.VramBytes, context.HardwareProfile.VRAM);
        bool isEnabling = !string.Equals(entry?.Value?.ToString(), "1", StringComparison.OrdinalIgnoreCase);
        if (isEnabling && vramBytes > 0 && vramBytes < 6L * 1024 * 1024 * 1024)
            return TargetState.NotApplicable;

        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
            "HKLM", TargetKey, ValueName, RegistryValueKind.DWord, allowCreateSubKey: false);
        if (!probe.KeyExists) return TargetState.NotApplicable;
        if (probe.RequiresAdmin) return TargetState.RequiresAdmin;
        if (probe.PermissionDeniedByAcl || !probe.CanWrite) return TargetState.Protected;
        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var targetValue = entry.Value?.ToString();
        if (!int.TryParse(targetValue, out var val))
        {
            return new OptimizationResult { Status = ResultStatus.Failed, Message = "Invalid value" };
        }

        var expectedStr = val == 2 ? "Enabled" : "Disabled";
        var currentValue = GetCurrentValueDisplay(entry);
        if (currentValue == expectedStr)
        {
            return new OptimizationResult
            {
                Status = ResultStatus.AlreadyOptimized,
                ItemId = ValueName,
                DisplayName = $"HAGS already {expectedStr}"
            };
        }

        // Capture before state into Universal Backup Manager and verify SHA-256 integrity before mutating
        try
        {
            using var readKey = Registry.LocalMachine.OpenSubKey(TargetKey, false);
            var oldRaw = readKey?.GetValue(ValueName);
            string oldState = oldRaw != null
                ? (oldRaw.ToString() == "2" ? "Enabled (2)" : $"Disabled ({oldRaw})")
                : "VALUE DID NOT EXIST";

            var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureRegistryTweak(
                entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
                $"HAGS (Hardware Accelerated GPU Scheduling) \u2192 {expectedStr}",
                "HKLM",
                TargetKey,
                ValueName,
                oldState,
                "DWord",
                val,
                "SAFE"
            );
            if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
            {
                return new OptimizationResult { Status = ResultStatus.Failed, ItemId = ValueName, DisplayName = entry.DisplayName, Message = bkErr };
            }
        }
        catch (Exception ex)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, ItemId = ValueName, DisplayName = entry.DisplayName, Message = $"Pre-optimization backup failed: {ex.Message}" };
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TargetKey, true);
            if (key != null)
            {
                key.SetValue(ValueName, val, RegistryValueKind.DWord);
                
                var newValue = GetCurrentValueDisplay(entry);
                if (newValue == expectedStr)
                {
                    return new OptimizationResult
                    {
                        Status = ResultStatus.RequiresReboot, // HAGS always requires reboot
                        ItemId = ValueName,
                        DisplayName = $"Set HAGS to {expectedStr}",
                        
                        RequiresReboot = true
                    };
                }
            }
        }
        catch (Exception ex)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, Message = ex.Message };
        }

        return new OptimizationResult { Status = ResultStatus.Failed, Message = "Could not open or verify key" };
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TargetKey);
            if (key != null)
            {
                var val = key.GetValue(ValueName);
                if (val != null) return val.ToString() == "2" ? "Enabled" : "Disabled";
            }
        }
        catch { }
        return "Unknown";
    }
}
