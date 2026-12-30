using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Xml.Linq;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Startup;

[SupportedOSPlatform("windows")]
public class WindowsStartupManager : IStartupManager
{
    private class StartupLocation
    {
        public string Source { get; set; } = "";
        public string FriendlySource { get; set; } = "";
        public RegistryKey? Root { get; set; }
        public string Path { get; set; } = "";
        public string ApprovedPath { get; set; } = "";
        public bool IsFolder { get; set; }
        public bool RequiresAdmin { get; set; }
    }

    // Windows Task Manager -> Startup apps authoritative locations (Excludes RunOnce keys)
    private readonly List<StartupLocation> _locations = new()
    {
        new StartupLocation
        {
            Source = "HKCU_RUN",
            FriendlySource = @"HKCU\Run",
            Root = Registry.CurrentUser,
            Path = @"Software\Microsoft\Windows\CurrentVersion\Run",
            ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
            IsFolder = false,
            RequiresAdmin = false
        },
        new StartupLocation
        {
            Source = "HKLM_RUN",
            FriendlySource = @"HKLM\Run",
            Root = Registry.LocalMachine,
            Path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
            ApprovedPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
            IsFolder = false,
            RequiresAdmin = true
        },
        new StartupLocation
        {
            Source = "HKLM_WOW6432_RUN",
            FriendlySource = @"HKLM\WOW6432Node\Run",
            Root = Registry.LocalMachine,
            Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
            ApprovedPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32",
            IsFolder = false,
            RequiresAdmin = true
        },
        new StartupLocation
        {
            Source = "STARTUP_FOLDER_USER",
            FriendlySource = "Startup Folder (User)",
            Root = Registry.CurrentUser,
            Path = Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
            IsFolder = true,
            RequiresAdmin = false
        },
        new StartupLocation
        {
            Source = "STARTUP_FOLDER_COMMON",
            FriendlySource = "Startup Folder (All Users)",
            Root = Registry.LocalMachine,
            Path = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
            ApprovedPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
            IsFolder = true,
            RequiresAdmin = true
        }
    };

    private static readonly object _packageCacheLock = new();
    private static Dictionary<string, (string DisplayName, string Publisher, string Version, string ExePath, string LogoPath, bool HasStartupTask)> _packageCache = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _lastPackageCacheTime = DateTime.MinValue;
    private static readonly ConcurrentDictionary<string, string> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public List<StartupEntryState> GetStartupEntries()
    {
        var entries = new List<StartupEntryState>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Classic Registry Run and Startup Folder locations (matching Task Manager)
        foreach (var loc in _locations)
        {
            try
            {
                if (loc.IsFolder)
                {
                    ScanFolderLocation(loc, entries, seenKeys);
                }
                else if (loc.Root != null)
                {
                    ScanRegistryLocation(loc, entries, seenKeys);
                }
            }
            catch { }
        }

        // 2. Modern Packaged Apps declaring windows.startupTask in AppxManifest.xml
        try
        {
            ScanMsixStartupTasks(entries, seenKeys);
        }
        catch { }

        return entries;
    }

    private void ScanRegistryLocation(StartupLocation loc, List<StartupEntryState> entries, HashSet<string> seenKeys)
    {
        if (loc.Root == null) return;

        bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
        var hivesToScan = new List<(RegistryKey? Root, string Path, string ApprovedPath, string Sid)>();

        // When running under LocalSystem, query active user hives in HKEY_USERS for HKCU entries instead of Session 0 S-1-5-18
        if (loc.Root == Registry.CurrentUser)
        {
            if (!isSystem)
            {
                hivesToScan.Add((Registry.CurrentUser, loc.Path, loc.ApprovedPath, ""));
            }
            else
            {
                foreach (var sid in WindowsStartupRegistrar.GetInteractiveUserSids())
                {
                    hivesToScan.Add((Registry.Users, $@"{sid}\{loc.Path}", $@"{sid}\{loc.ApprovedPath}", sid));
                }
            }
        }
        else
        {
            hivesToScan.Add((loc.Root, loc.Path, loc.ApprovedPath, ""));
        }

        foreach (var (root, path, approvedPath, ownerSid) in hivesToScan)
        {
            if (root == null) continue;
            try
            {
                using var key = root.OpenSubKey(path, false);
                if (key == null) continue;

                using var approvedKey = root.OpenSubKey(approvedPath, false);

                foreach (var valName in key.GetValueNames())
                {
                    string dedupeKey = $"{loc.Source}|{valName}";
                    if (!seenKeys.Add(dedupeKey)) continue;

                    var val = key.GetValue(valName);
                    string commandLine = val?.ToString() ?? "";
                    var state = StartupState.Enabled;

                    if (approvedKey != null)
                    {
                        var appVal = approvedKey.GetValue(valName) as byte[];
                        if (appVal != null && appVal.Length > 0 && (appVal[0] == 0x03 || appVal[0] == 0x01 || (appVal[0] & 1) != 0))
                        {
                            state = StartupState.Disabled;
                        }
                    }

                    // Check for active user Task Manager override if item was not found disabled in this hive
                    if (state == StartupState.Enabled)
                    {
                        try
                        {
                            if (!isSystem)
                            {
                                using var userAppKey = Registry.CurrentUser.OpenSubKey(loc.ApprovedPath, false);
                                var uVal = userAppKey?.GetValue(valName) as byte[];
                                if (uVal != null && uVal.Length > 0 && (uVal[0] == 0x03 || uVal[0] == 0x01 || (uVal[0] & 1) != 0))
                                {
                                    state = StartupState.Disabled;
                                }
                            }
                            else if (!string.IsNullOrEmpty(ownerSid))
                            {
                                using var userAppKey = Registry.Users.OpenSubKey($@"{ownerSid}\{loc.ApprovedPath}", false);
                                var uVal = userAppKey?.GetValue(valName) as byte[];
                                if (uVal != null && uVal.Length > 0 && (uVal[0] == 0x03 || uVal[0] == 0x01 || (uVal[0] & 1) != 0))
                                {
                                    state = StartupState.Disabled;
                                }
                            }
                        }
                        catch { }
                    }

                    var entry = BuildStartupEntry(loc, valName, commandLine, val, state);
                    if (!string.IsNullOrEmpty(ownerSid))
                    {
                        entry.Path = $@"{ownerSid}\{loc.Path}";
                    }
                    entries.Add(entry);
                }
            }
            catch { }
        }
    }

    private void ScanFolderLocation(StartupLocation loc, List<StartupEntryState> entries, HashSet<string> seenKeys)
    {
        var foldersToScan = new List<(string FolderPath, List<(RegistryKey? Root, string ApprovedPath)> Hives)>();
        bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();

        var defaultHives = new List<(RegistryKey? Root, string ApprovedPath)>();
        if (!isSystem && loc.Root != null)
        {
            defaultHives.Add((loc.Root, loc.ApprovedPath));
        }
        else
        {
            foreach (var sid in WindowsStartupRegistrar.GetInteractiveUserSids())
            {
                defaultHives.Add((Registry.Users, $@"{sid}\{loc.ApprovedPath}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(loc.Path) && Directory.Exists(loc.Path))
        {
            foldersToScan.Add((loc.Path, defaultHives));
        }

        // When running under LocalSystem, resolve interactive user startup folder paths via ProfileList
        if (loc.Root == Registry.CurrentUser || isSystem)
        {
            foreach (var sid in WindowsStartupRegistrar.GetInteractiveUserSids())
            {
                try
                {
                    using var profKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
                    var profPath = profKey?.GetValue("ProfileImagePath")?.ToString();
                    if (!string.IsNullOrWhiteSpace(profPath) && Directory.Exists(profPath))
                    {
                        string userStartup = System.IO.Path.Combine(profPath, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
                        if (Directory.Exists(userStartup) && !foldersToScan.Any(f => string.Equals(f.FolderPath, userStartup, StringComparison.OrdinalIgnoreCase)))
                        {
                            var userHives = new List<(RegistryKey? Root, string ApprovedPath)>
                            {
                                (Registry.Users, $@"{sid}\{loc.ApprovedPath}")
                            };
                            if (!isSystem && loc.Root != null) userHives.Add((loc.Root, loc.ApprovedPath));
                            foldersToScan.Add((userStartup, userHives));
                        }
                    }
                }
                catch { }
            }
        }

        foreach (var (folderPath, hivesToScan) in foldersToScan)
        {
            try
            {
                foreach (var filePath in Directory.GetFiles(folderPath))
                {
                    string fileName = System.IO.Path.GetFileName(filePath);
                    string ext = System.IO.Path.GetExtension(fileName).ToLowerInvariant();
                    if (ext != ".lnk" && ext != ".exe" && ext != ".bat" && ext != ".cmd") continue;

                    string dedupeKey = $"{loc.Source}|{fileName}";
                    if (!seenKeys.Add(dedupeKey)) continue;

                    string commandLine = filePath;
                    var state = StartupState.Enabled;

                    foreach (var (root, approvedPath) in hivesToScan)
                    {
                        if (root == null) continue;
                        try
                        {
                            using var approvedKey = root.OpenSubKey(approvedPath, false);
                            if (approvedKey != null)
                            {
                                var appVal = approvedKey.GetValue(fileName) as byte[];
                                if (appVal != null && appVal.Length > 0 && (appVal[0] == 0x03 || appVal[0] == 0x01 || (appVal[0] & 1) != 0))
                                {
                                    state = StartupState.Disabled;
                                    break;
                                }
                            }
                        }
                        catch { }
                    }

                    var entry = BuildStartupEntry(loc, fileName, commandLine, filePath, state);
                    entries.Add(entry);
                }
            }
            catch { }
        }
    }

    private void ScanMsixStartupTasks(List<StartupEntryState> entries, HashSet<string> seenKeys)
    {
        const string relativeRoot = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
        var hivesToScan = new List<(RegistryKey Root, string RootPath)>();
        bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();

        if (!isSystem)
        {
            hivesToScan.Add((Registry.CurrentUser, relativeRoot));
        }
        else
        {
            foreach (var sid in WindowsStartupRegistrar.GetInteractiveUserSids())
            {
                hivesToScan.Add((Registry.Users, $@"{sid}\{relativeRoot}"));
            }
        }

        RefreshPackageCacheIfNeeded();
        var snapshotCache = _packageCache;

        foreach (var (hiveRoot, rootPath) in hivesToScan)
        {
            using var rootKey = hiveRoot.OpenSubKey(rootPath, false);
            if (rootKey == null) continue;

            foreach (var pkgFamily in rootKey.GetSubKeyNames())
            {
                // CRITICAL TASK MANAGER FILTER: Only packages declaring windows.startupTask extension
                if (!snapshotCache.TryGetValue(pkgFamily, out var pkgMeta) || !pkgMeta.HasStartupTask)
                {
                    continue;
                }

                using var pkgKey = rootKey.OpenSubKey(pkgFamily, false);
                if (pkgKey == null) continue;

                foreach (var taskSubName in pkgKey.GetSubKeyNames())
                {
                    // Skip internal Windows schema metadata keys
                    if (taskSubName.Equals("PSR", StringComparison.OrdinalIgnoreCase) ||
                        taskSubName.Equals("Schemas", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string dedupeKey = $"MSIX|{pkgFamily}|{taskSubName}";
                    if (!seenKeys.Add(dedupeKey)) continue;

                    using var taskKey = pkgKey.OpenSubKey(taskSubName, false);
                    if (taskKey == null) continue;

                    object? stateObj = taskKey.GetValue("State");
                    if (stateObj is not int stateInt) continue;

                    // Windows AppModel StartupTaskState:
                    // 0 = Disabled, 1 = DisabledByUser, 2 = Enabled, 3 = DisabledByPolicy, 4 = EnabledByPolicy
                    // This is the direct, authoritative state mutated by Windows Task Manager for MSIX packages.
                    var st = (stateInt == 2 || stateInt == 4) ? StartupState.Enabled : StartupState.Disabled;

                    var (displayName, publisher, version, exePath, iconBase64) = ResolvePackageMetadata(pkgFamily, taskSubName);
                    var (impact, impactMethod) = EvaluateImpact(pkgFamily, displayName, publisher, taskSubName);
                    var (category, isSys) = ClassifyStartupItem(taskSubName, displayName, publisher, exePath);

                    entries.Add(new StartupEntryState
                    {
                        Id = dedupeKey,
                        Source = "MSIX_STARTUP_TASK",
                        FriendlySource = "Store / MSIX Startup",
                        Path = $@"{rootPath}\{pkgFamily}\{taskSubName}",
                        ValueName = taskSubName,
                        DisplayName = displayName,
                        Publisher = publisher,
                        ExePath = exePath,
                        CommandLine = $"msix:{pkgFamily}!{taskSubName}",
                        Version = version,
                        OriginalValue = stateInt,
                        State = st,
                        Category = category,
                        Impact = impact,
                        ImpactMethod = impactMethod,
                        IsSystemItem = isSys,
                        RequiresAdmin = false,
                        FileExists = true,
                        IconBase64 = iconBase64
                    });
                }
            }
        }
    }

    private StartupEntryState BuildStartupEntry(StartupLocation loc, string valueName, string commandLine, object? originalValue, StartupState state)
    {
        string exePath = ExtractExePath(commandLine);
        if (exePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(exePath))
        {
            string? resolvedTarget = TryResolveShortcutTarget(exePath);
            if (!string.IsNullOrEmpty(resolvedTarget) && File.Exists(resolvedTarget))
                exePath = resolvedTarget;
        }
        bool fileExists = !string.IsNullOrEmpty(exePath) && File.Exists(exePath);

        string displayName = valueName;
        string publisher = "Unknown";
        string version = "N/A";
        string? iconBase64 = null;

        if (fileExists)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                    displayName = vi.FileDescription.Trim();
                if (!string.IsNullOrWhiteSpace(vi.CompanyName))
                    publisher = vi.CompanyName.Trim();
                if (!string.IsNullOrWhiteSpace(vi.FileVersion))
                    version = vi.FileVersion.Trim();
                else if (!string.IsNullOrWhiteSpace(vi.ProductVersion))
                    version = vi.ProductVersion.Trim();
            }
            catch { }

            iconBase64 = ExtractIconBase64(exePath);
        }

        if (publisher == "Unknown")
        {
            publisher = InferPublisher(valueName, exePath);
        }

        // Friendly name adjustments for classic items matching Task Manager
        if (valueName.Equals("LGHUB", StringComparison.OrdinalIgnoreCase))
        {
            displayName = "Logitech G HUB";
            if (publisher == "Unknown") publisher = "Logitech, Inc.";
        }
        else if (valueName.Equals("SecurityHealth", StringComparison.OrdinalIgnoreCase))
        {
            displayName = "Windows Security notification icon";
            if (publisher == "Unknown") publisher = "Microsoft Corporation";
        }
        else if (valueName.Equals("RtkAudUService", StringComparison.OrdinalIgnoreCase))
        {
            displayName = "Realtek Audio Universal Service";
            if (publisher == "Unknown") publisher = "Realtek Semiconductor Corp.";
        }

        var (category, isSystem) = ClassifyStartupItem(valueName, displayName, publisher, exePath);
        var (impact, impactMethod) = EvaluateImpact(valueName, displayName, publisher, exePath);

        string id = loc.IsFolder ? $"FOLDER|{loc.Source}|{valueName}" : $"REG|{loc.Source}|{valueName}";

        return new StartupEntryState
        {
            Id = id,
            Source = loc.Source,
            FriendlySource = loc.FriendlySource,
            Path = loc.Path,
            ValueName = valueName,
            DisplayName = displayName,
            Publisher = publisher,
            ExePath = exePath,
            CommandLine = commandLine,
            Version = version,
            OriginalValue = originalValue,
            State = state,
            Category = category,
            Impact = impact,
            ImpactMethod = impactMethod,
            IsSystemItem = isSystem,
            RequiresAdmin = loc.RequiresAdmin,
            FileExists = fileExists,
            IconBase64 = iconBase64
        };
    }

    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return null;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            string? target = shortcut?.TargetPath as string;
            if (!string.IsNullOrWhiteSpace(target))
                return Environment.ExpandEnvironmentVariables(target).Trim();
            string? iconLoc = shortcut?.IconLocation as string;
            if (!string.IsNullOrWhiteSpace(iconLoc))
            {
                int comma = iconLoc.IndexOf(',');
                string rawIcon = comma > 0 ? iconLoc.Substring(0, comma) : iconLoc;
                if (!string.IsNullOrWhiteSpace(rawIcon))
                    return Environment.ExpandEnvironmentVariables(rawIcon).Trim();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractIconBase64(string? exePath, string? logoPath = null)
    {
        try
        {
            string cacheKey = string.Empty;
            if (!string.IsNullOrEmpty(exePath))
            {
                long stamp = File.Exists(exePath) ? File.GetLastWriteTimeUtc(exePath).Ticks : 0;
                cacheKey = $"{exePath}|{stamp}";
                if (_iconCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }
            }

            // 1. Packaged app logo
            if (!string.IsNullOrEmpty(logoPath) && File.Exists(logoPath))
            {
                byte[] bytes = File.ReadAllBytes(logoPath);
                string b64 = Convert.ToBase64String(bytes);
                string dataUri = $"data:image/png;base64,{b64}";
                if (!string.IsNullOrEmpty(cacheKey)) _iconCache[cacheKey] = dataUri;
                return dataUri;
            }

            // 2. Win32 executable icon extraction
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                using var sysIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (sysIcon != null)
                {
                    using var bmp = sysIcon.ToBitmap();
                    using var ms = new MemoryStream();
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    string b64 = Convert.ToBase64String(ms.ToArray());
                    string dataUri = $"data:image/png;base64,{b64}";
                    if (!string.IsNullOrEmpty(cacheKey)) _iconCache[cacheKey] = dataUri;
                    return dataUri;
                }
            }
        }
        catch { }

        return null;
    }

    private static void RefreshPackageCacheIfNeeded()
    {
        lock (_packageCacheLock)
        {
            if (_packageCache.Count > 0 && (DateTime.UtcNow - _lastPackageCacheTime).TotalMinutes < 2)
                return;

            try
            {
                var pm = new Windows.Management.Deployment.PackageManager();
                var targetUsers = new List<string>();
                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                if (!isSystem)
                {
                    targetUsers.Add("");
                }
                else
                {
                    targetUsers.AddRange(WindowsStartupRegistrar.GetInteractiveUserSids());
                    if (targetUsers.Count == 0) targetUsers.Add("");
                }

                var updatedCache = new Dictionary<string, (string DisplayName, string Publisher, string Version, string ExePath, string LogoPath, bool HasStartupTask)>(StringComparer.OrdinalIgnoreCase);

                foreach (var userSid in targetUsers)
                {
                    IEnumerable<Windows.ApplicationModel.Package> packages;
                    try
                    {
                        packages = !string.IsNullOrEmpty(userSid)
                            ? pm.FindPackagesForUser(userSid)
                            : pm.FindPackagesForUser("");
                    }
                    catch
                    {
                        try { packages = pm.FindPackages(); } catch { continue; }
                    }

                    foreach (var pkg in packages)
                    {
                        try
                        {
                            string fam = pkg.Id.FamilyName;
                            if (string.IsNullOrEmpty(fam) || updatedCache.ContainsKey(fam)) continue;

                            string disp = "";
                            string pub = "";
                            try { disp = pkg.DisplayName; } catch { }
                            try { pub = pkg.PublisherDisplayName; } catch { }
                            string ver = "";
                            try { ver = $"{pkg.Id.Version.Major}.{pkg.Id.Version.Minor}.{pkg.Id.Version.Build}.{pkg.Id.Version.Revision}"; } catch { }
                            string installLoc = "";
                            try { installLoc = pkg.InstalledLocation?.Path ?? ""; } catch { }

                            bool hasStartupTask = false;
                            string logoPath = "";

                            if (!string.IsNullOrEmpty(installLoc) && Directory.Exists(installLoc))
                            {
                                string manifestPath = System.IO.Path.Combine(installLoc, "AppxManifest.xml");
                                if (File.Exists(manifestPath))
                                {
                                    try
                                    {
                                        using var stream = File.OpenRead(manifestPath);
                                        var doc = XDocument.Load(stream, LoadOptions.None);
                                        var startupExtensions = doc.Descendants()
                                            .Where(e => e.Name.LocalName.Equals("Extension", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals((string?)e.Attribute("Category"), "windows.startupTask", StringComparison.OrdinalIgnoreCase));
                                        if (startupExtensions.Any())
                                        {
                                            hasStartupTask = true;
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"[StartupManager] Safe manifest XML parse failure for '{installLoc}': {ex.Message}");
                                    }
                                }

                                if (hasStartupTask)
                                {
                                    try
                                    {
                                        string[] candidateDirs = new[]
                                        {
                                            installLoc,
                                            System.IO.Path.Combine(installLoc, "Assets"),
                                            System.IO.Path.Combine(installLoc, "Images"),
                                            System.IO.Path.Combine(installLoc, "assets")
                                        };
                                        foreach (var cDir in candidateDirs)
                                        {
                                            if (!Directory.Exists(cDir)) continue;
                                            var logos = Directory.GetFiles(cDir, "*.png", SearchOption.AllDirectories)
                                                .Where(f => {
                                                    string n = System.IO.Path.GetFileName(f).ToLowerInvariant();
                                                    return n.Contains("logo") || n.Contains("applist") || n.Contains("icon") || n.Contains("square") || n.Contains("tile");
                                                })
                                                .ToList();

                                            var bestLogo = logos.FirstOrDefault(l => l.Contains("44", StringComparison.OrdinalIgnoreCase) || l.Contains("Square44", StringComparison.OrdinalIgnoreCase))
                                                          ?? logos.FirstOrDefault(l => l.Contains("100", StringComparison.OrdinalIgnoreCase) || l.Contains("150", StringComparison.OrdinalIgnoreCase))
                                                          ?? logos.FirstOrDefault();
                                            if (bestLogo != null)
                                            {
                                                logoPath = bestLogo;
                                                break;
                                            }
                                        }
                                    }
                                    catch { }
                                }
                            }

                            updatedCache[fam] = (disp, pub, ver, installLoc, logoPath, hasStartupTask);
                        }
                        catch { }
                    }
                }

                _packageCache = updatedCache;
                _lastPackageCacheTime = DateTime.UtcNow;
            }
            catch { }
        }
    }

    private (string DisplayName, string Publisher, string Version, string ExePath, string? IconBase64) ResolvePackageMetadata(string pkgFamily, string taskSubName)
    {
        RefreshPackageCacheIfNeeded();

        string disp = "";
        string pub = "";
        string ver = "Store App";
        string exe = pkgFamily;
        string logoPath = "";

        if (_packageCache.TryGetValue(pkgFamily, out var info))
        {
            disp = info.DisplayName;
            pub = info.Publisher;
            ver = string.IsNullOrEmpty(info.Version) ? ver : info.Version;
            exe = string.IsNullOrEmpty(info.ExePath) ? exe : info.ExePath;
            logoPath = info.LogoPath;
        }

        // Clean up empty, placeholder, or ms-resource strings and normalize known package names to match Task Manager
        string? canonicalName = FriendlyNameFromPackageFamily(pkgFamily);
        if (!string.IsNullOrEmpty(canonicalName))
        {
            disp = canonicalName;
        }
        else if (string.IsNullOrWhiteSpace(disp) || disp.StartsWith("@") || disp.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase))
        {
            string name = pkgFamily.Split('_')[0];
            int dot = name.LastIndexOf('.');
            if (dot >= 0 && dot < name.Length - 1) name = name.Substring(dot + 1);
            disp = string.IsNullOrWhiteSpace(name) ? taskSubName : name;
        }

        string friendlyPub = FriendlyPublisherFromPackageFamily(pkgFamily, pub);
        if (!string.IsNullOrEmpty(friendlyPub))
        {
            pub = friendlyPub;
        }

        string? iconBase64 = ExtractIconBase64(exe, logoPath);

        return (disp, pub, ver, exe, iconBase64);
    }

    private static string? FriendlyNameFromPackageFamily(string pkgFamily)
    {
        string lower = pkgFamily.ToLowerInvariant();
        if (lower.Contains("whatsapp")) return "WhatsApp";
        if (lower.Contains("intelarc") || lower.Contains("intelgraphics")) return "Intel® Graphics Software";
        if (lower.Contains("gamingapp") || lower.Contains("xbox")) return "XBOX";
        if (lower.Contains("microsoftofficehub") || lower.Contains("copilot")) return "Copilot";
        if (lower.Contains("powerautomate")) return "Power Automate Desktop";
        if (lower.Contains("startexperiencesapp")) return "Start Experiences App";
        if (lower.Contains("todos")) return "Microsoft To Do";
        if (lower.Contains("windowsterminal")) return "Terminal";
        if (lower.Contains("yourphone")) return "Phone Link";
        if (lower.Contains("crossdevice")) return "Mobile devices";
        if (lower.Contains("msteams") || lower.Contains("teams")) return "Microsoft Teams";
        if (lower.Contains("spotifymusic") || lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("telegramdesktop") || lower.Contains("telegram")) return "Telegram Desktop";
        return null;
    }

    private static string FriendlyPublisherFromPackageFamily(string pkgFamily, string rawPub)
    {
        string lower = (pkgFamily + " " + rawPub).ToLowerInvariant();
        if (lower.Contains("whatsapp")) return "WhatsApp Inc.";
        if (lower.Contains("intel")) return "INTEL CORP";
        if (lower.Contains("spotify")) return "Spotify AB";
        if (lower.Contains("telegram")) return "Telegram Messenger LLP";
        if (lower.Contains("claude")) return "Anthropic, PBC";
        if (lower.Contains("crossdevice")) return "Microsoft Windows";
        if (lower.Contains("microsoft") || lower.Contains("cw5n1h2txyewy") || lower.Contains("8wekyb3d8bbwe")) return "Microsoft Corporation";
        if (!string.IsNullOrWhiteSpace(rawPub) && !rawPub.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return rawPub;
        return "Unknown";
    }

    private string ExtractExePath(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "";
        string clean = commandLine.Trim();

        if (clean.StartsWith("\""))
        {
            int nextQuote = clean.IndexOf('"', 1);
            if (nextQuote > 1)
            {
                clean = clean.Substring(1, nextQuote - 1);
            }
        }
        else
        {
            int exeIdx = clean.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                clean = clean.Substring(0, exeIdx + 4);
            }
            else
            {
                int spaceIdx = clean.IndexOf(' ');
                if (spaceIdx > 0)
                {
                    clean = clean.Substring(0, spaceIdx);
                }
            }
        }

        try
        {
            clean = Environment.ExpandEnvironmentVariables(clean).Trim();
        }
        catch { }

        return clean;
    }

    private string InferPublisher(string valueName, string exePath)
    {
        string text = (valueName + " " + exePath).ToLowerInvariant();
        if (text.Contains("discord")) return "Discord Inc.";
        if (text.Contains("steam") || text.Contains("valvesoftware")) return "Valve Corporation";
        if (text.Contains("spotify")) return "Spotify AB";
        if (text.Contains("logitech") || text.Contains("lghub")) return "Logitech G HUB";
        if (text.Contains("epicgames") || text.Contains("epic games")) return "Epic Games, Inc.";
        if (text.Contains("riotgames") || text.Contains("riot client")) return "Riot Games, Inc.";
        if (text.Contains("razer")) return "Razer Inc.";
        if (text.Contains("voicemod")) return "Voicemod S.L.";
        if (text.Contains("bluestacks")) return "BlueStack Systems, Inc.";
        if (text.Contains("nvidia")) return "NVIDIA Corporation";
        if (text.Contains("realtek") || text.Contains("rtkaud")) return "Realtek Audio Universal Service";
        if (text.Contains("intel")) return "INTEL CORP";
        if (text.Contains("microsoft") || text.Contains("securityhealth") || text.Contains("windowsdefender")) return "Microsoft Corporation";
        if (text.Contains("google") || text.Contains("chrome")) return "Google LLC";
        if (text.Contains("telegram")) return "Telegram Messenger LLP";
        if (text.Contains("whatsapp")) return "WhatsApp Inc.";
        return "Unknown";
    }

    private (string Category, bool IsSystem) ClassifyStartupItem(string valueName, string displayName, string publisher, string exePath)
    {
        string text = (valueName + " " + displayName + " " + publisher + " " + exePath).ToLowerInvariant();

        if (text.Contains("securityhealth") || text.Contains("defender") || text.Contains("antivirus") || text.Contains("security"))
        {
            return ("SECURITY", true);
        }

        if (text.Contains("nvidia") || text.Contains("realtek") || text.Contains("rtkaud") || text.Contains("intel graphics") || text.Contains("amd radeon") || text.Contains("driver"))
        {
            return ("DRIVER", true);
        }

        if (publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) &&
            (exePath.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
             exePath.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase)))
        {
            return ("SYSTEM", true);
        }

        return ("USER APPLICATION", false);
    }

    private (string Impact, string ImpactMethod) EvaluateImpact(string valueName, string displayName, string publisher, string exePath)
    {
        string text = (valueName + " " + displayName + " " + publisher + " " + exePath).ToLowerInvariant();

        // Heavy suites with multi-process renderers and background daemon networks
        if (text.Contains("discord") || text.Contains("steam") || text.Contains("epicgames") ||
            text.Contains("bluestacks") || text.Contains("voicemod") || text.Contains("creative cloud") ||
            text.Contains("razer synapse") || text.Contains("lghub") || text.Contains("overwolf") ||
            text.Contains("teams") || text.Contains("copilot"))
        {
            return ("HIGH", "ESTIMATED");
        }

        if (text.Contains("spotify") || text.Contains("viber") || text.Contains("telegram") ||
            text.Contains("skype") || text.Contains("slack") || text.Contains("urbanvpn") ||
            text.Contains("torrent") || text.Contains("onedrive") || text.Contains("dropbox") ||
            text.Contains("whatsapp") || text.Contains("phone link") || text.Contains("crossdevice") ||
            text.Contains("power automate") || text.Contains("todo"))
        {
            return ("MEDIUM", "ESTIMATED");
        }

        if (text.Contains("securityhealth") || text.Contains("rtkaud") || text.Contains("audio") ||
            text.Contains("tray") || text.Contains("ctfmon") || text.Contains("helper") ||
            text.Contains("intel graphics") || text.Contains("terminal"))
        {
            return ("LOW", "ESTIMATED");
        }

        return ("LOW", "NOT MEASURED");
    }

    // Serializes conflicting requests for the same entry (double-click, bulk + single, rollback + UI).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _entryLocks = new(StringComparer.OrdinalIgnoreCase);

    public bool DisableEntry(string source, string path, string valueName, string? id = null)
    {
        BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"disable startup entry {valueName}");
        lock (_entryLocks.GetOrAdd($"{source}|{valueName}", _ => new object()))
            return SetEntryState(source, path, valueName, id, enabled: false);
    }

    public bool EnableEntry(string source, string path, string valueName, string? id = null)
    {
        BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"enable startup entry {valueName}");
        lock (_entryLocks.GetOrAdd($"{source}|{valueName}", _ => new object()))
            return SetEntryState(source, path, valueName, id, enabled: true);
    }

    private static bool IsDisabledFlag(object? value) => value is byte[] b && b.Length > 0 && (b[0] & 1) != 0;

    // Task Manager format: 02 = enabled (zero timestamp), 03 = disabled (+ FILETIME of the change).
    private static byte[] BuildApprovedFlag(bool enabled)
    {
        var flag = new byte[12];
        flag[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled) Buffer.BlockCopy(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, flag, 4, 8);
        return flag;
    }

    private static bool IsAccessDenied(Exception ex) => ex is UnauthorizedAccessException or System.Security.SecurityException;

    private static string StripSidPrefix(string path) =>
        System.Text.RegularExpressions.Regex.Replace(path ?? "", @"^S-1-5-21-\d+-\d+-\d+-\d+\\", "");

    private static bool ClassicEntryExists(StartupLocation loc, string valueName, bool isSystem, string? sid)
    {
        try
        {
            bool userScope = loc.Root == Registry.CurrentUser;
            if (loc.IsFolder)
            {
                if (File.Exists(System.IO.Path.Combine(loc.Path, valueName))) return true;
                if (!(userScope && isSystem && !string.IsNullOrEmpty(sid))) return false;
                using var pk = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
                return pk?.GetValue("ProfileImagePath") is string pp &&
                       File.Exists(System.IO.Path.Combine(pp, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", valueName));
            }

            RegistryKey root = userScope && isSystem ? Registry.Users : loc.Root!;
            string sub = userScope && isSystem ? $@"{sid}\{loc.Path}" : loc.Path;
            using var key = root.OpenSubKey(sub, false);
            return key?.GetValue(valueName) != null;
        }
        catch { return false; }
    }

    private static string? ResolveTargetUserSid(string? id, string? path)
    {
        if (!string.IsNullOrEmpty(id))
        {
            var match = System.Text.RegularExpressions.Regex.Match(id, @"S-1-5-21-\d+-\d+-\d+-\d+");
            if (match.Success) return match.Value;
        }
        if (!string.IsNullOrEmpty(path))
        {
            var match = System.Text.RegularExpressions.Regex.Match(path, @"S-1-5-21-\d+-\d+-\d+-\d+");
            if (match.Success) return match.Value;
        }
        if (!WindowsStartupRegistrar.IsRunningAsSystem())
        {
            return null; // Desktop user session uses CurrentUser directly
        }

        var activeSids = WindowsStartupRegistrar.GetInteractiveUserSids();
        if (activeSids.Count == 1)
        {
            return activeSids[0];
        }
        if (activeSids.Count > 1)
        {
            string consoleSid = WindowsStartupRegistrar.GetActiveConsoleSessionSid();
            if (!string.IsNullOrEmpty(consoleSid) && activeSids.Contains(consoleSid, StringComparer.OrdinalIgnoreCase))
            {
                return consoleSid;
            }
        }
        return null;
    }

    private bool SetEntryState(string source, string path, string valueName, string? id, bool enabled)
    {
        // 1. Windows Security tray/notification entry (SecurityHealth Run value) is a normal Run entry that Windows lets
        //    Task Manager toggle via StartupApproved; only that flag is changed. Defender, Tamper Protection, PPL and
        //    the SecurityHealthService service are never touched here, and HKLM writes still require real elevation.

        // 2. Self-protection: ERROR OPTIMIZER startup toggle syncs with UnifiedSettingsStore
        if (valueName.StartsWith("ERROR OPTIMIZER", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(id) && id.Contains("ERROR OPTIMIZER", StringComparison.OrdinalIgnoreCase)))
        {
            var s = UnifiedSettingsStore.LoadSafe();
            s.StartWithWindows = enabled;
            UnifiedSettingsStore.Save(s);
            var regTx = WindowsStartupRegistrar.Instance.ConfigureStartupTransactional(enabled, s.StartMinimized, Environment.ProcessPath);
            return regTx.Success;
        }

        // Fast path 1: Modern MSIX task
        if (source == "MSIX_STARTUP_TASK" || (!string.IsNullOrEmpty(path) && path.Contains(@"AppModel\SystemAppData", StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(id) && id.StartsWith("MSIX|", StringComparison.OrdinalIgnoreCase)))
        {
            string mPath = !string.IsNullOrEmpty(path) ? path : @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
            return SetMsixTaskState(mPath, valueName, valueName, enabled, id);
        }

        // Fast path 2: Classic registry or startup folder by Source or Path
        var loc = _locations.FirstOrDefault(l =>
            (!string.IsNullOrEmpty(source) && l.Source.Equals(source, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(path) && l.Path.Equals(path, StringComparison.OrdinalIgnoreCase)));

        if (loc != null)
        {
            return SetClassicStartupState(loc, valueName, valueName, enabled, id, path);
        }

        // Fallback: full enumeration only when targeted attributes were missing
        var entries = GetStartupEntries();
        StartupEntryState? entry = null;

        // 1. Exact match by Id
        if (!string.IsNullOrEmpty(id))
        {
            entry = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        // 2. Exact match by Source + ValueName (or DisplayName)
        if (entry == null && !string.IsNullOrEmpty(source) && !string.IsNullOrEmpty(valueName))
        {
            entry = entries.FirstOrDefault(e =>
                string.Equals(e.Source, source, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(e.ValueName, valueName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.DisplayName, valueName, StringComparison.OrdinalIgnoreCase)));
        }

        // 3. Fallback match by ValueName or DisplayName
        if (entry == null && !string.IsNullOrEmpty(valueName))
        {
            entry = entries.FirstOrDefault(e =>
                string.Equals(e.ValueName, valueName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.DisplayName, valueName, StringComparison.OrdinalIgnoreCase));
        }

        if (entry == null)
        {
            return false;
        }

        // Branch 1: Modern MSIX task
        if (entry.Source == "MSIX_STARTUP_TASK" || entry.Path.Contains(@"AppModel\SystemAppData", StringComparison.OrdinalIgnoreCase))
        {
            return SetMsixTaskState(entry.Path, entry.ValueName, entry.DisplayName, enabled, entry.Id);
        }

        // Branch 2: Classic registry or startup folder
        var locFallback = _locations.FirstOrDefault(l =>
            l.Source.Equals(entry.Source, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(entry.Path) && l.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase)));

        if (locFallback != null)
        {
            return SetClassicStartupState(locFallback, entry.ValueName, entry.DisplayName, enabled, entry.Id, entry.Path);
        }

        return false;
    }

    private bool SetMsixTaskState(string path, string valueName, string displayName, bool enabled, string? id = null)
    {
        bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
        string? targetSid = ResolveTargetUserSid(id, path);
        string basePath = StripSidPrefix(path);

        RegistryKey root;
        string subKey;
        if (!isSystem) { root = Registry.CurrentUser; subKey = basePath; }
        else if (!string.IsNullOrEmpty(targetSid)) { root = Registry.Users; subKey = $@"{targetSid}\{basePath}"; }
        else throw new InvalidOperationException($"Cannot determine which interactive user owns startup task '{valueName}' (ambiguous under LocalSystem).");

        // Windows AppModel StartupTaskState: 0 = Disabled, 1 = DisabledByUser, 2 = Enabled, 3 = DisabledByPolicy, 4 = EnabledByPolicy
        int current;
        using (var probe = root.OpenSubKey(subKey, false))
        {
            if (probe == null)
                throw new InvalidOperationException($"Not found: packaged startup task '{valueName}' no longer exists.");
            if (probe.GetValue("State") is not int s)
                throw new InvalidOperationException($"Unsupported: packaged startup task '{valueName}' has no readable State.");
            current = s;
        }

        if (current is 3 or 4)
            throw new InvalidOperationException($"Protected: startup task '{valueName}' is enforced by policy and cannot be changed.");
        if (enabled ? current == 2 : current is 0 or 1) return true; // already in the requested state

        int targetDword = enabled ? 2 : 1;

        if (!enabled)
        {
            try
            {
                BackupManager.Instance.CaptureTargetedGenericTweak(
                    "StartupManager",
                    $"msix.{valueName}".ToLowerInvariant(),
                    $"Disable Startup: {displayName}",
                    "Startup",
                    "MsixStartupTask",
                    "Enabled",
                    "Disabled",
                    "StartupRestore",
                    true,
                    "SAFE",
                    targetKey: $"MSIX_STARTUP_TASK|{basePath}",
                    valueName: valueName);
            }
            catch { }
        }

        try
        {
            using var key = root.OpenSubKey(subKey, true)
                ?? throw new UnauthorizedAccessException($"Access denied: cannot open startup task '{valueName}' for writing.");
            key.SetValue("State", targetDword, RegistryValueKind.DWord);
            if (!(key.GetValue("State") is int s && (enabled ? s == 2 : s == 1)))
                throw new InvalidOperationException($"Windows did not accept the new state for startup task '{valueName}'.");
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            throw new UnauthorizedAccessException($"Access denied: Windows refused to change startup task '{valueName}'.", ex);
        }

        // Keep Task Manager's StartupApproved\StartupApp view consistent (best effort).
        try
        {
            string appPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp";
            using var approvedApp = root.CreateSubKey(isSystem ? $@"{targetSid}\{appPath}" : appPath, true);
            approvedApp?.SetValue(valueName, BuildApprovedFlag(enabled), RegistryValueKind.Binary);
        }
        catch { }

        return true;
    }

    private bool SetClassicStartupState(StartupLocation loc, string valueName, string displayName, bool enabled, string? id = null, string? path = null)
    {
        if (loc.Root == null)
            throw new InvalidOperationException($"Unsupported: startup location '{loc.FriendlySource}' cannot be managed.");

        bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
        string? targetSid = ResolveTargetUserSid(id, path);
        bool userScope = loc.Root == Registry.CurrentUser;

        // Hives that can carry a StartupApproved flag: the machine hive (HKLM items) and the owning user's override hive.
        var hives = new List<(RegistryKey Root, string Sub)>();
        if (!userScope) hives.Add((loc.Root, loc.ApprovedPath));
        if (!isSystem) hives.Add((Registry.CurrentUser, loc.ApprovedPath));
        else if (!string.IsNullOrEmpty(targetSid)) hives.Add((Registry.Users, $@"{targetSid}\{loc.ApprovedPath}"));
        else if (userScope)
            throw new InvalidOperationException($"Cannot determine which interactive user owns startup entry '{valueName}' (ambiguous under LocalSystem).");

        if (!ClassicEntryExists(loc, valueName, isSystem, targetSid))
            throw new InvalidOperationException($"Not found: startup entry '{valueName}' no longer exists in {loc.FriendlySource}.");

        // Same precedence the scanner uses: disabled in any hive means disabled.
        bool EffectivelyDisabled()
        {
            foreach (var (root, sub) in hives)
            {
                try
                {
                    using var k = root.OpenSubKey(sub, false);
                    if (IsDisabledFlag(k?.GetValue(valueName))) return true;
                }
                catch { }
            }
            return false;
        }

        Exception? writeError = null;

        if (enabled)
        {
            // Only clear flags that are actually set; never create junk values for entries that are already enabled.
            foreach (var (root, sub) in hives)
            {
                try
                {
                    using var k = root.OpenSubKey(sub, false);
                    if (!IsDisabledFlag(k?.GetValue(valueName))) continue;
                }
                catch { continue; }

                try
                {
                    using var wk = root.OpenSubKey(sub, true);
                    wk?.SetValue(valueName, BuildApprovedFlag(true), RegistryValueKind.Binary);
                }
                catch (Exception ex) when (IsAccessDenied(ex) || ex is IOException) { writeError = ex; }
            }

            if (EffectivelyDisabled())
            {
                if (writeError != null && IsAccessDenied(writeError))
                    throw new UnauthorizedAccessException($"Access denied: enabling '{valueName}' needs administrator privileges because its disabled flag is machine-wide ({loc.FriendlySource}).", writeError);
                throw new InvalidOperationException($"Windows did not apply the enabled state for '{valueName}'.", writeError);
            }
            return true;
        }

        if (EffectivelyDisabled()) return true; // already disabled

        try
        {
            BackupManager.Instance.CaptureTargetedGenericTweak(
                "StartupManager",
                $"{loc.Source}.{valueName}".ToLowerInvariant().Replace(' ', '.'),
                $"Disable Startup: {displayName}",
                "Startup",
                "StartupApproved",
                "Enabled",
                "Disabled",
                "StartupRestore",
                true,
                "SAFE",
                targetKey: $"{loc.Source}|{loc.Path}",
                valueName: valueName);
        }
        catch { }

        // Original Run value / shortcut / arguments are never touched: Disable only sets the StartupApproved flag.
        // Machine hive first; fall back to the user's override hive when elevation is unavailable.
        foreach (var (root, sub) in hives)
        {
            try
            {
                using var k = root.CreateSubKey(sub, true);
                if (k == null) continue;
                k.SetValue(valueName, BuildApprovedFlag(false), RegistryValueKind.Binary);
                if (EffectivelyDisabled()) return true;
            }
            catch (Exception ex) when (IsAccessDenied(ex) || ex is IOException) { writeError = ex; }
        }

        if (writeError != null && IsAccessDenied(writeError))
            throw new UnauthorizedAccessException($"Access denied: Windows refused to disable '{valueName}'.", writeError);
        throw new InvalidOperationException($"Windows did not apply the disabled state for '{valueName}'.", writeError);
    }
}
