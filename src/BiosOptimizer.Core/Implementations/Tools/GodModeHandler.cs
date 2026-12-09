using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.Implementations.Tools;

public class GodModeHandler : IActionHandler
{
    public string ActionName => "GodModeUtility";
    private readonly string _godModeFolderName = "GodMode.{ED7BA470-8E54-465E-825C-99712043E01C}";

    private static string? ResolveDesktopPath()
    {
        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
        if (probe.IsRunningAsSystem())
        {
            string? sid = probe.ResolveActiveUserSid(out _);
            if (string.IsNullOrWhiteSpace(sid)) return null;
            try
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
                using var prof = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", false);
                string? userProfile = prof?.GetValue("ProfileImagePath")?.ToString();
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    userProfile = Environment.ExpandEnvironmentVariables(userProfile);
                    string candidate = Path.Combine(userProfile, "Desktop");
                    if (Directory.Exists(candidate)) return candidate;
                }
            }
            catch { }
            return null;
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
    }

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        string? desktop = ResolveDesktopPath();
        return !string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop)
            ? TargetState.Ready
            : TargetState.NotAvailable;
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        try
        {
            string? desktop = ResolveDesktopPath();
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            {
                return new OptimizationResult { Status = ResultStatus.NotAvailable, Message = "Interactive user Desktop path unavailable." };
            }
            var fullPath = Path.Combine(desktop, _godModeFolderName);
            if (!Directory.Exists(fullPath))
            {
                Directory.CreateDirectory(fullPath);
                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = "GodMode",
                    DisplayName = "Created God Mode Shortcut on Desktop"
                };
            }
            return new OptimizationResult
            {
                Status = ResultStatus.AlreadyOptimized,
                ItemId = "GodMode",
                DisplayName = "God Mode already exists"
            };
        }
        catch (Exception ex)
        {
            return new OptimizationResult { Status = ResultStatus.Failed, Message = ex.Message };
        }
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        string? desktop = ResolveDesktopPath();
        if (string.IsNullOrWhiteSpace(desktop)) return "Unavailable";
        var fullPath = Path.Combine(desktop, _godModeFolderName);
        return Directory.Exists(fullPath) ? "Exists" : "Not Present";
    }
}

