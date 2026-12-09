#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    [Flags]
    public enum CreativeHost
    {
        None = 0,
        AfterEffects = 1 << 0,
        PremierePro = 1 << 1,
        MediaEncoder = 1 << 2,
        Photoshop = 1 << 3,
        DaVinciResolve = 1 << 4,
        Blender = 1 << 5
    }

    /// <summary>Identity evidence for a process, service, or startup entry being checked against active host applications.</summary>
    public sealed record HostDependencySubject(
        string Name,
        string Description,
        string BinaryPath,
        string Publisher,
        string ProductName,
        string CommandLine = "",
        int ProcessId = 0,
        string SignerSubject = "",
        bool IsSigned = false)
    {
        public static HostDependencySubject From(DiscoveredServiceInfo s) =>
            new(s.ServiceName, $"{s.DisplayName} {s.Description}",
                UnifiedDiscoveryAndIdentityEngine.NormalizeExecutablePath(s.BinaryPath), s.Publisher, s.ProductName,
                SignerSubject: s.SignerSubject, IsSigned: s.IsSignatureValid);

        public static HostDependencySubject From(DiscoveredProcessInfo p) =>
            new(p.Identity.ProcessName, p.FileDescription, p.Identity.ExecutablePath, p.Publisher, p.ProductName,
                p.CommandLine, p.Identity.ProcessId, p.SignerSubject, p.IsSignatureValid);
    }

    /// <summary>
    /// Application-aware plugin dependency protection. A component is a dependency when an ACTIVE host
    /// application has evidence of needing it: process ancestry, location inside the host or a plugin
    /// directory, command-line reference, vendor metadata of an installed plugin, a supported plugin
    /// ecosystem, or the component naming the host. Weak evidence counts: fail safe while the host runs.
    /// Updaters, telemetry and crash reporters are never treated as dependencies.
    /// </summary>
    public sealed partial class BackgroundClassificationEngine
    {
        private const CreativeHost AdobeVideoHosts = CreativeHost.AfterEffects | CreativeHost.PremierePro | CreativeHost.MediaEncoder;

        private static readonly (string ProcessName, CreativeHost Host, string DisplayName)[] CreativeHostExecutables =
        {
            ("afterfx", CreativeHost.AfterEffects, "After Effects"),
            ("aerender", CreativeHost.AfterEffects, "After Effects"),
            ("aerendercore", CreativeHost.AfterEffects, "After Effects"),
            ("adobe premiere pro", CreativeHost.PremierePro, "Premiere Pro"),
            ("adobe media encoder", CreativeHost.MediaEncoder, "Media Encoder"),
            ("photoshop", CreativeHost.Photoshop, "Photoshop"),
            ("resolve", CreativeHost.DaVinciResolve, "DaVinci Resolve"),
            ("blender", CreativeHost.Blender, "Blender")
        };

        // Supported plugin ecosystems and the hosts they plug into. Protection applies only while one of those hosts runs.
        private static readonly (string[] Tokens, string[] ExactPublishers, CreativeHost Hosts)[] PluginEcosystems =
        {
            (new[] { "maxon", "redgiant" }, Array.Empty<string>(),
                AdobeVideoHosts | CreativeHost.Photoshop | CreativeHost.DaVinciResolve | CreativeHost.Blender),
            (new[] { "borisfx", "genarts", "imagineersystems" }, Array.Empty<string>(),
                AdobeVideoHosts | CreativeHost.Photoshop | CreativeHost.DaVinciResolve),
            (new[] { "neatvideo" }, new[] { "absoft" },
                AdobeVideoHosts | CreativeHost.Photoshop | CreativeHost.DaVinciResolve),
            (new[] { "videocopilot" }, Array.Empty<string>(), AdobeVideoHosts)
        };

        // Host and platform vendors are not plugin vendors.
        private static readonly HashSet<string> NonPluginVendorKeys = new(StringComparer.Ordinal)
        {
            "adobe", "adobesystems", "microsoft", "blackmagicdesign", "blenderfoundation",
            "nvidia", "intel", "advancedmicrodevices", "google", "apple", "commonfiles", "windows"
        };

        private static readonly string[] CompanySuffixWords =
        {
            "inc", "llc", "ltd", "gmbh", "co", "corp", "corporation", "limited", "incorporated",
            "software", "computer", "sa", "srl", "ag", "bv", "pty", "the"
        };

        private static readonly ConcurrentDictionary<string, (DateTime ScannedUtc, HashSet<string> Vendors)> PluginVendorCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly (string ProcessName, string DisplayName, string[] SharedHelperTokens)[] GeneralHostApplications =
        {
            ("steam", "Steam", new[] { "steamwebhelper", "steamservice", "gameoverlayui", "steamerrorreporter", "foshelper" }),
            ("epicgameslauncher", "Epic Games Launcher", new[] { "epicwebhelper", "epicgameslauncher", "easyanticheat", "battleye" }),
            ("discord", "Discord", new[] { "discord", "krisp", "discord_overlay" }),
            ("discordptb", "Discord PTB", new[] { "discord", "krisp" }),
            ("discordcanary", "Discord Canary", new[] { "discord", "krisp" }),
            ("obs64", "OBS Studio", new[] { "obs-browser-page", "obs-ffmpeg-mux", "get-graphics-offsets", "obs-virtualcam", "obs32", "obs64" }),
            ("obs32", "OBS Studio", new[] { "obs-browser-page", "obs-ffmpeg-mux", "get-graphics-offsets", "obs-virtualcam", "obs64" }),
            ("hd-player", "BlueStacks / MSI App Player", new[] { "bstksvc", "bstkvmmgr", "hd-adb", "adb", "bluestacks", "bluestacksservices", "hd-multiinstancemanager", "msiappplayer" }),
            ("dnplayer", "LDPlayer", new[] { "ldvbox", "ld9box", "ldboxheadless", "adb", "ldplayer" }),
            ("memu", "MEmu", new[] { "memuheadless", "adb", "memu" }),
            ("nox", "NoxPlayer", new[] { "nox_adb", "noxvm", "adb" }),
            ("rpcs3", "RPCS3", new[] { "rpcs3" }),
            ("pcsx2", "PCSX2", new[] { "pcsx2" }),
            ("dolphin", "Dolphin Emulator", new[] { "dolphin" }),
            ("ppssppwindows64", "PPSSPP", new[] { "ppsspp" }),
            ("cemu", "Cemu", new[] { "cemu" }),
            ("yuzu", "Yuzu", new[] { "yuzu" }),
            ("ryujinx", "Ryujinx", new[] { "ryujinx" }),
            ("battle.net", "Battle.net", new[] { "agent", "battle.net" }),
            ("eadesktop", "EA App", new[] { "eabackgroundservice", "eaconnect" }),
            ("upc", "Ubisoft Connect", new[] { "upc", "uplaywebcore" })
        };

        private static readonly ConcurrentDictionary<string, (DateTime ScannedUtc, HashSet<string> Vendors)> LoadedModuleVendorCache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Test seam replacing the on-disk plugin directory scan.</summary>
        public Func<CreativeHost, IReadOnlyCollection<string>>? PluginVendorInventoryOverrideForTests { get; set; }

        public static bool TryGetCreativeHost(string? processName, out CreativeHost host, out string displayName)
        {
            string n = NormalizeName(processName);
            foreach (var h in CreativeHostExecutables)
            {
                if (n.Equals(h.ProcessName, StringComparison.OrdinalIgnoreCase) ||
                    n.StartsWith(h.ProcessName + " (", StringComparison.OrdinalIgnoreCase)) // "(Beta)" builds
                {
                    host = h.Host;
                    displayName = h.DisplayName;
                    return true;
                }
            }
            host = CreativeHost.None;
            displayName = string.Empty;
            return false;
        }

        public static bool TryGetGeneralHost(string? processName, string? executablePath, out string displayName, out string[] helperTokens)
        {
            string n = NormalizeName(processName);
            foreach (var g in GeneralHostApplications)
            {
                if (n.Equals(g.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    displayName = g.DisplayName;
                    helperTokens = g.SharedHelperTokens;
                    return true;
                }
            }

            // Detect active games launched under well-known game store libraries
            if (!string.IsNullOrWhiteSpace(executablePath) &&
                (executablePath.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains(@"\Epic Games\", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains(@"\Riot Games\", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains(@"\GOG Galaxy\Games\", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains(@"\Ubisoft Game Launcher\games\", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase)))
            {
                displayName = n;
                helperTokens = new[] { "easyanticheat", "battleye", "gameoverlayui", "steamwebhelper", "vgc" };
                return true;
            }

            displayName = string.Empty;
            helperTokens = Array.Empty<string>();
            return false;
        }

        /// <summary>
        /// Returns why an active host application requires this component, or null when no active host does.
        /// Every active host is checked (creative suites, games/launchers, Discord, emulators, loaded plugin modules),
        /// so a shared dependency stays protected while any consumer runs.
        /// </summary>
        public string? FindActiveHostDependency(HostDependencySubject subject, IReadOnlyList<DiscoveredProcessInfo> processes)
        {
            var creativeHosts = new List<(DiscoveredProcessInfo Proc, CreativeHost Host, string Name)>();
            var generalHosts = new List<(DiscoveredProcessInfo Proc, string Name, string[] HelperTokens)>();

            foreach (var p in processes)
            {
                if (TryGetCreativeHost(p.Identity.ProcessName, out var kind, out var name))
                    creativeHosts.Add((p, kind, name));
                else if (TryGetGeneralHost(p.Identity.ProcessName, p.Identity.ExecutablePath, out var genName, out var tokens))
                    generalHosts.Add((p, genName, tokens));
            }
            if (creativeHosts.Count == 0 && generalHosts.Count == 0) return null;

            // Process relationship: spawned (directly or indirectly) by any active host. Applies to any role.
            if (subject.ProcessId > 4)
            {
                var byPid = new Dictionary<int, DiscoveredProcessInfo>();
                foreach (var p in processes) byPid[p.Identity.ProcessId] = p;

                int current = subject.ProcessId;
                for (int depth = 0; depth < 8 && byPid.TryGetValue(current, out var node); depth++)
                {
                    int parentId = node.Identity.ParentProcessId;
                    if (parentId <= 4 || !byPid.TryGetValue(parentId, out var parent)) break;
                    if (parent.Identity.StartTimeUtc > node.Identity.StartTimeUtc.AddSeconds(2)) break; // recycled PID
                    var ownerCreative = creativeHosts.FirstOrDefault(h => h.Proc.Identity.ProcessId == parentId);
                    if (ownerCreative.Proc != null) return $"{ownerCreative.Name} (process spawned by the host)";
                    var ownerGeneral = generalHosts.FirstOrDefault(h => h.Proc.Identity.ProcessId == parentId);
                    if (ownerGeneral.Proc != null) return $"{ownerGeneral.Name} (child process spawned by active host)";
                    current = parentId;
                }
            }

            if (IsDisposableBackgroundRole(subject)) return null;

            string text = $"{subject.Name} {subject.Description} {subject.ProductName}";
            string subjectCompact = Compact(subject.Name);
            string subjectVendorKey = VendorKey(subject.Publisher);

            foreach (var h in creativeHosts)
            {
                string hostDir = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(h.Proc.Identity.ExecutablePath);
                if (IsSharedSystemOrRootDirectory(hostDir)) hostDir = string.Empty;

                if (hostDir.Length > 0 && IsUnderDirectory(subject.BinaryPath, hostDir))
                    return $"{h.Name} (installed inside the host application)";
                if (hostDir.Length > 0 && subject.CommandLine.Contains(hostDir + "\\", StringComparison.OrdinalIgnoreCase))
                    return $"{h.Name} (command line references the host application)";
                if (IsInPluginDirectory(subject.BinaryPath) || IsInPluginDirectory(subject.CommandLine))
                    return $"{h.Name} (runs from or serves a plugin directory)";
                if (MatchesPluginEcosystem(subject, h.Host))
                    return $"{h.Name} (supported plugin ecosystem component)";
                if (MatchesInstalledPluginVendor(subject, h.Host, hostDir))
                    return $"{h.Name} (vendor of an installed plugin)";
                if (MatchesLoadedHostModuleVendor(h.Proc, subjectVendorKey, VendorKey(VendorFolderOf(subject.BinaryPath))))
                    return $"{h.Name} (vendor module actively loaded inside host process)";
                if (text.Contains(h.Name, StringComparison.OrdinalIgnoreCase))
                    return $"{h.Name} (component names the host; kept fail-safe)";
            }

            foreach (var g in generalHosts)
            {
                string hostDir = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(g.Proc.Identity.ExecutablePath);
                if (IsSharedSystemOrRootDirectory(hostDir)) hostDir = string.Empty;

                if (hostDir.Length > 0 && IsUnderDirectory(subject.BinaryPath, hostDir))
                    return $"{g.Name} (installed inside active host directory)";
                if (hostDir.Length > 0 && subject.CommandLine.Contains(hostDir + "\\", StringComparison.OrdinalIgnoreCase))
                    return $"{g.Name} (command line references active host)";
                if (g.HelperTokens.Any(t =>
                {
                    string tc = Compact(t);
                    return tc.Length <= 5
                        ? subjectCompact.Equals(tc, StringComparison.Ordinal)
                        : subjectCompact.Contains(tc, StringComparison.Ordinal);
                }))
                    return $"{g.Name} (required runtime/helper dependency while active)";
            }

            return null;
        }

        private static bool MatchesLoadedHostModuleVendor(DiscoveredProcessInfo hostProc, string subjectPubKey, string subjectFolderKey)
        {
            if (subjectPubKey.Length < 4 && subjectFolderKey.Length < 4) return false;
            var vendors = GetLoadedModuleVendorKeys(hostProc.Identity.ProcessId, hostProc.Identity.StartTimeUtc);
            if (vendors.Count == 0) return false;
            return IsPluginVendorMatch(vendors, subjectPubKey) || IsPluginVendorMatch(vendors, subjectFolderKey);
        }

        private static HashSet<string> GetLoadedModuleVendorKeys(int pid, DateTime startTimeUtc)
        {
            if (pid <= 4) return new HashSet<string>(StringComparer.Ordinal);
            string cacheKey = $"{pid}|{startTimeUtc.Ticks}";
            if (LoadedModuleVendorCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.ScannedUtc < TimeSpan.FromSeconds(60))
            {
                return cached.Vendors;
            }

            var vendors = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using var proc = Process.GetProcessById(pid);
                foreach (ProcessModule mod in proc.Modules)
                {
                    try
                    {
                        string? company = mod.FileVersionInfo?.CompanyName;
                        string key = VendorKey(company);
                        if (key.Length >= 4 && !NonPluginVendorKeys.Contains(key))
                            vendors.Add(key);
                    }
                    catch { }
                }
            }
            catch { }

            if (LoadedModuleVendorCache.Count > 64) LoadedModuleVendorCache.Clear();
            LoadedModuleVendorCache[cacheKey] = (DateTime.UtcNow, vendors);
            return vendors;
        }

        /// <summary>
        /// True when a component belongs to a plugin ecosystem, whether or not a host runs right now.
        /// Its startup configuration is never changed automatically.
        /// </summary>
        public bool IsPluginDependencyComponent(HostDependencySubject subject)
        {
            if (IsDisposableBackgroundRole(subject)) return false;
            if (IsInPluginDirectory(subject.BinaryPath)) return true;

            const CreativeHost all = AdobeVideoHosts | CreativeHost.Photoshop | CreativeHost.DaVinciResolve | CreativeHost.Blender;
            if (MatchesPluginEcosystem(subject, all)) return true;

            return CreativeHostExecutables.Select(h => h.Host).Distinct()
                .Any(h => MatchesInstalledPluginVendor(subject, h, string.Empty));
        }

        private static bool IsDisposableBackgroundRole(HostDependencySubject s)
        {
            string name = NormalizeName(s.Name);
            string exe = NormalizeName(Path.GetFileName(s.BinaryPath));
            foreach (string candidate in new[] { name, exe })
            {
                if (candidate.Length == 0) continue;
                if (IsStrictUpdaterOrTelemetryName(candidate) ||
                    candidate.Contains("crashhandler", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Contains("crashpad", StringComparison.OrdinalIgnoreCase) ||
                    candidate.Contains("crashreport", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool MatchesPluginEcosystem(HostDependencySubject s, CreativeHost host)
        {
            string publisherKey = VendorKey(s.Publisher);
            string haystack = string.Join("|", new[] { s.Name, s.Publisher, s.ProductName, s.BinaryPath }.Select(Compact));
            return PluginEcosystems.Any(e =>
                (e.Hosts & host) != 0 &&
                (e.Tokens.Any(t => haystack.Contains(t, StringComparison.Ordinal)) || e.ExactPublishers.Contains(publisherKey)));
        }

        private bool MatchesInstalledPluginVendor(HostDependencySubject s, CreativeHost host, string hostDir)
        {
            var vendors = PluginVendorInventoryOverrideForTests != null
                ? PluginVendorInventoryOverrideForTests(host).Select(VendorKey).ToHashSet(StringComparer.Ordinal)
                : GetInstalledPluginVendors(host, hostDir);
            if (vendors.Count == 0) return false;

            return IsPluginVendorMatch(vendors, VendorKey(s.Publisher)) ||
                   IsPluginVendorMatch(vendors, VendorKey(VendorFolderOf(s.BinaryPath)));
        }

        private static bool IsPluginVendorMatch(HashSet<string> vendors, string key) =>
            key.Length >= 4 && !NonPluginVendorKeys.Contains(key) && vendors.Contains(key);

        private static bool IsUnderDirectory(string path, string directory) =>
            path.StartsWith(directory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        private static bool IsInPluginDirectory(string text) =>
            text.Contains(@"\Adobe\Common\Plug-ins\", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(@"\Adobe\Plug-Ins\", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(@"\Adobe\CEP\extensions\", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(@"\Support Files\Plug-ins\", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(@"\Common Files\OFX\Plugins\", StringComparison.OrdinalIgnoreCase) ||
            text.Contains(@"\Fusion\Plugins\", StringComparison.OrdinalIgnoreCase) ||
            (text.Contains(@"\Blender Foundation\", StringComparison.OrdinalIgnoreCase) &&
             text.Contains(@"\addons\", StringComparison.OrdinalIgnoreCase));

        /// <summary>"C:\Program Files\Vendor\..." (or ProgramData / Common Files) -> "Vendor".</summary>
        private static string VendorFolderOf(string path)
        {
            var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 2; i++)
            {
                if (parts[i].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase) ||
                    parts[i].Equals("ProgramData", StringComparison.OrdinalIgnoreCase))
                {
                    int v = parts[i + 1].Equals("Common Files", StringComparison.OrdinalIgnoreCase) ? i + 2 : i + 1;
                    return v < parts.Length - 1 ? parts[v] : string.Empty;
                }
            }
            return string.Empty;
        }

        private static string Compact(string value) =>
            new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        private static string VendorKey(string? company)
        {
            if (string.IsNullOrWhiteSpace(company)) return string.Empty;
            var words = new string(company.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !CompanySuffixWords.Contains(w));
            return string.Concat(words);
        }

        private static HashSet<string> GetInstalledPluginVendors(CreativeHost host, string hostDir)
        {
            string key = $"{host}|{hostDir}";
            if (PluginVendorCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.ScannedUtc < TimeSpan.FromMinutes(5))
                return cached.Vendors;

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string commonFiles = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            var roots = new List<string>();

            if ((host & AdobeVideoHosts) != 0)
                roots.Add(Path.Combine(programFiles, "Adobe", "Common", "Plug-ins"));
            if (host == CreativeHost.Photoshop)
                roots.Add(Path.Combine(commonFiles, "Adobe", "Plug-Ins"));
            if (host == CreativeHost.DaVinciResolve)
                roots.Add(Path.Combine(commonFiles, "OFX", "Plugins"));
            if (hostDir.Length > 0 && host != CreativeHost.Blender)
                roots.Add(Path.Combine(hostDir, "Plug-ins"));

            var vendors = new HashSet<string>(StringComparer.Ordinal);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 5 };
            foreach (string root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    var binaries = Directory.EnumerateFiles(root, "*", options)
                        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".aex" or ".prm" or ".8bf" or ".8bi" or ".ofx")
                        .Take(2000);
                    foreach (string file in binaries)
                    {
                        try
                        {
                            string vendor = VendorKey(FileVersionInfo.GetVersionInfo(file).CompanyName);
                            if (vendor.Length >= 4 && !NonPluginVendorKeys.Contains(vendor)) vendors.Add(vendor);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            PluginVendorCache[key] = (DateTime.UtcNow, vendors);
            return vendors;
        }
    }
}
