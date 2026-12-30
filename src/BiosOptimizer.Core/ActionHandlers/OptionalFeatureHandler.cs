using System.Diagnostics;
using System.Management;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;

namespace BiosOptimizer.Core.ActionHandlers;

/// <summary>
/// Manages genuine Windows Optional Features (Enable/Disable via DISM & Win32_OptionalFeature state probe),
/// with Windows edition gating, elevation enforcement, backup capture, and post-apply readback verification.
/// </summary>
public class OptionalFeatureHandler : IActionHandler
{
    public string ActionName => "OptionalFeature";

    /// <summary>
    /// Optional test hook returning simulated feature state: ("Enabled", "Disabled", "DisablePending", "EnablePending", or null if absent/unsupported).
    /// </summary>
    public static Func<string, string?>? QueryFeatureHook { get; set; }
    public static Func<string, string, (bool Success, bool RebootRequired, string Message)>? ApplyFeatureHook { get; set; }

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        string featureName = (entry.Target ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(featureName))
            return TargetState.NotApplicable;

        if (!BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated())
            return TargetState.RequiresAdmin;

        if (featureName.Equals("Containers-DisposableClientVM", StringComparison.OrdinalIgnoreCase) && !IsSandboxCapableEdition())
            return TargetState.Unsupported;

        string? state = QueryFeatureState(featureName);
        if (string.IsNullOrWhiteSpace(state))
            return TargetState.NotAvailable;

        string desired = (entry.Value?.ToString() ?? "Disabled").Trim();
        bool wantDisabled = desired.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                            desired.Equals("Disable", StringComparison.OrdinalIgnoreCase);
        if (wantDisabled && state.Equals("Absent", StringComparison.OrdinalIgnoreCase))
            return TargetState.NotAvailable;

        if (state.Contains("Pending", StringComparison.OrdinalIgnoreCase))
            return TargetState.PendingReboot;

        return TargetState.Ready;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        string featureName = (entry.Target ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(featureName))
            return "Unknown";

        if (featureName.Equals("Containers-DisposableClientVM", StringComparison.OrdinalIgnoreCase) && !IsSandboxCapableEdition())
            return "Unsupported Edition";

        return QueryFeatureState(featureName) ?? "Not Available";
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        string featureName = (entry.Target ?? string.Empty).Trim();
        string desired = (entry.Value?.ToString() ?? "Disabled").Trim();
        bool wantDisabled = desired.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ||
                            desired.Equals("Disable", StringComparison.OrdinalIgnoreCase);
        bool wantEnabled = desired.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ||
                           desired.Equals("Enable", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(featureName) || (!wantDisabled && !wantEnabled))
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Failed,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                Message = $"Invalid OptionalFeature configuration for '{featureName}' -> '{desired}'."
            };
        }

        if (ApplyFeatureHook == null && !BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated())
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Blocked,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                Message = $"Administrator elevation is required to modify Windows Optional Feature '{featureName}'."
            };
        }

        if (featureName.Equals("Containers-DisposableClientVM", StringComparison.OrdinalIgnoreCase) && !IsSandboxCapableEdition())
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Unsupported,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                Message = "Windows Sandbox requires Windows Pro, Enterprise, or Education."
            };
        }

        string? beforeState = QueryFeatureState(featureName);
        if (string.IsNullOrWhiteSpace(beforeState) ||
            (wantDisabled && beforeState.Equals("Absent", StringComparison.OrdinalIgnoreCase)))
        {
            return new OptimizationResult
            {
                Status = ResultStatus.NotApplicable,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                Message = $"Windows Optional Feature '{featureName}' is not present or absent on this build."
            };
        }

        string normalizedTarget = wantDisabled ? "Disabled" : "Enabled";
        if (beforeState.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return new OptimizationResult
            {
                Status = ResultStatus.AlreadyOptimized,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                TechnicalDetails = $"Before={beforeState}; Target={normalizedTarget}",
                Message = $"Optional feature '{featureName}' is already {normalizedTarget}."
            };
        }

        var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureGenericTweak(
            string.IsNullOrWhiteSpace(entry.SourceProfile) ? "Debloat" : entry.SourceProfile,
            entry.Id,
            entry.DisplayName,
            "Features",
            "OptionalFeature",
            beforeState,
            normalizedTarget,
            "DISM /Enable-Feature or /Disable-Feature",
            false,
            entry.Risk ?? "Low");
        if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
        {
            return new OptimizationResult
            {
                Status = ResultStatus.Failed,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                Message = bkErr
            };
        }

        bool execOk;
        bool rebootRequired;
        string execMessage;

        if (ApplyFeatureHook != null)
        {
            (execOk, rebootRequired, execMessage) = ApplyFeatureHook(featureName, normalizedTarget);
        }
        else
        {
            (execOk, rebootRequired, execMessage) = ExecuteDismFeature(featureName, wantEnabled);
        }

        if (!execOk)
        {
            bool blocked = execMessage.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
                           execMessage.Contains("elevation required", StringComparison.OrdinalIgnoreCase) ||
                           execMessage.Contains("exited with code 5:", StringComparison.OrdinalIgnoreCase) ||
                           execMessage.Contains("exited with code 740:", StringComparison.OrdinalIgnoreCase);
            return new OptimizationResult
            {
                Status = blocked ? ResultStatus.Blocked : ResultStatus.Failed,
                ItemId = entry.Id,
                DisplayName = entry.DisplayName,
                ActionName = ActionName,
                Category = entry.Category,
                TechnicalDetails = $"Before={beforeState}; Target={normalizedTarget}",
                Message = execMessage
            };
        }

        string afterState = QueryFeatureState(featureName) ?? (rebootRequired ? $"{normalizedTarget} (Reboot Pending)" : normalizedTarget);
        bool verified = afterState.StartsWith(normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                        (rebootRequired && afterState.Contains("Pending", StringComparison.OrdinalIgnoreCase));

        return new OptimizationResult
        {
            Status = verified ? (rebootRequired ? ResultStatus.RequiresReboot : ResultStatus.Success) : ResultStatus.Failed,
            ItemId = entry.Id,
            DisplayName = entry.DisplayName,
            ActionName = ActionName,
            Category = entry.Category,
            TechnicalDetails = $"Before={beforeState}; After={afterState}; Target={normalizedTarget}",
            RequiresReboot = rebootRequired,
            Message = verified
                ? $"Optional feature '{featureName}' set to {afterState}{(rebootRequired ? " (restart required)" : string.Empty)}."
                : $"Post-execution readback mismatch for '{featureName}': observed '{afterState}'."
        };
    }

    private static (bool Success, bool RebootRequired, string Message) ExecuteDismFeature(string featureName, bool enable)
    {
        try
        {
            string args = enable
                ? $"/Online /English /Enable-Feature /FeatureName:{featureName} /All /NoRestart"
                : $"/Online /English /Disable-Feature /FeatureName:{featureName} /NoRestart";

            string dismPath = Path.Combine(Environment.SystemDirectory, "dism.exe");
            if (!File.Exists(dismPath)) dismPath = "dism.exe";

            using var proc = Process.Start(new ProcessStartInfo(dismPath, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (proc == null)
                return (false, false, "Failed to start DISM process.");

            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(120000))
            {
                try { proc.Kill(true); } catch { }
                return (false, false, "DISM timed out after 120 seconds.");
            }

            if (proc.ExitCode == 0)
                return (true, false, "DISM completed successfully.");
            if (proc.ExitCode == 3010)
                return (true, true, "DISM succeeded; restart required to finalize change.");

            string errDetail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (proc.ExitCode is 5 or 740)
                return (false, false, $"Access denied / elevation required (DISM exited with code {proc.ExitCode}): {errDetail.Trim()}");
            return (false, false, $"DISM exited with code {proc.ExitCode}: {errDetail.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, false, $"DISM execution exception: {ex.Message}");
        }
    }

    private static string? QueryFeatureState(string featureName)
    {
        if (QueryFeatureHook != null)
            return QueryFeatureHook(featureName);

        try
        {
            string escaped = featureName.Replace("'", "''");
            using var searcher = new ManagementObjectSearcher(
                "root\\CIMV2",
                $"SELECT Name, InstallState FROM Win32_OptionalFeature WHERE Name = '{escaped}'");
            foreach (ManagementObject obj in searcher.Get())
            {
                uint stateCode = Convert.ToUInt32(obj["InstallState"] ?? 4);
                return stateCode switch
                {
                    1 => "Enabled",
                    2 => "Disabled",
                    3 => "Absent",
                    4 => null,
                    _ => null
                };
            }
        }
        catch { }

        return null;
    }

    private static bool IsSandboxCapableEdition()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false);
            string edition = key?.GetValue("EditionID")?.ToString() ?? string.Empty;
            if (edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase))
                return false;
            return !string.IsNullOrEmpty(edition);
        }
        catch
        {
            return false;
        }
    }
}
