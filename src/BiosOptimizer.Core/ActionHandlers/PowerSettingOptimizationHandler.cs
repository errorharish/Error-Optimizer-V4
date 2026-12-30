#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.ActionHandlers;

/// <summary>
/// Hardware-aware, AC-safe handler for reversible Windows power setting AC index adjustments
/// (e.g., PCIe Link State ASPM, AHCI Link Power Management, Modern Standby Network Connectivity).
/// DC battery indexes are preserved untouched, and all mutations capture PowerCfgAcValueRestore backups.
/// </summary>
public sealed class PowerSettingOptimizationHandler : IActionHandler
{
    public string ActionName => "SetPowerSetting";

    private const string ModernStandbyNetSettingGuid = "f15576e8-98b7-4186-b944-eafa664402d9";
    private const string PcieAspmSettingGuid = "ee12f906-d277-404b-b6da-e5fa1a576df5";

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (entry == null || !TryParseTarget(entry.Target, out string subgroup, out string setting))
            return TargetState.NotApplicable;

        if (!TryParseDesiredIndex(entry.Value, out _))
            return TargetState.NotApplicable;

        bool acOnly = entry.Conditions?.Any(c => c.Type.Equals("IsOnAc", StringComparison.OrdinalIgnoreCase)) == true;
        if (acOnly && context != null && context.IsLaptop && context.HasBattery && context.MachineProfile?.IsOnBattery == true)
            return TargetState.NotApplicable;

        if (setting.Equals(PcieAspmSettingGuid, StringComparison.OrdinalIgnoreCase) &&
            context != null && context.IsLaptop && HardwareAnalyzer.IsModernStandbyPlatform())
        {
            return TargetState.NotApplicable;
        }

        if (setting.Equals(ModernStandbyNetSettingGuid, StringComparison.OrdinalIgnoreCase) &&
            !HardwareAnalyzer.IsModernStandbyPlatform())
        {
            return TargetState.NotApplicable;
        }

        var (ac, _) = QueryCurrentIndexes(subgroup, setting);
        if (!ac.HasValue)
            return TargetState.NotApplicable;

        if (!UniversalDeviceEligibilityProbe.Current.IsElevated())
            return TargetState.RequiresAdmin;

        return TargetState.Ready;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        if (entry == null || !TryParseTarget(entry.Target, out string subgroup, out string setting))
            return "Unknown";

        var (ac, _) = QueryCurrentIndexes(subgroup, setting);
        return ac.HasValue ? ac.Value.ToString(CultureInfo.InvariantCulture) : "Unsupported";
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

        if (!TryParseTarget(entry.Target, out string subgroup, out string setting) ||
            !TryParseDesiredIndex(entry.Value, out uint desiredAc))
        {
            result.Status = ResultStatus.Skipped;
            result.Message = $"Invalid SetPowerSetting target/value '{entry.Target}'.";
            return result;
        }

        if (setting.Equals(PcieAspmSettingGuid, StringComparison.OrdinalIgnoreCase) &&
            HardwareDetectionService.Instance.GetSnapshot().IsLaptop &&
            HardwareAnalyzer.IsModernStandbyPlatform())
        {
            result.Status = ResultStatus.Skipped;
            result.Message = "PCIe ASPM AC-Off skipped on Modern Standby (S0ix) laptops to preserve PCIe L1/L1.2 connected-sleep power states.";
            return result;
        }

        if (setting.Equals(ModernStandbyNetSettingGuid, StringComparison.OrdinalIgnoreCase) &&
            !HardwareAnalyzer.IsModernStandbyPlatform())
        {
            result.Status = ResultStatus.Skipped;
            result.Message = "ACPI Modern Standby (S0ix) is not supported on this platform.";
            return result;
        }

        string canTarget = GlobalOptimizationRegistry.NormalizeTarget(ActionName, $"{subgroup}|{setting}");
        using var powerLock = TargetExecutionCoordinator.Instance.TryAcquirePowerMutationLock(canTarget, TimeSpan.FromSeconds(5));
        if (powerLock == null)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"Concurrent power-scheme mutation in progress for '{subgroup}|{setting}'; retry after active operation completes.";
            return result;
        }

        var (acBefore, dcBefore) = QueryCurrentIndexes(subgroup, setting);
        if (!acBefore.HasValue)
        {
            result.Status = ResultStatus.Skipped;
            result.Message = $"Power setting '{subgroup}|{setting}' is not exposed on the active Windows power scheme.";
            return result;
        }

        if (acBefore.Value == desiredAc)
        {
            result.Status = ResultStatus.AlreadyOptimized;
            result.Message = $"Power setting AC index is already configured to {desiredAc}.";
            return result;
        }

        string profileName = string.IsNullOrWhiteSpace(entry.SourceProfile) ? "Manual" : entry.SourceProfile;
        var bkTx = BackupManager.Instance.CaptureTargetedGenericTweak(
            profileName: profileName,
            optimizationId: entry.Id,
            name: string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Id : entry.DisplayName,
            category: string.IsNullOrWhiteSpace(entry.Category) ? "Power" : entry.Category,
            operationType: "PowerSettingAcIndex",
            beforeState: $"AC={acBefore.Value},DC={dcBefore ?? 1}",
            afterState: $"AC={desiredAc},DC=Preserved",
            rollbackMethod: "PowerCfgAcValueRestore",
            canRollback: true,
            riskLevel: string.IsNullOrWhiteSpace(entry.Risk) ? "SAFE" : entry.Risk.ToUpperInvariant(),
            parentBatchId: null,
            targetKey: $"SCHEME_CURRENT|{subgroup}|{setting}",
            valueName: acBefore.Value.ToString(CultureInfo.InvariantCulture));

        if (!BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
        {
            result.Status = ResultStatus.Failed;
            result.Message = bkErr;
            return result;
        }

        var (setCode, setOut, setErr) = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT {subgroup} {setting} {desiredAc}");
        if (setCode != 0)
        {
            result.Status = ResultStatus.Failed;
            result.Message = $"powercfg /setacvalueindex failed (0x{setCode:X8}): {(string.IsNullOrWhiteSpace(setErr) ? setOut : setErr)}".Trim();
            return result;
        }

        var (actCode, actOut, actErr) = RunPowerCfg("/setactive SCHEME_CURRENT");
        if (actCode != 0)
        {
            _ = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT {subgroup} {setting} {acBefore.Value}");
            result.Status = ResultStatus.Failed;
            result.Message = $"powercfg /setactive failed (0x{actCode:X8}): {(string.IsNullOrWhiteSpace(actErr) ? actOut : actErr)}".Trim();
            return result;
        }

        var (acAfter, _) = QueryCurrentIndexes(subgroup, setting);
        if (acAfter.HasValue && acAfter.Value == desiredAc)
        {
            result.Status = ResultStatus.Success;
            result.Message = $"Configured {entry.DisplayName} AC index to {desiredAc} (DC={dcBefore?.ToString(CultureInfo.InvariantCulture) ?? "preserved"}) — Readback verified.";
            return result;
        }

        _ = RunPowerCfg($"/setacvalueindex SCHEME_CURRENT {subgroup} {setting} {acBefore.Value}");
        _ = RunPowerCfg("/setactive SCHEME_CURRENT");
        result.Status = ResultStatus.Reverted;
        result.Message = $"Readback verification mismatch (expected AC={desiredAc}, observed {acAfter?.ToString(CultureInfo.InvariantCulture) ?? "Unknown"}); reverted to {acBefore.Value}.";
        return result;
    }

    internal static bool TryParseTarget(string? target, out string subgroupGuid, out string settingGuid)
    {
        subgroupGuid = string.Empty;
        settingGuid = string.Empty;
        if (string.IsNullOrWhiteSpace(target)) return false;

        var parts = target.Split(new[] { '|', '\\', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        if (!Guid.TryParse(parts[0], out var sg) || !Guid.TryParse(parts[1], out var st))
            return false;

        subgroupGuid = sg.ToString("D");
        settingGuid = st.ToString("D");
        return true;
    }

    private static bool TryParseDesiredIndex(object? raw, out uint value)
    {
        value = 0;
        if (raw == null) return false;
        if (raw is uint u) { value = u; return true; }
        if (raw is int i && i >= 0) { value = (uint)i; return true; }
        if (raw is long l && l >= 0 && l <= uint.MaxValue) { value = (uint)l; return true; }
        return uint.TryParse(raw.ToString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    internal static (uint? AcIndex, uint? DcIndex) QueryCurrentIndexes(string subgroupGuid, string settingGuid)
    {
        var (code, output, _) = RunPowerCfg($"/q SCHEME_CURRENT {subgroupGuid} {settingGuid}");
        if (code != 0 || string.IsNullOrWhiteSpace(output))
            return (null, null);

        uint? ac = null;
        uint? dc = null;
        var mAc = Regex.Match(output, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
        if (mAc.Success && uint.TryParse(mAc.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint acParsed))
            ac = acParsed;

        var mDc = Regex.Match(output, @"Current DC Power Setting Index:\s*0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
        if (mDc.Success && uint.TryParse(mDc.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint dcParsed))
            dc = dcParsed;

        if (!ac.HasValue)
        {
            var allHex = Regex.Matches(output, @":\s*0x([0-9a-fA-F]{8})");
            if (allHex.Count >= 2 &&
                uint.TryParse(allHex[^2].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint locAc) &&
                uint.TryParse(allHex[^1].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint locDc))
            {
                ac = locAc;
                dc = locDc;
            }
            else if (allHex.Count == 1 &&
                     uint.TryParse(allHex[0].Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint onlyAc))
            {
                ac = onlyAc;
            }
        }

        return (ac, dc);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p == null) return (-1, string.Empty, "Failed to launch powercfg.exe");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(4000))
            {
                try { p.Kill(true); } catch { }
                return (-1, string.Empty, "powercfg.exe timed out");
            }
            System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { outTask, errTask }, 1000);
            return (p.ExitCode, outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty,
                errTask.IsCompletedSuccessfully ? errTask.Result.Trim() : string.Empty);
        }
        catch (Exception ex)
        {
            return (ex.HResult != 0 ? ex.HResult : -1, string.Empty, ex.Message);
        }
    }
}
