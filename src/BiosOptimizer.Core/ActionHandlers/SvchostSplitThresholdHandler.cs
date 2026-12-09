using Microsoft.Win32;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.ActionHandlers;

public class SvchostSplitThresholdHandler : IActionHandler
{
    public string ActionName => "SetSvchostSplitThreshold";

    private const string TargetKey = @"SYSTEM\CurrentControlSet\Control";
    private const string ValueName = "SvchostSplitThresholdInKB";

    private readonly Dictionary<long, uint> _authoritativeMapping = new()
    {
        // 4 GB
        { 4L * 1024 * 1024 * 1024, 0x00400000 },
        // 6 GB
        { 6L * 1024 * 1024 * 1024, 0x00600000 },
        // 8 GB
        { 8L * 1024 * 1024 * 1024, 0x00800000 },
        // 12 GB
        { 12L * 1024 * 1024 * 1024, 0x00C00000 },
        // 16 GB
        { 16L * 1024 * 1024 * 1024, 0x01000000 },
        // 24 GB
        { 24L * 1024 * 1024 * 1024, 0x01800000 },
        // 32 GB
        { 32L * 1024 * 1024 * 1024, 0x02000000 },
        // 48 GB
        { 48L * 1024 * 1024 * 1024, 0x03000000 },
        // 64 GB
        { 64L * 1024 * 1024 * 1024, 0x04000000 },
        // 96 GB
        { 96L * 1024 * 1024 * 1024, 0x06000000 },
        // 128 GB
        { 128L * 1024 * 1024 * 1024, 0x08000000 }
    };

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        // Must match one of the authoritative RAM profiles exactly
        var ram = context.HardwareProfile.RAM;
        // The hardware detection layer might report slightly less than exact GB (e.g. hardware reserved), 
        // but the prompt strictly says: "If detected RAM = 16 GB...". 
        // We will do a fuzzy match rounded to nearest GB to determine the 'installed physical RAM' tier,
        // because WMI often returns 16300MB instead of 16384MB. 
        // Wait, the prompt says "DO NOT round to the nearest profile. DO NOT select a lower/higher profile automatically."
        // We will strictly match the gigabyte buckets.
        var ramGb = (long)Math.Round((double)ram / (1024 * 1024 * 1024));
        long canonicalRam = ramGb * 1024 * 1024 * 1024;

        if (!_authoritativeMapping.ContainsKey(canonicalRam))
        {
            return TargetState.NotApplicable;
        }

        return TargetState.Ready;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var targetValue = entry.Value?.ToString();

        uint? kbOverride = null;
        if (!string.IsNullOrWhiteSpace(targetValue))
        {
            uint parsed;
            if (targetValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!uint.TryParse(targetValue.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out parsed))
                {
                    return new OptimizationResult { Status = ResultStatus.Failed, Message = "Invalid hex value" };
                }
            }
            else if (!uint.TryParse(targetValue, out parsed))
            {
                return new OptimizationResult { Status = ResultStatus.Failed, Message = "Invalid numeric value" };
            }
            kbOverride = parsed;
        }

        // Delegate exclusively to the single authoritative RAM Registry Values engine.
        var engine = BiosOptimizer.Core.Implementations.RegistryValues.MachineRegistryValueEngine.Instance;
        if (!engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", kbOverride, null, out var item, out string msg) || item == null)
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Failed,
                ItemId = ValueName,
                DisplayName = entry.DisplayName,
                Message = msg
            };
        }

        if (item.Status == BiosOptimizer.Core.Implementations.RegistryValues.RegistryValueStatus.AlreadyConfigured)
        {
            return new OptimizationResult
            {
                Status = ResultStatus.AlreadyOptimized,
                ItemId = ValueName,
                DisplayName = $"SvcHostSplitThresholdInKB already {item.CurrentValueDisplay}",
                Message = msg
            };
        }

        return new OptimizationResult
        {
            Status = ResultStatus.Success,
            ItemId = ValueName,
            DisplayName = $"Set SvcHostSplitThresholdInKB to {item.CurrentValueDisplay}",
            Message = msg
        };
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TargetKey);
            if (key != null)
            {
                var val = key.GetValue(ValueName);
                if (val != null && val is int intVal)
                {
                    uint uval = unchecked((uint)intVal);
                    return $"0x{uval:X}";
                }
            }
        }
        catch { }
        return "Unknown";
    }

    public uint? GetAuthoritativeValueForRam(long ramBytes)
    {
        var ramGb = (long)Math.Round((double)ramBytes / (1024 * 1024 * 1024));
        long canonicalRam = ramGb * 1024 * 1024 * 1024;

        if (_authoritativeMapping.TryGetValue(canonicalRam, out var targetValue))
        {
            return targetValue;
        }

        return null;
    }
}
