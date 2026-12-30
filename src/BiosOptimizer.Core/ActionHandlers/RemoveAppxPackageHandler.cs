using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BiosOptimizer.Core.ActionHandlers;

public class RemoveAppxPackageHandler : IActionHandler
{
    private readonly IPackageManager _packageManager;
    private readonly ISafetyPolicy _safetyPolicy;
    private readonly IVerificationEngine _verificationEngine;

    public string ActionName => "RemoveAppxPackage";

    public RemoveAppxPackageHandler(
        IPackageManager packageManager,
        ISafetyPolicy safetyPolicy,
        IVerificationEngine verificationEngine)
    {
        _packageManager = packageManager;
        _safetyPolicy = safetyPolicy;
        _verificationEngine = verificationEngine;
    }

    internal static Action<string, string, string, object?, RegistryValueKind>? GameDvrWriteHookForTests { get; set; }
    internal static Func<string, string, string, (bool Handled, object? Value)>? GameDvrReadHookForTests { get; set; }

    private static string? GetActiveUserSid()
    {
        var info = BiosOptimizer.Core.Services.InteractiveUserResolver.ResolveActiveUser();
        return info.IsAvailable ? info.UserSid : null;
    }

    internal static bool IsGameDvrDisabled()
    {
        try
        {
            if (GameDvrReadHookForTests != null)
            {
                var pol = GameDvrReadHookForTests("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR");
                if (pol.Handled && pol.Value is int polHookVal && polHookVal != 0)
                    return false;

                var cfg = GameDvrReadHookForTests("HKCU", @"System\GameConfigStore", "GameDVR_Enabled");
                var gvr = GameDvrReadHookForTests("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
                if (cfg.Handled || gvr.Handled)
                {
                    bool cfgOk = !cfg.Handled || cfg.Value == null || Convert.ToInt32(cfg.Value) == 0;
                    bool gvrOk = !gvr.Handled || gvr.Value == null || Convert.ToInt32(gvr.Value) == 0;
                    return cfgOk && gvrOk;
                }
            }

            // 1. Check machine-level policy if present
            using (var polKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR"))
            {
                if (polKey?.GetValue("AllowGameDVR") is int polVal && polVal != 0)
                {
                    return false;
                }
            }

            int? dvrEnabled = null;
            int? appCapture = null;

            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            string? activeSid = GetActiveUserSid();
            if (!string.IsNullOrEmpty(activeSid))
            {
                using var userHive = Registry.Users.OpenSubKey(activeSid, false);
                if (userHive != null)
                {
                    using var cfgKey = userHive.OpenSubKey(@"System\GameConfigStore");
                    if (cfgKey?.GetValue("GameDVR_Enabled") is int v1) dvrEnabled = v1;

                    using var gvrKey = userHive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                    if (gvrKey?.GetValue("AppCaptureEnabled") is int v2) appCapture = v2;
                }
            }
            else if (!probe.IsRunningAsSystem())
            {
                using var cfgKey = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore");
                if (cfgKey?.GetValue("GameDVR_Enabled") is int v1) dvrEnabled = v1;

                using var gvrKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                if (gvrKey?.GetValue("AppCaptureEnabled") is int v2) appCapture = v2;
            }
            else
            {
                // Session 0 without an active interactive user SID: only trust explicit HKLM AllowGameDVR == 0 policy
                using var polKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR");
                return polKey?.GetValue("AllowGameDVR") is int pVal && pVal == 0;
            }

            return (dvrEnabled == null || dvrEnabled == 0) && (appCapture == null || appCapture == 0);
        }
        catch
        {
            return false;
        }
    }

    internal sealed record GameDvrBackupSnapshot(object? GameDvrEnabledPrev, object? AppCaptureEnabledPrev, object? AllowGameDvrPrev);

    internal static bool DisableGameDvrRegistry(out string error, bool acquireCoordinatorLock = true)
    {
        var (ok, _, err) = DisableGameDvrRegistryWithBackup(acquireCoordinatorLock);
        error = err;
        return ok;
    }

    internal static (bool Success, object? PreviousState, string Error) DisableGameDvrRegistryWithBackup(bool acquireCoordinatorLock = true)
    {
        string error = string.Empty;
        string lockTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
            "SetRegistryValue", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR\AllowGameDVR");
        using var targetLease = acquireCoordinatorLock
            ? BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(lockTarget, TimeSpan.FromSeconds(5))
            : null;
        if (acquireCoordinatorLock && targetLease == null)
        {
            error = $"Execution lock timeout while acquiring authoritative target '{lockTarget}'.";
            return (false, null, error);
        }

        try
        {
            object? prevDvrEnabled = null;
            object? prevAppCapture = null;
            object? prevAllowDvr = null;

            if (GameDvrWriteHookForTests != null)
            {
                if (GameDvrReadHookForTests != null)
                {
                    var d1 = GameDvrReadHookForTests("HKCU", @"System\GameConfigStore", "GameDVR_Enabled");
                    if (d1.Handled) prevDvrEnabled = d1.Value;
                    var d2 = GameDvrReadHookForTests("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
                    if (d2.Handled) prevAppCapture = d2.Value;
                    var d3 = GameDvrReadHookForTests("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR");
                    if (d3.Handled) prevAllowDvr = d3.Value;
                }

                GameDvrWriteHookForTests("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0, RegistryValueKind.DWord);
                GameDvrWriteHookForTests("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, RegistryValueKind.DWord);
                GameDvrWriteHookForTests("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, RegistryValueKind.DWord);
                return (true, new GameDvrBackupSnapshot(prevDvrEnabled, prevAppCapture, prevAllowDvr), string.Empty);
            }

            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            string? activeSid = GetActiveUserSid();
            if (!string.IsNullOrEmpty(activeSid))
            {
                using var userHive = Registry.Users.OpenSubKey(activeSid, true);
                if (userHive == null)
                {
                    error = $"Cannot open writable user registry hive (HKEY_USERS\\{activeSid}).";
                    return (false, null, error);
                }
                using var cfgKey = userHive.CreateSubKey(@"System\GameConfigStore", true);
                prevDvrEnabled = cfgKey?.GetValue("GameDVR_Enabled");
                cfgKey?.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                cfgKey?.Flush();

                using var gvrKey = userHive.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", true);
                prevAppCapture = gvrKey?.GetValue("AppCaptureEnabled");
                gvrKey?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                gvrKey?.Flush();
            }
            else if (!probe.IsRunningAsSystem())
            {
                using (var cfgKey = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore", true))
                {
                    prevDvrEnabled = cfgKey?.GetValue("GameDVR_Enabled");
                    cfgKey?.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    cfgKey?.Flush();
                }
                using (var gvrKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", true))
                {
                    prevAppCapture = gvrKey?.GetValue("AppCaptureEnabled");
                    gvrKey?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    gvrKey?.Flush();
                }
            }

            if (probe.IsElevated())
            {
                using var polKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", true);
                if (polKey == null)
                {
                    error = "Failed to open writable handle to HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\GameDVR.";
                    return (false, null, error);
                }
                prevAllowDvr = polKey.GetValue("AllowGameDVR");
                polKey.SetValue("AllowGameDVR", 0, RegistryValueKind.DWord);
                polKey.Flush();
            }

            return (true, new GameDvrBackupSnapshot(prevDvrEnabled, prevAppCapture, prevAllowDvr), string.Empty);
        }
        catch (UnauthorizedAccessException ex)
        {
            error = $"0x{ex.HResult:X8} Access denied writing GameDVR policy ({ex.Message})";
            return (false, null, error);
        }
        catch (System.Security.SecurityException ex)
        {
            error = $"0x{ex.HResult:X8} Security policy blocked GameDVR write ({ex.Message})";
            return (false, null, error);
        }
        catch (Exception ex)
        {
            error = $"{ex.Message} (0x{ex.HResult:X8})";
            return (false, null, error);
        }
    }

    internal static bool RollbackGameDvrRegistry(object? prevState, bool acquireCoordinatorLock = true)
    {
        string lockTarget = BiosOptimizer.Core.V4.Architecture.GlobalOptimizationRegistry.NormalizeTarget(
            "SetRegistryValue", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR\AllowGameDVR");
        using var targetLease = acquireCoordinatorLock
            ? BiosOptimizer.Core.V4.Architecture.TargetExecutionCoordinator.Instance.TryAcquire(lockTarget, TimeSpan.FromSeconds(5))
            : null;
        if (acquireCoordinatorLock && targetLease == null)
            return false;

        try
        {
            var snap = prevState as GameDvrBackupSnapshot;
            if (GameDvrWriteHookForTests != null)
            {
                GameDvrWriteHookForTests("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", snap?.GameDvrEnabledPrev ?? 1, RegistryValueKind.DWord);
                GameDvrWriteHookForTests("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", snap?.AppCaptureEnabledPrev ?? 1, RegistryValueKind.DWord);
                if (snap?.AllowGameDvrPrev != null)
                    GameDvrWriteHookForTests("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", snap.AllowGameDvrPrev, RegistryValueKind.DWord);
                else
                    GameDvrWriteHookForTests("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", null, RegistryValueKind.DWord);
                return true;
            }

            static void RestoreValue(RegistryKey? key, string valueName, object? previous, int fallbackIfMissing)
            {
                if (key == null) return;
                if (previous != null)
                {
                    key.SetValue(valueName, Convert.ToInt32(previous), RegistryValueKind.DWord);
                }
                else
                {
                    key.SetValue(valueName, fallbackIfMissing, RegistryValueKind.DWord);
                }
                key.Flush();
            }

            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            string? activeSid = GetActiveUserSid();
            if (!string.IsNullOrEmpty(activeSid))
            {
                using var userHive = Registry.Users.OpenSubKey(activeSid, true);
                if (userHive == null) return false;
                using (var cfgKey = userHive.CreateSubKey(@"System\GameConfigStore", true))
                    RestoreValue(cfgKey, "GameDVR_Enabled", snap?.GameDvrEnabledPrev, 1);
                using (var gvrKey = userHive.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", true))
                    RestoreValue(gvrKey, "AppCaptureEnabled", snap?.AppCaptureEnabledPrev, 1);
            }
            else if (!probe.IsRunningAsSystem())
            {
                using (var cfgKey = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore", true))
                    RestoreValue(cfgKey, "GameDVR_Enabled", snap?.GameDvrEnabledPrev, 1);
                using (var gvrKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", true))
                    RestoreValue(gvrKey, "AppCaptureEnabled", snap?.AppCaptureEnabledPrev, 1);
            }

            if (probe.IsElevated())
            {
                using var polKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", true);
                if (polKey != null)
                {
                    if (snap?.AllowGameDvrPrev != null)
                        polKey.SetValue("AllowGameDVR", Convert.ToInt32(snap.AllowGameDvrPrev), RegistryValueKind.DWord);
                    else
                        polKey.DeleteValue("AllowGameDVR", throwOnMissingValue: false);
                    polKey.Flush();
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
    {
        if (entry.Target.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
            entry.Id.Contains("spotify", StringComparison.OrdinalIgnoreCase) ||
            BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsDailyUsePreserved(entry.Target) ||
            BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsBlocked(entry.Target) ||
            _safetyPolicy.IsProtectedTarget(entry.Target))
        {
            return TargetState.Protected;
        }

        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
        if (entry.Target.Contains("XboxGamingOverlay", StringComparison.OrdinalIgnoreCase))
        {
            var xpkg = _packageManager.GetPackage(entry.Target, activeUserOnly: true);
            bool dvrOff = IsGameDvrDisabled();
            if (xpkg == null && dvrOff)
                return TargetState.Ready; // Reports Removed -> ALREADY_OPTIMIZED

            var hklmProbe = probe.ProbeRegistryWrite("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", RegistryValueKind.DWord, allowCreateSubKey: true);
            if (hklmProbe.RequiresAdmin) return TargetState.RequiresAdmin;
            if (!hklmProbe.CanWrite && probe.IsRunningAsSystem())
            {
                var hkcuProbe = probe.ProbeRegistryWrite("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", RegistryValueKind.DWord, allowCreateSubKey: true);
                if (hkcuProbe.RequiresActiveUserSession) return TargetState.NotAvailable;
            }
            return TargetState.Ready;
        }

        if (probe.IsRunningAsSystem() && string.IsNullOrWhiteSpace(probe.ResolveActiveUserSid(out _)))
            return TargetState.NotAvailable;

        var package = _packageManager.GetPackage(entry.Target, activeUserOnly: true) ??
                      _packageManager.GetPackage(entry.Target, activeUserOnly: false);
        if (package == null)
        {
            // Absent from both active-user, all-user, and provisioned package stores -> Not Applicable
            return TargetState.NotAvailable;
        }

        bool isProtectedSystem =
            package.IsFramework ||
            package.IsResource ||
            package.IsSystemComponent ||
            package.IsNonRemovable ||
            package.InstallLocation.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase);

        if (isProtectedSystem)
            return TargetState.Protected;

        if (package.DependentPackages != null && package.DependentPackages.Count > 0)
            return TargetState.Protected;

        if (package.IsPendingRemoval)
            return TargetState.PendingReboot;

        // Other-user-only registration without provisioning cannot be safely removed without that user's token
        if (!package.IsInstalledForActiveUser && !package.Provisioned)
            return TargetState.NotAvailable;

        // Provisioned / all-user package removal requires elevation
        if ((package.Provisioned || !package.IsInstalledForActiveUser) && !probe.IsElevated())
            return TargetState.RequiresAdmin;

        return TargetState.Ready;
    }

    public string GetCurrentValueDisplay(OptimizationEntry entry)
    {
        if (entry.Target.Contains("XboxGamingOverlay", StringComparison.OrdinalIgnoreCase))
        {
            var pkg = _packageManager.GetPackage(entry.Target, activeUserOnly: true);
            bool dvrDisabled = IsGameDvrDisabled();
            if (pkg == null && dvrDisabled) return "Removed";
            if (pkg != null) return $"Installed ({pkg.Version})";
            return dvrDisabled ? "Removed" : "Enabled (DVR Overlay)";
        }

        var package = _packageManager.GetPackage(entry.Target, activeUserOnly: true) ??
                      _packageManager.GetPackage(entry.Target, activeUserOnly: false);
        if (package == null) return "Not Installed";
        if (package.IsPendingRemoval) return "Pending Removal (Restart Required)";
        return package.IsInstalledForActiveUser
            ? $"Installed ({package.Version})"
            : $"Installed (Provisioned / AllUsers, {package.Version})";
    }

    public OptimizationResult Apply(OptimizationEntry entry)
    {
        var result = new OptimizationResult { ItemId = entry.Id, DisplayName = entry.DisplayName, Status = ResultStatus.Failed };

        if (entry.Target.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
            entry.Id.Contains("spotify", StringComparison.OrdinalIgnoreCase) ||
            BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsDailyUsePreserved(entry.Target) ||
            BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsBlocked(entry.Target))
        {
            result.Status = entry.Target.Contains("Spotify", StringComparison.OrdinalIgnoreCase)
                ? ResultStatus.Blocked
                : ResultStatus.Protected;
            result.Message = $"Package '{entry.Target}' is preserved by Debloater daily-use / blocklist protection policy.";
            return result;
        }

        if (_safetyPolicy.IsProtectedTarget(entry.Target))
        {
            result.Status = ResultStatus.Blocked;
            result.Message = "Target is protected by Debloat safety policy.";
            return result;
        }

        // Special handling for Xbox Gaming Overlay to preserve GamingServices and Game Pass
        if (entry.Target.Contains("XboxGamingOverlay", StringComparison.OrdinalIgnoreCase))
        {
            var existingPkg = _packageManager.GetPackage(entry.Target, activeUserOnly: true);
            bool isDvrOff = IsGameDvrDisabled();

            if (existingPkg == null && isDvrOff)
            {
                result.Status = ResultStatus.AlreadyOptimized;
                result.Message = "Xbox Game Bar overlay is disabled; Microsoft Gaming Services and Game Pass dependencies preserved.";
                return result;
            }

            // Capture before state
            var dvrTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureGenericTweak(
                entry.SourceProfile is { Length: > 0 } sp1 ? sp1 : "Debloat",
                "appx.xboxgamingoverlay",
                "Xbox Game Bar Overlay Disablement",
                "Gaming",
                "RegistryAndAppx",
                isDvrOff ? "Disabled" : "Enabled",
                "Disabled",
                "Reversible",
                false,
                "SAFE"
            );
            _ = BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(dvrTx, out _);

            // Terminate active Game Bar processes
            try
            {
                foreach (var pName in new[] { "GameBar", "GameBarFT", "XboxGamingOverlay" })
                {
                    foreach (var proc in System.Diagnostics.Process.GetProcessesByName(pName))
                    {
                        try { proc.Kill(); proc.WaitForExit(1000); } catch { }
                    }
                }
            }
            catch { }

            // Disable registry hooks cleanly and check errors
            if (!DisableGameDvrRegistry(out string dvrErr))
            {
                bool isAclBlocked = dvrErr.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
                                    dvrErr.Contains("Access denied", StringComparison.OrdinalIgnoreCase) ||
                                    dvrErr.Contains("Security policy", StringComparison.OrdinalIgnoreCase);
                result.Status = isAclBlocked ? ResultStatus.Blocked : ResultStatus.Failed;
                result.Message = $"Failed to disable Game DVR registry policy: {dvrErr}";
                return result;
            }

            // If package is installed for user and removable, remove it while keeping system image & dependencies
            string pkgNote = string.Empty;
            if (existingPkg != null &&
                !existingPkg.IsNonRemovable &&
                !existingPkg.IsSystemComponent &&
                !existingPkg.IsPendingRemoval &&
                (existingPkg.DependentPackages == null || existingPkg.DependentPackages.Count == 0))
            {
                var rm = _packageManager.RemovePackageDetailed(existingPkg.FullName, allUsers: false);
                if (!rm.VerifiedRemoved)
                {
                    result.Status = ResultStatus.Failed;
                    result.Message = $"Game DVR registry disabled, but XboxGameOverlay removal failed: {rm.ErrorMessage}";
                    return result;
                }
                pkgNote = " and overlay package removed";
            }

            if (!IsGameDvrDisabled())
            {
                result.Status = ResultStatus.Failed;
                result.Message = "Post-execution readback verification failed: GameDVR registry values did not persist as disabled.";
                return result;
            }

            result.Status = ResultStatus.Success;
            result.Message = $"Xbox Game Bar overlay disabled{pkgNote} and verified; Microsoft Gaming Services and Game Pass dependencies preserved.";
            return result;
        }

        var package = _packageManager.GetPackage(entry.Target, activeUserOnly: true) ??
                      _packageManager.GetPackage(entry.Target, activeUserOnly: false);
        if (package == null)
        {
            result.Status = ResultStatus.AlreadyOptimized;
            result.Message = "Package is already removed and not provisioned on this system.";
            return result;
        }

        if (package.IsFramework || package.IsResource || package.IsSystemComponent || package.IsNonRemovable ||
            package.InstallLocation.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase))
        {
            result.Status = ResultStatus.Protected;
            result.Message = $"Package '{package.Name}' is marked non-removable or system-protected on this Windows build.";
            return result;
        }

        if (package.DependentPackages != null && package.DependentPackages.Count > 0)
        {
            result.Status = ResultStatus.Blocked;
            result.Message = $"Cannot safely remove '{package.Name}' because other installed packages depend on it: {string.Join(", ", package.DependentPackages)}.";
            return result;
        }

        if (package.IsPendingRemoval)
        {
            result.Status = ResultStatus.RequiresReboot;
            result.RequiresReboot = true;
            result.Message = $"Package '{package.Name}' ({package.FullName}) is already marked pending removal (EndOfLife / NeedsRemediation); sign out or restart Windows to finish cleanup.";
            return result;
        }

        var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
        if (probe.IsRunningAsSystem() && string.IsNullOrWhiteSpace(probe.ResolveActiveUserSid(out _)))
        {
            result.Status = ResultStatus.NotApplicable;
            result.Message = $"Cannot remove AppX package '{package.FullName}' from Session 0: no active interactive user session (SID) detected.";
            return result;
        }

        if (!package.IsInstalledForActiveUser && !package.Provisioned)
        {
            result.Status = ResultStatus.Skipped;
            result.Message = $"Package '{package.Name}' ({package.FullName}) is registered only under another user profile and was deferred cleanly without modifying that profile.";
            return result;
        }

        if ((package.Provisioned || !package.IsInstalledForActiveUser) && !probe.IsElevated())
        {
            result.Status = ResultStatus.Blocked;
            result.Message = $"Administrator privileges are required to remove all-user / provisioned AppX package '{package.FullName}'.";
            return result;
        }

        // Authoritative removal scope. The executor resolves the interactive user's SID and performs the
        // per-user unregistration in that user's own token; "all users" here means "also deprovision the
        // staged copy". Coercing a merely-provisioned package into a Remove-AppxPackage -AllUsers call is
        // what produced 0x80070005 on client machines, so elevation alone no longer decides the scope.
        bool removeAllUsers = package.Provisioned || !package.IsInstalledForActiveUser;

        // Capture before state into Universal Backup Manager and verify SHA-256 record before removal
        var bkTx = BiosOptimizer.Core.Implementations.BackupManager.Instance.CaptureGenericTweak(
            entry.SourceProfile is { Length: > 0 } sp ? sp : "Manual",
            $"appx.{entry.Target}".ToLowerInvariant(),
            $"AppX Package Removal: {package.Name}",
            "Storage",
            "AppxPackage",
            $"Installed (v{package.Version})",
            "Removed",
            "NonReversible",
            false,
            "SAFE"
        );
        if (!BiosOptimizer.Core.Implementations.BackupManager.EnsureVerifiedTransaction(bkTx, out string bkErr))
        {
            result.Status = ResultStatus.Failed;
            result.Message = bkErr;
            return result;
        }

        // Safely terminate active client processes to prevent deployment unregistration locks
        try
        {
            var pNames = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (package.Name.Contains("XboxGamingOverlay", StringComparison.OrdinalIgnoreCase))
            {
                pNames.Add("GameBar");
                pNames.Add("GameBarFT");
                pNames.Add("XboxGamingOverlay");
            }
            else if (package.Name.Contains("XboxApp", StringComparison.OrdinalIgnoreCase))
                pNames.Add("XboxApp");
            else if (package.Name.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                pNames.Add("Spotify");
            else if (package.Name.Contains("Clipchamp", StringComparison.OrdinalIgnoreCase))
                pNames.Add("Clipchamp");
            else if (package.Name.Contains("WidgetsPlatformRuntime", StringComparison.OrdinalIgnoreCase) ||
                     package.Name.Contains("Client.WebExperience", StringComparison.OrdinalIgnoreCase) ||
                     package.Name.Contains("StartExperiencesApp", StringComparison.OrdinalIgnoreCase))
            {
                // Safely stop ONLY Windows Widgets worker executables prior to removal; never kill explorer.exe or unrelated WebView2/Shell hosts
                pNames.Add("Widgets");
                pNames.Add("WidgetService");
            }

            if (!string.IsNullOrWhiteSpace(package.InstallLocation))
            {
                foreach (var proc in System.Diagnostics.Process.GetProcesses())
                {
                    try
                    {
                        string? mod = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(mod) &&
                            mod.StartsWith(package.InstallLocation, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill();
                            proc.WaitForExit(1000);
                        }
                    }
                    catch { }
                    finally { try { proc.Dispose(); } catch { } }
                }
            }

            foreach (var pName in pNames)
            {
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName(pName))
                {
                    try { proc.Kill(); proc.WaitForExit(1000); } catch { }
                    finally { try { proc.Dispose(); } catch { } }
                }
            }
        }
        catch { }

        var removal = _packageManager.RemovePackageDetailed(package.FullName, allUsers: removeAllUsers);
        if (removal.PendingReboot)
        {
            result.Status = ResultStatus.RequiresReboot;
            result.RequiresReboot = true;
            result.Message = $"Package '{package.Name}' ({package.FullName}) queued for removal via {removal.ExecutionMethod}; restart or sign out of Windows to unload remaining files.";
            return result;
        }
        if (!removal.VerifiedRemoved)
        {
            string diagSuffix = $" [Package={package.FullName}" +
                                (!string.IsNullOrWhiteSpace(removal.NativeErrorCode) ? $", Code={removal.NativeErrorCode}" : "") +
                                (!string.IsNullOrWhiteSpace(removal.TargetSid) ? $", SID={removal.TargetSid}" : "") +
                                (!string.IsNullOrWhiteSpace(removal.ExecutionIdentity) ? $", Identity={removal.ExecutionIdentity}" : "") + "]";
            string errMsg = string.IsNullOrWhiteSpace(removal.ErrorMessage)
                ? $"Package '{package.Name}' removal failed verification."
                : removal.ErrorMessage;
            bool isProtectedOrDenied =
                string.Equals(removal.NativeErrorCode, "0x80073CFA", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(removal.NativeErrorCode, "0x80070005", StringComparison.OrdinalIgnoreCase) ||
                errMsg.Contains("part of Windows", StringComparison.OrdinalIgnoreCase) ||
                errMsg.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                errMsg.Contains("cannot be uninstalled", StringComparison.OrdinalIgnoreCase);
            result.Status = isProtectedOrDenied ? ResultStatus.Blocked : ResultStatus.Failed;
            result.Message = errMsg + diagSuffix;
            return result;
        }

        // Independent live verification: the executor's own report is never the only evidence.
        _packageManager.InvalidateCache();
        var liveAfterRemoval = _packageManager.GetPackage(package.FullName, activeUserOnly: true);
        if (liveAfterRemoval != null)
        {
            if (liveAfterRemoval.IsPendingRemoval)
            {
                result.Status = ResultStatus.RequiresReboot;
                result.RequiresReboot = true;
                result.Message = $"Package '{package.Name}' ({package.FullName}) is queued for removal via {removal.ExecutionMethod}; sign out or restart Windows to finish cleanup.";
                return result;
            }

            result.Status = ResultStatus.Failed;
            result.Message = $"Package '{package.Name}' ({package.FullName}) is still registered for the active user after {removal.ExecutionMethod}. " +
                             $"[Code={removal.NativeErrorCode ?? "none"}, SID={removal.TargetSid ?? "unknown"}, Identity={removal.ExecutionIdentity ?? "unknown"}]";
            return result;
        }

        if (removeAllUsers && package.Provisioned)
        {
            var liveProvisionedAfter = _packageManager.GetPackage(package.FullName, activeUserOnly: false);
            if (liveProvisionedAfter != null && liveProvisionedAfter.Provisioned)
            {
                result.Status = ResultStatus.Failed;
                result.Message = $"Package '{package.Name}' ({package.FullName}) was unregistered for the active user, but independent verification shows the provisioned image copy is still staged. " +
                                 $"[Code={removal.NativeErrorCode ?? "0x80070005"}, Identity={removal.ExecutionIdentity ?? "unknown"}]";
                return result;
            }
        }

        bool requiresRelog =
            package.Name.Contains("WidgetsPlatformRuntime", StringComparison.OrdinalIgnoreCase) ||
            package.Name.Contains("Client.WebExperience", StringComparison.OrdinalIgnoreCase) ||
            package.Name.Contains("StartExperiencesApp", StringComparison.OrdinalIgnoreCase) ||
            package.Name.Contains("CrossDevice", StringComparison.OrdinalIgnoreCase) ||
            package.Name.Contains("YourPhone", StringComparison.OrdinalIgnoreCase);

        result.Status = ResultStatus.Success;
        result.Message = requiresRelog
            ? $"Package '{package.Name}' ({package.FullName}) removed via {removal.ExecutionMethod} and verified absent. Sign-out or restart recommended for taskbar/background hosts to unload completely."
            : $"Package '{package.Name}' ({package.FullName}) removed via {removal.ExecutionMethod} and verified absent.";
        return result;
    }
}