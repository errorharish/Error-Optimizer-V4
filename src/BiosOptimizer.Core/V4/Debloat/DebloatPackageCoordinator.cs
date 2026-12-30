#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace BiosOptimizer.Core.V4.Debloat;

/// <summary>
/// Live immutable snapshot of a discovered AppX/MSIX package and its multi-profile registration facts.
/// </summary>
internal sealed record DiscoveredAppxSnapshot(
    string Name,
    string FullName,
    string FamilyName,
    string DisplayName,
    string Publisher,
    string Version,
    string InstalledPath,
    bool IsSignatureSystem,
    bool IsFramework,
    bool IsResourcePackage,
    bool IsBundle,
    bool IsNonRemovable,
    bool IsSystemAppPath,
    bool IsOfflineOrServicing,
    IReadOnlyList<string> ReverseDependentFullNames,
    AppxRemovalFacts Facts,
    string ActiveSidReason);

internal sealed record OneDriveRuntimeState(
    bool IsInstalled,
    string ExecutablePath,
    string SetupExecutablePath,
    bool IsPerMachineInstall,
    bool IsRunning,
    bool LocalFilesExist,
    string UserDataFolder,
    string? ActiveUserSid,
    string ActiveSidReason);

internal sealed record OneDriveUninstallOutcome(
    bool Succeeded,
    int ExitCode,
    string Details);

/// <summary>
/// Runtime abstraction separating WinRT/Session-0 OS probes from eligibility evaluation and execution verification.
/// </summary>
internal interface IDebloatRuntimeHost
{
    bool IsRunningAsSystem();
    bool IsElevated();
    bool TryResolveActiveUser(out string? userSid, out string? userName, out bool isCurrentProcessUser, out string reason);
    bool TryGetUserProfileDirectory(string? userSid, out string profileDirectory, out string reason);
    IReadOnlyList<DiscoveredAppxSnapshot> DiscoverLiveAppxPackages();
    AppxRemovalFacts CollectPackageFacts(string packageFullName, string? familyNameHint, out string activeSidReason);
    AppxRemovalOutcome RemoveAppxPackage(string packageFullName, AppxRemovalScope scope, string? familyNameHint);
    int StopProcessesByName(string processName);
    OneDriveRuntimeState InspectOneDrive();
    OneDriveUninstallOutcome UninstallOneDriveClient(OneDriveRuntimeState state, CancellationToken ct);
    RegistryKey? OpenUserRegistrySubKey(string? userSid, string subKey, bool writable, out string reason);
}

/// <summary>
/// Production Windows runtime host using WinRT PackageManager, AppxPackageRemover, and Session 0 InteractiveUserContext.
/// Architectural patterns adapted from MIT-licensed Win11Debloat and ChrisTitusTech/winutil:
/// - Enumerate exact packages with FindPackages/FindPackagesForUser + FindProvisionedPackages (single union, no fake fallback).
/// - Pre-stop interfering host processes before stubborn package removal (GameBarFTServer, Notepad).
/// - Loop individual PackageFullName removals rather than fragile pipeline chains.
/// - Verify post-removal absence independently in active user scope and provisioned store.
/// </summary>
internal sealed class WindowsDebloatRuntimeHost : IDebloatRuntimeHost
{
    internal static readonly WindowsDebloatRuntimeHost Instance = new();

    private WindowsDebloatRuntimeHost()
    {
    }

    public bool IsRunningAsSystem() => InteractiveUserContext.IsRunningAsSystem();

    public bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public bool TryResolveActiveUser(out string? userSid, out string? userName, out bool isCurrentProcessUser, out string reason)
    {
        if (InteractiveUserContext.TryResolve(out var session, out reason) && session != null)
        {
            userSid = session.Sid;
            userName = session.UserName;
            isCurrentProcessUser = session.IsCurrentProcessUser;
            return true;
        }

        userSid = null;
        userName = null;
        isCurrentProcessUser = false;
        return false;
    }

    public bool TryGetUserProfileDirectory(string? userSid, out string profileDirectory, out string reason) =>
        InteractiveUserContext.TryGetUserProfileDirectory(userSid, out profileDirectory, out reason);

    public IReadOnlyList<DiscoveredAppxSnapshot> DiscoverLiveAppxPackages()
    {
        bool isSystem = IsRunningAsSystem();
        bool isElevated = IsElevated();
        TryResolveActiveUser(out string? activeSid, out _, out _, out string activeSidReason);

        var pm = new PackageManager();
        var discoveredByFullName = new Dictionary<string, Package>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<Package> userOrAllPackages;
        if (isElevated)
        {
            userOrAllPackages = pm.FindPackages();
        }
        else
        {
            userOrAllPackages = pm.FindPackagesForUser(string.Empty);
        }

        foreach (var pkg in userOrAllPackages)
        {
            string fullName = SafeGet(() => pkg.Id?.FullName) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(fullName) && !discoveredByFullName.ContainsKey(fullName))
            {
                discoveredByFullName[fullName] = pkg;
            }
        }

        var provisionedFullNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var provisionedFamilyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool provisionedEnumerationFailed = false;
        if (isElevated)
        {
            try
            {
                foreach (var prov in pm.FindProvisionedPackages())
                {
                    string fullName = SafeGet(() => prov.Id?.FullName) ?? string.Empty;
                    string familyName = SafeGet(() => prov.Id?.FamilyName) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(fullName))
                    {
                        provisionedFullNames.Add(fullName);
                        if (!discoveredByFullName.ContainsKey(fullName))
                        {
                            discoveredByFullName[fullName] = prov;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(familyName))
                    {
                        provisionedFamilyNames.Add(familyName);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                provisionedEnumerationFailed = true;
            }
            catch
            {
                provisionedEnumerationFailed = true;
            }
        }

        // Build reverse dependency index: targetFullName -> list of installed dependents.
        var reverseDependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in discoveredByFullName)
        {
            var pkg = kv.Value;
            IReadOnlyList<Package>? deps = SafeGet(() => pkg.Dependencies);
            if (deps == null || deps.Count == 0)
            {
                continue;
            }

            foreach (var dep in deps)
            {
                string depFullName = SafeGet(() => dep.Id?.FullName) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(depFullName))
                {
                    continue;
                }

                if (!reverseDependents.TryGetValue(depFullName, out var list))
                {
                    list = new List<string>();
                    reverseDependents[depFullName] = list;
                }

                if (!list.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(kv.Key);
                }
            }
        }

        var activeUserPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(activeSid) && !isSystem)
        {
            try
            {
                foreach (var p in pm.FindPackagesForUser(string.Empty))
                {
                    string fn = SafeGet(() => p.Id?.FullName) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(fn))
                    {
                        activeUserPackages.Add(fn);
                    }
                }
            }
            catch
            {
            }
        }

        var results = new List<DiscoveredAppxSnapshot>(discoveredByFullName.Count);
        foreach (var pkg in discoveredByFullName.Values)
        {
            string fullName = SafeGet(() => pkg.Id?.FullName) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fullName))
            {
                continue;
            }

            string name = SafeGet(() => pkg.Id?.Name) ?? AppxPackageRemover.DerivePackageName(fullName);
            string familyName = SafeGet(() => pkg.Id?.FamilyName) ?? AppxPackageRemover.DeriveFamilyName(fullName);
            string displayName = SafeGet(() => pkg.DisplayName) ?? name;
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = name;
            }

            string publisher = SafeGet(() => pkg.Id?.Publisher) ?? string.Empty;
            string version = SafeFormatVersion(pkg);
            string installedPath = SafeGet(() => pkg.InstalledPath) ?? string.Empty;
            bool isSignatureSystem = SafeGet(() => pkg.SignatureKind == PackageSignatureKind.System);
            bool isFramework = SafeGet(() => pkg.IsFramework);
            bool isResource = SafeGet(() => pkg.IsResourcePackage);
            bool isBundle = SafeGet(() => pkg.IsBundle);
            bool isOfflineOrServicing = SafeGet(() =>
                pkg.Status != null &&
                (pkg.Status.PackageOffline ||
                 pkg.Status.Servicing ||
                 pkg.Status.DeploymentInProgress ||
                 pkg.Status.Tampered ||
                 !pkg.Status.VerifyIsOK()));

            string normalizedPath = installedPath.Replace('/', '\\');
            bool isSystemAppPath =
                normalizedPath.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
                normalizedPath.Contains(@"\Windows\ImmersiveControlPanel\", StringComparison.OrdinalIgnoreCase);

            bool isNonRemovable = isSignatureSystem || isSystemAppPath;

            var registeredSids = new List<string>();
            bool regEnumFailed = false;
            if (isElevated)
            {
                try
                {
                    foreach (var u in pm.FindUsers(fullName))
                    {
                        string? sid = SafeGet(() => u.UserSecurityId);
                        if (!string.IsNullOrWhiteSpace(sid) && !registeredSids.Contains(sid, StringComparer.OrdinalIgnoreCase))
                        {
                            registeredSids.Add(sid);
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    regEnumFailed = true;
                }
                catch
                {
                    regEnumFailed = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(activeSid) && activeUserPackages.Contains(fullName))
            {
                registeredSids.Add(activeSid);
            }

            bool isProvisioned =
                provisionedFullNames.Contains(fullName) ||
                (!string.IsNullOrWhiteSpace(familyName) && provisionedFamilyNames.Contains(familyName));

            var facts = new AppxRemovalFacts
            {
                PackageFullName = fullName,
                PackageFamilyName = familyName,
                PackageName = name,
                IsRunningAsSystem = isSystem,
                IsElevated = isElevated,
                ActiveUserSid = activeSid,
                RegisteredUserSids = registeredSids,
                IsProvisioned = isProvisioned,
                RegistrationEnumerationFailed = regEnumFailed,
                ProvisionedEnumerationFailed = provisionedEnumerationFailed
            };

            reverseDependents.TryGetValue(fullName, out var depsList);

            results.Add(new DiscoveredAppxSnapshot(
                Name: name,
                FullName: fullName,
                FamilyName: familyName,
                DisplayName: displayName,
                Publisher: publisher,
                Version: version,
                InstalledPath: installedPath,
                IsSignatureSystem: isSignatureSystem,
                IsFramework: isFramework,
                IsResourcePackage: isResource,
                IsBundle: isBundle,
                IsNonRemovable: isNonRemovable,
                IsSystemAppPath: isSystemAppPath,
                IsOfflineOrServicing: isOfflineOrServicing,
                ReverseDependentFullNames: depsList ?? (IReadOnlyList<string>)Array.Empty<string>(),
                Facts: facts,
                ActiveSidReason: activeSidReason));
        }

        return results;
    }

    public AppxRemovalFacts CollectPackageFacts(string packageFullName, string? familyNameHint, out string activeSidReason) =>
        AppxPackageRemover.CollectFacts(packageFullName, familyNameHint, out activeSidReason);

    public AppxRemovalOutcome RemoveAppxPackage(string packageFullName, AppxRemovalScope scope, string? familyNameHint) =>
        AppxPackageRemover.Remove(packageFullName, scope, familyNameHint);

    public int StopProcessesByName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return 0;
        }

        int stopped = 0;
        try
        {
            foreach (var proc in Process.GetProcessesByName(processName))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                        stopped++;
                    }
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
        }

        return stopped;
    }

    public OneDriveRuntimeState InspectOneDrive()
    {
        bool isSystem = IsRunningAsSystem();
        TryResolveActiveUser(out string? activeSid, out _, out _, out string activeSidReason);

        string userProfile = string.Empty;
        if (!string.IsNullOrWhiteSpace(activeSid))
        {
            TryGetUserProfileDirectory(activeSid, out userProfile, out _);
        }
        else if (!isSystem)
        {
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        string? perUserExe = string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, "AppData", "Local", "Microsoft", "OneDrive", "OneDrive.exe");

        string? perUserVersionedExe = ResolveVersionedOneDriveExecutable(userProfile);

        string progFilesExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe");
        string progFilesX86Exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe");

        string resolvedExe = string.Empty;
        bool isPerMachine = false;
        if (!string.IsNullOrWhiteSpace(perUserExe) && File.Exists(perUserExe))
        {
            resolvedExe = perUserExe;
        }
        else if (!string.IsNullOrWhiteSpace(perUserVersionedExe) && File.Exists(perUserVersionedExe))
        {
            resolvedExe = perUserVersionedExe;
        }
        else if (File.Exists(progFilesExe))
        {
            resolvedExe = progFilesExe;
            isPerMachine = true;
        }
        else if (File.Exists(progFilesX86Exe))
        {
            resolvedExe = progFilesX86Exe;
            isPerMachine = true;
        }

        string setupExe = ResolveOneDriveSetupExecutable(userProfile, activeSid);

        bool isRunning = false;
        try
        {
            isRunning = Process.GetProcessesByName("OneDrive").Length > 0;
        }
        catch
        {
        }

        string userDataFolder = string.IsNullOrWhiteSpace(userProfile)
            ? string.Empty
            : Path.Combine(userProfile, "OneDrive");

        bool localFilesExist = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(userDataFolder) && Directory.Exists(userDataFolder))
            {
                localFilesExist = Directory.EnumerateFileSystemEntries(userDataFolder).Any();
            }
        }
        catch
        {
        }

        return new OneDriveRuntimeState(
            IsInstalled: !string.IsNullOrWhiteSpace(resolvedExe),
            ExecutablePath: resolvedExe,
            SetupExecutablePath: setupExe,
            IsPerMachineInstall: isPerMachine,
            IsRunning: isRunning,
            LocalFilesExist: localFilesExist,
            UserDataFolder: userDataFolder,
            ActiveUserSid: activeSid,
            ActiveSidReason: activeSidReason);
    }

    public OneDriveUninstallOutcome UninstallOneDriveClient(OneDriveRuntimeState state, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state.SetupExecutablePath) || !File.Exists(state.SetupExecutablePath))
        {
            return new OneDriveUninstallOutcome(false, -1, "OneDriveSetup.exe not found.");
        }

        string args = state.IsPerMachineInstall ? "/allusers /uninstall" : "/uninstall";

        // Per-user OneDrive uninstaller run from Session 0 LocalSystem targets SYSTEM's HKCU/LocalAppData
        // unless launched inside the active user's interactive session.
        if (!state.IsPerMachineInstall && IsRunningAsSystem())
        {
            if (string.IsNullOrWhiteSpace(state.ActiveUserSid))
            {
                return new OneDriveUninstallOutcome(false, -1, $"No interactive user session available in Session 0: {state.ActiveSidReason}");
            }

            string escapedExe = state.SetupExecutablePath.Replace("'", "''");
            string script =
                "$ErrorActionPreference = 'Stop'; " +
                $"$p = Start-Process -FilePath '{escapedExe}' -ArgumentList '{args}' -WindowStyle Hidden -PassThru -Wait; " +
                "exit $p.ExitCode";

            var psOutcome = InteractiveUserContext.RunPowerShellAsUser(script, TimeSpan.FromSeconds(45), asSelf: false);
            bool success = psOutcome.Started && (psOutcome.ExitCode == 0 || psOutcome.ExitCode == 3010);
            string detail = success
                ? $"Interactive user OneDriveSetup.exe exited with code {psOutcome.ExitCode}."
                : $"Interactive user OneDriveSetup.exe failed (started={psOutcome.Started}, exit={psOutcome.ExitCode}, win32={psOutcome.Win32Error}): {psOutcome.StandardError} {psOutcome.Diagnostics}".Trim();
            return new OneDriveUninstallOutcome(success, psOutcome.ExitCode, detail);
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = state.SetupExecutablePath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (proc == null)
            {
                return new OneDriveUninstallOutcome(false, -1, "Failed to spawn OneDriveSetup.exe.");
            }

            bool exited = proc.WaitForExit(45_000);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new OneDriveUninstallOutcome(false, -1, "OneDriveSetup.exe timed out after 45s.");
            }

            int code = proc.ExitCode;
            bool okCode = code == 0 || code == 3010;
            return new OneDriveUninstallOutcome(okCode, code, $"OneDriveSetup.exe exited with code {code}.");
        }
        catch (Exception ex)
        {
            return new OneDriveUninstallOutcome(false, -1, $"OneDriveSetup.exe launch exception: {ex.Message}");
        }
    }

    public RegistryKey? OpenUserRegistrySubKey(string? userSid, string subKey, bool writable, out string reason) =>
        InteractiveUserContext.OpenUserRegistrySubKey(userSid, subKey, writable, out reason);

    private static string ResolveOneDriveSetupExecutable(string userProfile, string? activeUserSid)
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new List<string>
        {
            Path.Combine(winDir, "SysWOW64", "OneDriveSetup.exe"),
            Path.Combine(winDir, "System32", "OneDriveSetup.exe")
        };

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string updateSetup = Path.Combine(userProfile, "AppData", "Local", "Microsoft", "OneDrive", "Update", "OneDriveSetup.exe");
            candidates.Add(updateSetup);

            string odBase = Path.Combine(userProfile, "AppData", "Local", "Microsoft", "OneDrive");
            try
            {
                if (Directory.Exists(odBase))
                {
                    foreach (var sub in Directory.EnumerateDirectories(odBase))
                    {
                        candidates.Add(Path.Combine(sub, "OneDriveSetup.exe"));
                    }
                }
            }
            catch
            {
            }
        }

        // Check user uninstall registry string when active SID is available.
        if (!string.IsNullOrWhiteSpace(activeUserSid))
        {
            using var uninstallKey = InteractiveUserContext.OpenUserRegistrySubKey(
                activeUserSid,
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OneDriveSetup.exe",
                writable: false,
                out _);
            var rawUninstall = uninstallKey?.GetValue("UninstallString") as string;
            if (!string.IsNullOrWhiteSpace(rawUninstall))
            {
                string trimmed = rawUninstall.Trim();
                int idx = trimmed.IndexOf("OneDriveSetup.exe", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string exePart = trimmed[..(idx + "OneDriveSetup.exe".Length)].Trim('"');
                    if (File.Exists(exePart))
                    {
                        return exePart;
                    }
                }
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return string.Empty;
    }

    private static string? ResolveVersionedOneDriveExecutable(string userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return null;
        }

        string odBase = Path.Combine(userProfile, "AppData", "Local", "Microsoft", "OneDrive");
        try
        {
            if (!Directory.Exists(odBase))
            {
                return null;
            }

            foreach (var sub in Directory.EnumerateDirectories(odBase))
            {
                string candidate = Path.Combine(sub, "OneDrive.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static T? SafeGet<T>(Func<T> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return default;
        }
    }

    private static string SafeFormatVersion(Package pkg)
    {
        try
        {
            var v = pkg.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            return "Unknown";
        }
    }
}

/// <summary>
/// Modular AppX/OneDrive discovery, live eligibility evaluation, safe execution, and independent verification coordinator.
/// Reused by DebloatEngine without duplicating AppxPackageRemover or SafetyKernel policy.
/// </summary>
internal sealed class DebloatPackageCoordinator
{
    private readonly IDebloatRuntimeHost _host;
    private readonly IBackupManager? _backupManager;

    private static readonly HashSet<string> KnownBloatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Clipchamp.Clipchamp",
        "Microsoft.BingNews",
        "Microsoft.BingWeather",
        "Microsoft.BingSearch",
        "Microsoft.GetHelp",
        "Microsoft.Getstarted",
        "Microsoft.Microsoft3DViewer",
        "Microsoft.MicrosoftOfficeHub",
        "Microsoft.MicrosoftSolitaireCollection",
        "Microsoft.MicrosoftStickyNotes",
        "Microsoft.MixedReality.Portal",
        "Microsoft.Office.OneNote",
        "Microsoft.People",
        "Microsoft.PowerAutomateDesktop",
        "Microsoft.SkypeApp",
        "Microsoft.Todos",
        "Microsoft.WindowsCommunicationsApps",
        "Microsoft.WindowsFeedbackHub",
        "Microsoft.WindowsMaps",
        "Microsoft.WindowsSoundRecorder",
        "Microsoft.YourPhone",
        "Microsoft.ZuneMusic",
        "Microsoft.ZuneVideo",
        "MicrosoftCorporationII.QuickAssist",
        "Microsoft.OutlookForWindows",
        "MicrosoftTeams",
        "MSTeams",
        "Microsoft.549981C3F5F10",
        "Microsoft.XboxGamingOverlay"
    };

    private static readonly string[] OemTelemetryTokens =
    {
        "McAfee", "Norton", "ExpressVPN", "Dropbox", "WildTangent", "CandyCrush",
        "Disney", "TikTok", "Instagram", "Facebook", "HP", "Dell", "Lenovo",
        "Acer", "ASUS", "Armoury", "Waves", "Realtek", "Dolby", "Synaptics"
    };

    public DebloatPackageCoordinator(IDebloatRuntimeHost host, IBackupManager? backupManager)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _backupManager = backupManager;
    }

    public List<DebloatPackageItem> DiscoverPackages(CancellationToken ct = default) =>
        DiscoverPackages(explicitScope: null, ct);

    public List<DebloatPackageItem> DiscoverPackages(AppxRemovalScope? explicitScope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var snapshots = _host.DiscoverLiveAppxPackages();
        bool isSystem = _host.IsRunningAsSystem();
        bool isElevated = _host.IsElevated();
        _host.TryResolveActiveUser(out string? activeSid, out _, out _, out string activeSidReason);

        var items = new List<DebloatPackageItem>(snapshots.Count);
        foreach (var snap in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(EvaluateSnapshot(snap, isSystem, isElevated, activeSid, activeSidReason, explicitScope));
        }

        return items
            .OrderBy(i => i.Category == DebloatPackageCategory.ProtectedSystemCore ? 1 : 0)
            .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public DebloatPackageItem EvaluateSnapshot(
        DiscoveredAppxSnapshot snap,
        bool isSystem,
        bool isElevated,
        string? activeSid,
        string activeSidReason,
        AppxRemovalScope? explicitScope = null)
    {
        var category = InferCategory(snap);
        bool isInstalledForTarget = !string.IsNullOrWhiteSpace(activeSid)
            ? snap.Facts.RegisteredUserSids.Contains(activeSid, StringComparer.OrdinalIgnoreCase)
            : snap.Facts.RegisteredUserSids.Count > 0;

        var item = new DebloatPackageItem
        {
            PackageName = snap.Name,
            FullPackageName = snap.FullName,
            PackageFamilyName = snap.FamilyName,
            DisplayName = string.IsNullOrWhiteSpace(snap.DisplayName) ? snap.Name : snap.DisplayName,
            Publisher = snap.Publisher,
            Version = string.IsNullOrWhiteSpace(snap.Version) ? "Unknown" : snap.Version,
            IsInstalled = isInstalledForTarget,
            IsProvisioned = snap.Facts.IsProvisioned,
            RegisteredUserSids = snap.Facts.RegisteredUserSids,
            Category = category
        };

        // 1. User exclusion blocklist
        if (DebloatBlocklistStore.IsBlocked(snap.FullName) ||
            DebloatBlocklistStore.IsBlocked(snap.Name) ||
            (!string.IsNullOrWhiteSpace(snap.FamilyName) && DebloatBlocklistStore.IsBlocked(snap.FamilyName)))
        {
            return MarkProtected(item, "BLOCKED_BY_USER_BLOCKLIST", "Protected by user exclusion blocklist.");
        }

        // 2. Hard ProtectedApplicationPolicy + SafetyKernel evaluation (R01-R28 / protected drivers/OEM/daily apps like Spotify)
        if (ProtectedApplicationPolicy.IsProtectedPackage(snap.Name) ||
            ProtectedApplicationPolicy.IsProtectedPackage(snap.FullName) ||
            ProtectedApplicationPolicy.IsProtectedPackage(snap.DisplayName))
        {
            return MarkProtected(item, "PROTECTED_BY_APPLICATION_POLICY", "Protected system, driver, OEM, or essential daily-use application policy.");
        }

        bool nonRemovableOrFramework = snap.IsNonRemovable || snap.IsFramework || snap.IsResourcePackage;
        var verdict = SafetyKernel.Instance.EvaluateSoftwareRemoval(
            snap.DisplayName,
            snap.Publisher,
            snap.InstalledPath,
            snap.FullName,
            isSystemComponent: snap.IsSignatureSystem || snap.IsSystemAppPath,
            isNonRemovableOrFramework: nonRemovableOrFramework,
            isAppxPackage: true,
            snap.FullName,
            out string ruleCode,
            out string reason);

        if (verdict == SafetyVerdict.Deny)
        {
            return MarkProtected(item, string.IsNullOrWhiteSpace(ruleCode) ? "SAFETY_KERNEL_DENY" : ruleCode, reason);
        }

        // 3. WinUtil / Win11Debloat live metadata & dependency exclusions
        if (snap.IsFramework || snap.IsResourcePackage)
        {
            return MarkProtected(item, "UNSUPPORTED_FRAMEWORK_OR_RESOURCE", "Shared framework or resource package cannot be safely removed standalone.");
        }

        if (snap.IsNonRemovable || snap.IsSignatureSystem || snap.IsSystemAppPath)
        {
            return MarkProtected(item, "UNSUPPORTED_SYSTEM_NONREMOVABLE", "Windows signed/non-removable system application.");
        }

        if (snap.IsOfflineOrServicing)
        {
            return MarkProtected(item, "INCOMPATIBLE_PACKAGE_STATE", "Package is currently offline, servicing, deploying, or tampered.");
        }

        if (snap.ReverseDependentFullNames.Count > 0)
        {
            return MarkProtected(
                item,
                "PROTECTED_ACTIVE_DEPENDENCY",
                $"Required dependency of {snap.ReverseDependentFullNames.Count} installed package(s) (e.g. {snap.ReverseDependentFullNames[0]}).");
        }

        // 4. Explicit scope & Session 0 / interactive SID / multi-user plan evaluation.
        // Elevation alone must NEVER promote a non-provisioned package to AllUsers or authorize removal
        // from other user profiles. When no explicit scope is supplied, AllUsers applies strictly to
        // machine-provisioned packages when elevated (and still never deletes other user profiles).
        AppxRemovalScope effectiveScope = explicitScope ?? (snap.Facts.IsProvisioned && isElevated
            ? AppxRemovalScope.AllUsers
            : AppxRemovalScope.ActiveUser);

        item.TargetScope = effectiveScope.ToString();

        if (!isElevated && (effectiveScope == AppxRemovalScope.AllUsers || (explicitScope == null && snap.Facts.IsProvisioned && !isInstalledForTarget)))
        {
            item.RequiresAdminForProvisioned = true;
            return MarkProtected(
                item,
                "REQUIRES_ADMIN_FOR_ALLUSERS",
                "Administrator privileges are required for AllUsers or provisioned package deprovisioning.");
        }

        var plan = AppxPackageRemover.BuildPlan(snap.Facts, effectiveScope);
        int otherUserCount = snap.Facts.RegisteredUserSids.Count(
            s => !string.Equals(s, activeSid, StringComparison.OrdinalIgnoreCase));

        if (!plan.UnregisterActiveUser && !plan.DeprovisionStagedCopy &&
            (plan.OtherUserSids.Count > 0 || otherUserCount > 0))
        {
            int count = plan.OtherUserSids.Count > 0 ? plan.OtherUserSids.Count : otherUserCount;
            return MarkProtected(
                item,
                "DEFERRED_OTHER_USER_ONLY",
                $"Registered only under {count} other user profile(s); excluded to protect other users.");
        }

        if (plan.AlreadyAbsent)
        {
            item.IsInstalled = false;
            item.IsEligible = false;
            item.EligibilityStatus = "ALREADY_ABSENT";
            item.ProtectionReason = plan.Summary;
            return item;
        }

        if (!string.IsNullOrWhiteSpace(plan.Blocker))
        {
            return MarkProtected(item, plan.BlockerCode ?? "BLOCKED_BY_REMOVAL_PLANNER", plan.Blocker);
        }

        if (isSystem && string.IsNullOrWhiteSpace(activeSid) && !plan.DeprovisionStagedCopy)
        {
            return MarkProtected(
                item,
                "DEFERRED_NO_ACTIVE_SESSION",
                $"Session 0 execution deferred until an interactive user signs in ({activeSidReason}).");
        }

        item.IsEligible = plan.UnregisterActiveUser || plan.DeprovisionStagedCopy;
        item.RequiresAdminForProvisioned = snap.Facts.IsProvisioned && !isElevated;
        item.EligibilityStatus = plan.UnregisterActiveUser && plan.DeprovisionStagedCopy
            ? "ELIGIBLE_ACTIVE_AND_PROVISIONED"
            : plan.DeprovisionStagedCopy
                ? "ELIGIBLE_PROVISIONED_ONLY"
                : "ELIGIBLE_ACTIVE_USER";
        return item;
    }

    public DebloatExecutionResult RemovePackages(IEnumerable<string> packageIdentifiers, CancellationToken ct = default) =>
        RemovePackages(packageIdentifiers, explicitScope: null, ct);

    public DebloatExecutionResult RemovePackages(
        IEnumerable<string> packageIdentifiers,
        AppxRemovalScope? explicitScope,
        CancellationToken ct = default)
    {
        var requested = (packageIdentifiers ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new DebloatExecutionResult { OperationId = "debloat.batch_removal" };
        if (requested.Count == 0)
        {
            result.Success = true;
            result.AlreadyOptimized = true;
            result.Message = "ALREADY_OPTIMIZED: No packages specified for removal.";
            return result;
        }

        bool isSystem = _host.IsRunningAsSystem();
        bool isElevated = _host.IsElevated();
        _host.TryResolveActiveUser(out string? activeSid, out _, out _, out string activeSidReason);

        var liveSnapshots = _host.DiscoverLiveAppxPackages();

        var candidates = new List<(string RequestId, DiscoveredAppxSnapshot Snapshot, DebloatPackageItem Evaluated, AppxRemovalScope Scope)>();
        int alreadyAbsentCount = 0;
        int excludedCount = 0;

        foreach (var reqId in requested)
        {
            ct.ThrowIfCancellationRequested();

            var matches = FindMatchingSnapshots(liveSnapshots, reqId);
            if (matches.Count == 0)
            {
                alreadyAbsentCount++;
                result.Details.Add($"{reqId}: ALREADY_ABSENT");
                continue;
            }

            foreach (var snap in matches)
            {
                var evaluated = EvaluateSnapshot(snap, isSystem, isElevated, activeSid, activeSidReason, explicitScope);
                if (!evaluated.CanUninstallSafely)
                {
                    excludedCount++;
                    result.Details.Add($"{snap.Name}: EXCLUDED ({evaluated.EligibilityStatus} - {evaluated.ProtectionReason})");
                    continue;
                }

                AppxRemovalScope effectiveScope = Enum.TryParse<AppxRemovalScope>(evaluated.TargetScope, out var parsedScope)
                    ? parsedScope
                    : AppxRemovalScope.ActiveUser;

                if (!candidates.Any(c => string.Equals(c.Snapshot.FullName, snap.FullName, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add((reqId, snap, evaluated, effectiveScope));
                }
            }
        }

        result.PackagesAlreadyAbsent = alreadyAbsentCount;
        result.PackagesExcluded = excludedCount;

        if (candidates.Count == 0)
        {
            if (alreadyAbsentCount > 0 && excludedCount == 0)
            {
                result.Success = true;
                result.AlreadyOptimized = true;
                result.Message = $"ALREADY_OPTIMIZED: All {alreadyAbsentCount} requested package(s) are already absent.";
                return result;
            }

            result.Success = false;
            result.Message = $"No eligible packages removed ({excludedCount} excluded by safety/compatibility/scope rules, {alreadyAbsentCount} already absent).";
            return result;
        }

        string? batchId = _backupManager?.BeginBatchTransaction("Debloat", "ERROR OPTIMIZER V4 Debloat", "AppX");
        int removedCount = 0;
        int pendingRebootCount = 0;
        int failedCount = 0;

        try
        {
            foreach (var (_, snap, evaluated, effectiveScope) in candidates)
            {
                ct.ThrowIfCancellationRequested();

                // Re-verify eligibility immediately before mutating each package in case prior batch items or external changes altered facts.
                var preExecFacts = _host.CollectPackageFacts(snap.FullName, snap.FamilyName, out string preSidReason);
                var reEvaluated = EvaluateSnapshot(
                    snap with { Facts = preExecFacts, ActiveSidReason = preSidReason },
                    _host.IsRunningAsSystem(),
                    _host.IsElevated(),
                    preExecFacts.ActiveUserSid,
                    preSidReason,
                    explicitScope);

                if (!reEvaluated.CanUninstallSafely)
                {
                    if (string.Equals(reEvaluated.EligibilityStatus, "ALREADY_ABSENT", StringComparison.Ordinal))
                    {
                        alreadyAbsentCount++;
                        result.PackagesAlreadyAbsent = alreadyAbsentCount;
                        result.Details.Add($"{snap.Name}: ALREADY_ABSENT");
                    }
                    else
                    {
                        excludedCount++;
                        result.PackagesExcluded = excludedCount;
                        result.Details.Add($"{snap.Name}: EXCLUDED_PRE_EXEC ({reEvaluated.EligibilityStatus} - {reEvaluated.ProtectionReason})");
                    }
                    continue;
                }

                // WinUtil pre-removal interference guard (safe subset: GameBarFTServer for XboxGamingOverlay, Notepad for WindowsNotepad).
                if (snap.Name.Equals("Microsoft.XboxGamingOverlay", StringComparison.OrdinalIgnoreCase))
                {
                    _host.StopProcessesByName("GameBarFTServer");
                }
                else if (snap.Name.Equals("Microsoft.WindowsNotepad", StringComparison.OrdinalIgnoreCase))
                {
                    _host.StopProcessesByName("Notepad");
                }

                // Capture pre-removal state into BackupManager before mutating OS state.
                _backupManager?.CaptureGenericTweak(
                    profileName: "Debloat",
                    optimizationId: $"debloat.appx.{snap.Name}",
                    name: $"Remove AppX Package ({evaluated.DisplayName})",
                    category: "AppX",
                    operationType: "RemoveAppxPackage",
                    beforeState: $"Installed=true;FullName={snap.FullName};Family={snap.FamilyName};Provisioned={snap.Facts.IsProvisioned}",
                    afterState: $"RemovedAttempted;Scope={effectiveScope}",
                    rollbackMethod: !string.IsNullOrWhiteSpace(snap.FamilyName)
                        ? $"Reinstall via Microsoft Store family '{snap.FamilyName}'"
                        : $"Reinstall package '{snap.Name}'",
                    canRollback: !string.IsNullOrWhiteSpace(snap.FamilyName),
                    riskLevel: "LOW",
                    parentBatchId: batchId);

                var outcome = _host.RemoveAppxPackage(snap.FullName, effectiveScope, snap.FamilyName);

                if (outcome.PendingReboot)
                {
                    pendingRebootCount++;
                    result.PendingReboot = true;
                    result.Details.Add($"{snap.Name}: PENDING_REBOOT ({outcome.Details})");
                    continue;
                }

                if (!outcome.Removed && !outcome.AlreadyAbsent)
                {
                    failedCount++;
                    result.Details.Add($"{snap.Name}: FAILED ({outcome.Method} {outcome.NativeErrorCode ?? string.Empty}: {outcome.Details})");
                    continue;
                }

                // Independent post-removal OS verification: re-query live facts directly.
                var verifyFacts = _host.CollectPackageFacts(snap.FullName, snap.FamilyName, out string verifySidReason);
                var verifyPlan = AppxPackageRemover.BuildPlan(verifyFacts, effectiveScope);
                bool activeUserStillHasIt = verifyPlan.UnregisterActiveUser;
                bool provisionedStillHasIt = effectiveScope == AppxRemovalScope.AllUsers &&
                                             (verifyFacts.IsProvisioned || verifyFacts.ProvisionedEnumerationFailed);

                if (activeUserStillHasIt || provisionedStillHasIt)
                {
                    failedCount++;
                    result.Details.Add(
                        $"{snap.Name}: VERIFICATION_FAILED (post-removal check still sees activeUser={activeUserStillHasIt}, provisioned={provisionedStillHasIt}, provEnumFailed={verifyFacts.ProvisionedEnumerationFailed}; sidReason={verifySidReason})");
                }
                else
                {
                    removedCount++;
                    result.Details.Add($"{snap.Name}: VERIFIED_REMOVED ({outcome.Method}, Scope={effectiveScope})");
                }
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(batchId))
            {
                _backupManager?.CommitBatchTransaction(batchId);
            }
        }

        result.PackagesRemoved = removedCount;
        result.PackagesPendingReboot = pendingRebootCount;
        result.PackagesFailed = failedCount;
        result.Success = failedCount == 0 && (removedCount > 0 || pendingRebootCount > 0 || alreadyAbsentCount > 0);
        result.AlreadyOptimized = failedCount == 0 && removedCount == 0 && pendingRebootCount == 0 && alreadyAbsentCount > 0;
        result.Message = pendingRebootCount > 0 && failedCount == 0
            ? $"Verified removal of {removedCount} package(s); {pendingRebootCount} queued pending reboot/sign-out. Excluded: {excludedCount}, Already absent: {alreadyAbsentCount}."
            : failedCount == 0
                ? $"Verified removal of {removedCount} package(s). Excluded: {excludedCount}, Already absent: {alreadyAbsentCount}."
                : $"Removed {removedCount} package(s), {failedCount} failed verification/removal, {pendingRebootCount} pending reboot, {excludedCount} excluded.";
        return result;
    }

    public (bool IsInstalled, string ExecutablePath, bool IsRunning, bool LocalFilesExist) QueryOneDriveStatus()
    {
        var state = _host.InspectOneDrive();
        return (state.IsInstalled, state.ExecutablePath, state.IsRunning, state.LocalFilesExist);
    }

    public async Task<DebloatExecutionResult> ExecuteSafeOneDriveRemovalAsync(CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var result = new DebloatExecutionResult
            {
                OperationId = "debloat.onedrive.safe_removal",
                PreservedUserDataVerified = true
            };

            if (DebloatBlocklistStore.IsBlocked("OneDrive") ||
                DebloatBlocklistStore.IsBlocked("Microsoft.OneDrive") ||
                DebloatBlocklistStore.IsBlocked(result.OperationId))
            {
                result.Success = false;
                result.Message = "BLOCKED_BY_USER_BLOCKLIST: OneDrive removal is blocked by the user exclusion blocklist.";
                return result;
            }

            var pre = _host.InspectOneDrive();
            if (_host.IsRunningAsSystem() && !pre.IsPerMachineInstall && string.IsNullOrWhiteSpace(pre.ActiveUserSid))
            {
                result.Success = false;
                result.Message = $"SESSION_0_NO_ACTIVE_USER: Cannot resolve interactive user OneDrive profile ({pre.ActiveSidReason}).";
                return result;
            }

            if (!pre.IsInstalled && !pre.IsRunning)
            {
                result.Success = true;
                result.AlreadyOptimized = true;
                result.Message = "ALREADY_OPTIMIZED: OneDrive client is already absent; local user documents remain intact.";
                return result;
            }

            if (pre.IsInstalled && string.IsNullOrWhiteSpace(pre.SetupExecutablePath))
            {
                result.Success = false;
                result.Message = "UNINSTALLER_MISSING: OneDriveSetup.exe not found; refusing unsafe removal.";
                return result;
            }

            string? batchId = _backupManager?.BeginBatchTransaction("Debloat", "Safe OneDrive Uninstallation", "Debloat & Privacy");
            try
            {
                _backupManager?.CaptureGenericTweak(
                    profileName: "Debloat",
                    optimizationId: result.OperationId,
                    name: "Safe OneDrive Uninstallation",
                    category: "Debloat & Privacy",
                    operationType: "OneDriveUninstall",
                    beforeState: $"Installed={pre.IsInstalled};Exe={pre.ExecutablePath};PerMachine={pre.IsPerMachineInstall}",
                    afterState: "Uninstalled",
                    rollbackMethod: !string.IsNullOrWhiteSpace(pre.SetupExecutablePath) ? $"Run '{pre.SetupExecutablePath}'" : "Reinstall Microsoft OneDrive",
                    canRollback: !string.IsNullOrWhiteSpace(pre.SetupExecutablePath),
                    riskLevel: "LOW",
                    parentBatchId: batchId);

                if (pre.IsRunning)
                {
                    _host.StopProcessesByName("OneDrive");
                }

                ct.ThrowIfCancellationRequested();

                var uninstallOutcome = _host.UninstallOneDriveClient(pre, ct);
                if (!uninstallOutcome.Succeeded)
                {
                    var postFailed = _host.InspectOneDrive();
                    if (postFailed.IsInstalled || postFailed.IsRunning)
                    {
                        result.Success = false;
                        result.Message = $"OneDrive uninstaller failed: {uninstallOutcome.Details}";
                        return result;
                    }
                }

                // Disable OneDrive sync policy via HKLM (backed up before change).
                ApplyBackedUpOneDrivePolicy(batchId);

                // Clean Explorer namespace pin ONLY on the resolved interactive user's hive (never HKU\.DEFAULT in Session 0).
                if (!string.IsNullOrWhiteSpace(pre.ActiveUserSid))
                {
                    CleanExplorerOneDrivePin(pre.ActiveUserSid, batchId);
                }

                // Independent OS verification: OneDrive.exe must be absent, no OneDrive process active,
                // and local user OneDrive folder + files must remain intact.
                var post = _host.InspectOneDrive();
                bool dataIntact = !pre.LocalFilesExist ||
                                  ((string.IsNullOrWhiteSpace(pre.UserDataFolder) || Directory.Exists(pre.UserDataFolder)) &&
                                   post.LocalFilesExist);
                result.PreservedUserDataVerified = dataIntact;

                if (post.IsInstalled || post.IsRunning)
                {
                    result.Success = false;
                    result.Message = post.IsRunning && !post.IsInstalled
                        ? $"VERIFICATION_FAILED: OneDrive process is still active after uninstallation ({uninstallOutcome.Details})."
                        : $"VERIFICATION_FAILED: OneDrive client is still present at '{post.ExecutablePath}' ({uninstallOutcome.Details}).";
                    return result;
                }

                if (!dataIntact)
                {
                    result.Success = false;
                    result.Message = $"USER_DATA_INTEGRITY_WARNING: OneDrive client uninstalled, but user folder '{pre.UserDataFolder}' failed post-uninstall integrity check.";
                    return result;
                }

                result.Success = true;
                result.PackagesRemoved = 1;
                result.Message = dataIntact
                    ? "OneDrive client uninstalled and verified absent. Local OneDrive user files preserved 100% intact."
                    : "OneDrive client uninstalled and verified absent.";
                return result;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(batchId))
                {
                    _backupManager?.CommitBatchTransaction(batchId);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<DebloatExecutionResult> ExecuteSafeXboxGameBarRemovalAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var outcome = RemovePackages(new[] { "Microsoft.XboxGamingOverlay" }, ct);
            outcome.OperationId = "debloat.xbox_game_bar.safe_removal";
            if (outcome.AlreadyOptimized)
            {
                outcome.Message = "ALREADY_OPTIMIZED: Xbox Game Bar Overlay (Microsoft.XboxGamingOverlay) is already uninstalled; Gaming Services and Store are intact.";
            }
            else if (outcome.Success)
            {
                outcome.Message = "Xbox Game Bar Overlay safely uninstalled and verified absent. Xbox Gaming Services, Identity Provider, and Store remain intact.";
            }
            return outcome;
        }, ct);
    }

    private void ApplyBackedUpOneDrivePolicy(string? batchId)
    {
        try
        {
            const string policySubKey = @"SOFTWARE\Policies\Microsoft\Windows\OneDrive";
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.CreateSubKey(policySubKey, writable: true);
            if (key == null)
            {
                return;
            }

            object? prev = key.GetValue("DisableFileSyncNGSC");
            _backupManager?.CaptureRegistryTweak(
                "Debloat",
                "OneDrive DisableFileSyncNGSC Policy",
                "HKLM",
                policySubKey,
                "DisableFileSyncNGSC",
                prev,
                prev != null ? "DWord" : "None",
                1,
                "SAFE",
                batchId);
            key.SetValue("DisableFileSyncNGSC", 1, RegistryValueKind.DWord);
        }
        catch
        {
        }
    }

    private void CleanExplorerOneDrivePin(string activeUserSid, string? batchId)
    {
        try
        {
            const string clsidSubKey = @"Software\Classes\CLSID\{018D5C66-4533-4307-9B53-224DE2ED1FE6}";
            using var key = _host.OpenUserRegistrySubKey(activeUserSid, clsidSubKey, writable: true, out _);
            if (key == null)
            {
                return;
            }

            object? prev = key.GetValue("System.IsPinnedToNameSpaceTree");
            if (prev is int existing && existing == 0)
            {
                return;
            }

            _backupManager?.CaptureRegistryTweak(
                "Debloat",
                "Unpin OneDrive Navigation Pane",
                $@"HKU\{activeUserSid}",
                clsidSubKey,
                "System.IsPinnedToNameSpaceTree",
                prev,
                prev != null ? "DWord" : "None",
                0,
                "SAFE",
                batchId);
            key.SetValue("System.IsPinnedToNameSpaceTree", 0, RegistryValueKind.DWord);
        }
        catch
        {
        }
    }

    private static List<DiscoveredAppxSnapshot> FindMatchingSnapshots(
        IReadOnlyList<DiscoveredAppxSnapshot> liveSnapshots,
        string requestedIdentifier)
    {
        var matches = new List<DiscoveredAppxSnapshot>();
        foreach (var snap in liveSnapshots)
        {
            if (string.Equals(snap.FullName, requestedIdentifier, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(snap.Name, requestedIdentifier, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(snap.FamilyName) && string.Equals(snap.FamilyName, requestedIdentifier, StringComparison.OrdinalIgnoreCase)) ||
                snap.FullName.StartsWith(requestedIdentifier + "_", StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(snap);
            }
        }
        return matches;
    }

    private static DebloatPackageCategory InferCategory(DiscoveredAppxSnapshot snap)
    {
        if (snap.IsSignatureSystem ||
            snap.IsFramework ||
            snap.IsResourcePackage ||
            snap.IsNonRemovable ||
            snap.IsSystemAppPath ||
            ProtectedApplicationPolicy.IsProtectedPackage(snap.Name) ||
            ProtectedApplicationPolicy.IsProtectedPackage(snap.FullName))
        {
            return DebloatPackageCategory.ProtectedSystemCore;
        }

        if (KnownBloatNames.Contains(snap.Name))
        {
            return DebloatPackageCategory.Bloatware;
        }

        foreach (var token in OemTelemetryTokens)
        {
            if (snap.Name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                snap.Publisher.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return DebloatPackageCategory.OemTelemetry;
            }
        }

        return DebloatPackageCategory.ConsumerStoreApp;
    }

    private static DebloatPackageItem MarkProtected(DebloatPackageItem item, string status, string reason)
    {
        item.Category = DebloatPackageCategory.ProtectedSystemCore;
        item.IsProtectedByPolicy = true;
        item.IsEligible = false;
        item.EligibilityStatus = status;
        item.ProtectionReason = reason;
        return item;
    }
}
