#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Safety
{
    public enum ProtectedAppCategory
    {
        None = 0,
        CreativeEditing,
        RemoteAccess,
        Media,
        VpnNetwork,
        Gaming,
        LaptopOem,
        PeripheralHardware,
        StreamingBroadcast
    }

    public sealed class ProtectedAppMatchResult
    {
        public static readonly ProtectedAppMatchResult NotProtected = new() { IsProtected = false };

        public bool IsProtected { get; init; }
        public string VendorId { get; init; } = string.Empty;
        public string VendorDisplayName { get; init; } = string.Empty;
        public ProtectedAppCategory Category { get; init; } = ProtectedAppCategory.None;
        public string CategoryLabel { get; init; } = string.Empty;
        public string ClassificationTag { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public bool MonitorAllowed { get; init; } = true;
        public bool OptimizeAllowed { get; init; } = false;
    }

    public sealed class ProtectedVendorProfile
    {
        public string VendorId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public ProtectedAppCategory Category { get; init; }
        public string CategoryLabel { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public bool IsEnabledByDefault { get; init; } = true;
        public HashSet<string> ExactProcessNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public string[] ProcessPrefixes { get; init; } = Array.Empty<string>();
        public HashSet<string> ExactServiceNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public string[] ServicePrefixes { get; init; } = Array.Empty<string>();
        public string[] VerifiedPathTokens { get; init; } = Array.Empty<string>();
        public string[] PublisherTokens { get; init; } = Array.Empty<string>();
        public string[] TaskAndStartupTokens { get; init; } = Array.Empty<string>();
        public string[] AppxPackageTokens { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Unified Protected Application &amp; Service Exclusion Policy for V4 Maximum Performance.
    /// Enforces MONITOR = YES, OPTIMIZE = NO across Processes, Services, Scheduled Tasks,
    /// Startup Entries, and AppX/Background Packages using multi-signal verification
    /// (canonical process/service names, install paths, digital signatures, and parent-child process trees).
    /// </summary>
    public sealed class ProtectedApplicationPolicy
    {
        private static readonly Lazy<ProtectedApplicationPolicy> _instance = new(() => new ProtectedApplicationPolicy());
        public static ProtectedApplicationPolicy Instance => _instance.Value;

        private readonly List<ProtectedVendorProfile> _profiles;
        private readonly ConcurrentDictionary<string, bool> _vendorOverrideStates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ProtectedVendorProfile> _customProtectedApps = new(StringComparer.OrdinalIgnoreCase);

        // Suspicious/temporary folder tokens where spoofed or transient binaries might run.
        // A binary in these folders is NEVER granted path/name-based vendor protection unless digitally signed by the vendor.
        private static readonly string[] UntrustedTempPathTokens =
        {
            @"\appdata\local\temp\",
            @"\windows\temp\",
            @"\temp\",
            @"\tmp\",
            @"\recycle.bin\"
        };

        public ProtectedApplicationPolicy()
        {
            _profiles = BuildDefaultProfiles();
            foreach (var p in _profiles)
            {
                _vendorOverrideStates[p.VendorId] = p.IsEnabledByDefault;
            }
        }

        public IReadOnlyList<ProtectedVendorProfile> Profiles => _profiles;

        /// <summary>
        /// Architecture hook for future advanced settings screen: allows checking or toggling a vendor profile.
        /// Protected by default.
        /// </summary>
        public bool IsVendorProtectionEnabled(string vendorId)
        {
            return !_vendorOverrideStates.TryGetValue(vendorId, out bool enabled) || enabled;
        }

        public void SetVendorProtectionEnabled(string vendorId, bool enabled)
        {
            if (!string.IsNullOrWhiteSpace(vendorId))
            {
                _vendorOverrideStates[vendorId] = enabled;
            }
        }

        public void RegisterCustomProtectedApplication(ProtectedVendorProfile customProfile)
        {
            if (customProfile != null && !string.IsNullOrWhiteSpace(customProfile.VendorId))
            {
                _customProtectedApps[customProfile.VendorId] = customProfile;
                _vendorOverrideStates[customProfile.VendorId] = true;
            }
        }

        private IEnumerable<ProtectedVendorProfile> GetActiveProfiles()
        {
            foreach (var p in _profiles)
            {
                if (IsVendorProtectionEnabled(p.VendorId))
                    yield return p;
            }
            foreach (var custom in _customProtectedApps.Values)
            {
                if (IsVendorProtectionEnabled(custom.VendorId))
                    yield return custom;
            }
        }

        public List<ProtectedApplicationSummaryDto> GetProtectedApplicationsSummary()
        {
            var list = new List<ProtectedApplicationSummaryDto>();
            foreach (var p in GetActiveProfiles())
            {
                list.Add(new ProtectedApplicationSummaryDto
                {
                    VendorId = p.VendorId,
                    DisplayName = p.DisplayName,
                    CategoryLabel = p.CategoryLabel,
                    Description = p.Description,
                    ProtectionStatus = "Protected (Monitor = Yes, Optimize = No)"
                });
            }
            return list;
        }

        // ── 1. Process Evaluation (with Process Tree Propagation) ─────────────

        public bool IsProcessProtected(
            ProcessIdentityDto? proc,
            IReadOnlyDictionary<int, ProcessIdentityDto>? processTree = null)
        {
            return EvaluateProcess(proc, processTree).IsProtected;
        }

        public ProtectedAppMatchResult EvaluateProcess(
            ProcessIdentityDto? proc,
            IReadOnlyDictionary<int, ProcessIdentityDto>? processTree = null)
        {
            if (proc == null || string.IsNullOrWhiteSpace(proc.ProcessName))
                return ProtectedAppMatchResult.NotProtected;

            // Direct evaluation of the process itself
            var directMatch = EvaluateProcessIdentity(
                proc.ProcessName,
                proc.ExecutablePath,
                proc.Publisher,
                proc.IsDigitallySigned,
                proc.ServiceAssociation,
                proc.AppxPackageFamily);

            if (directMatch.IsProtected)
                return directMatch;

            // Parent / Ancestor process tree propagation (protects helper/renderer/encoder/CEF/ffmpeg children)
            // Validates parent start time <= child start time + 2s to prevent PID reuse from falsely propagating protection.
            if (processTree != null && proc.ParentProcessId > 4)
            {
                var currentChild = proc;
                int currentParentId = proc.ParentProcessId;
                int depth = 0;
                var visited = new HashSet<int> { proc.ProcessId };

                while (currentParentId > 4 && depth < 12 && visited.Add(currentParentId))
                {
                    if (processTree.TryGetValue(currentParentId, out var parentProc))
                    {
                        if (!ProcessIdentitySafety.IsVerifiedParentChild(parentProc, currentChild))
                        {
                            break;
                        }

                        var parentMatch = EvaluateProcessIdentity(
                            parentProc.ProcessName,
                            parentProc.ExecutablePath,
                            parentProc.Publisher,
                            parentProc.IsDigitallySigned,
                            parentProc.ServiceAssociation,
                            parentProc.AppxPackageFamily);

                        if (parentMatch.IsProtected)
                        {
                            return new ProtectedAppMatchResult
                            {
                                IsProtected = true,
                                VendorId = parentMatch.VendorId,
                                VendorDisplayName = parentMatch.VendorDisplayName,
                                Category = parentMatch.Category,
                                CategoryLabel = parentMatch.CategoryLabel,
                                ClassificationTag = parentMatch.ClassificationTag,
                                Reason = $"Verified child/helper process of protected {parentMatch.VendorDisplayName} application ({parentProc.ProcessName}, PID {parentProc.ProcessId})."
                            };
                        }

                        currentChild = parentProc;
                        currentParentId = parentProc.ParentProcessId;
                        depth++;
                    }
                    else
                    {
                        break;
                    }
                }
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        public ProtectedAppMatchResult EvaluateProcessIdentity(
            string? processName,
            string? executablePath = null,
            string? publisher = null,
            bool isDigitallySigned = false,
            string? serviceAssociation = null,
            string? appxPackageFamily = null)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return ProtectedAppMatchResult.NotProtected;

            string cleanName = NormalizeProcessName(processName);
            string normPath = NormalizePath(executablePath);
            bool isUntrustedTempPath = IsUntrustedTemporaryPath(normPath);

            foreach (var profile in GetActiveProfiles())
            {
                bool hasVerifiedPublisher = isDigitallySigned && MatchesAnyToken(publisher, profile.PublisherTokens);
                bool hasVerifiedPath = !isUntrustedTempPath && MatchesAnyToken(normPath, profile.VerifiedPathTokens);

                // If the binary is running out of a Temp directory and is NOT digitally signed by the vendor,
                // reject name-only matching to prevent spoofed binaries in temp folders from being protected.
                if (isUntrustedTempPath && !hasVerifiedPublisher)
                {
                    continue;
                }

                // Signal 1: Exact canonical process name
                if (profile.ExactProcessNames.Contains(cleanName))
                {
                    return CreateMatch(profile, "PROTECTED",
                        $"Protected {profile.DisplayName} process ({cleanName}).");
                }

                // Signal 2: Process prefix match (e.g. Lenovo.Modern.ImController.PluginHost.*)
                if (MatchesAnyPrefix(cleanName, profile.ProcessPrefixes))
                {
                    return CreateMatch(profile, "PROTECTED",
                        $"Protected {profile.DisplayName} component ({cleanName}).");
                }

                // Signal 3: Associated service is a protected vendor service
                if (!string.IsNullOrWhiteSpace(serviceAssociation))
                {
                    var services = serviceAssociation.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var svc in services)
                    {
                        string cleanSvc = svc.Trim();
                        if (profile.ExactServiceNames.Contains(cleanSvc) || MatchesAnyPrefix(cleanSvc, profile.ServicePrefixes))
                        {
                            return CreateMatch(profile, "PROTECTED_SERVICE",
                                $"Hosts protected {profile.DisplayName} service ({cleanSvc}).");
                        }
                    }
                }

                // Signal 4: Verified vendor install directory (e.g. \Program Files\Adobe\, \Program Files\Topaz Labs LLC\)
                if (hasVerifiedPath)
                {
                    return CreateMatch(profile, "PROTECTED",
                        $"Verified {profile.DisplayName} installation path ({executablePath}).");
                }

                // Signal 5: Verified digital signature publisher
                if (hasVerifiedPublisher)
                {
                    return CreateMatch(profile, "PROTECTED",
                        $"Digitally signed by protected vendor {profile.DisplayName} ({publisher}).");
                }

                // Signal 6: AppX package family match
                if (!string.IsNullOrWhiteSpace(appxPackageFamily) && MatchesAnyToken(appxPackageFamily, profile.AppxPackageTokens))
                {
                    return CreateMatch(profile, "PROTECTED",
                        $"Belongs to protected {profile.DisplayName} package ({appxPackageFamily}).");
                }
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        // ── 2. Service Evaluation ─────────────────────────────────────────────

        public bool IsServiceProtected(string? serviceName, string? displayName = null, string? binaryPath = null, string? publisher = null)
        {
            return EvaluateService(serviceName, displayName, binaryPath, publisher).IsProtected;
        }

        /// <summary>
        /// Categories whose services are never governed by ANY engine (not even the AI Process Killer's
        /// closed-application governance): remote access, laptop/OEM hardware controls, peripheral
        /// software and capture/streaming hardware.
        /// </summary>
        public static bool IsNeverGovernableCategory(ProtectedAppCategory category) =>
            category is ProtectedAppCategory.RemoteAccess
                or ProtectedAppCategory.LaptopOem
                or ProtectedAppCategory.PeripheralHardware
                or ProtectedAppCategory.StreamingBroadcast;

        /// <summary>Test seam: replaces the detected system manufacturer (e.g. "LENOVO").</summary>
        public static string? OemManufacturerOverrideForTests { get; set; }

        /// <summary>Test seam: replaces the connected USB vendor-id inventory (e.g. "046D").</summary>
        public static Func<IReadOnlyCollection<string>>? ConnectedPeripheralVendorIdsOverrideForTests { get; set; }

        // USB vendor id -> vendor tokens of peripheral software (mice, keyboards, headsets, mics, audio interfaces).
        private static readonly (string Vid, string[] Tokens)[] PeripheralVendorIds =
        {
            ("046D", new[] { "logitech", "logi" }), ("1532", new[] { "razer" }), ("1B1C", new[] { "corsair" }),
            ("1038", new[] { "steelseries" }), ("0951", new[] { "hyperx", "kingston" }), ("03F0", new[] { "hyperx" }),
            ("0B05", new[] { "asus", "rog" }), ("056A", new[] { "wacom" }), ("1E7D", new[] { "roccat" }),
            ("0B0E", new[] { "jabra" }), ("047F", new[] { "poly", "plantronics" }), ("1395", new[] { "sennheiser" }),
            ("0FD9", new[] { "elgato" }), ("1235", new[] { "focusrite" }), ("194F", new[] { "presonus" }),
            ("0499", new[] { "yamaha" }), ("0582", new[] { "roland" })
        };

        private static readonly object HardwareVendorLock = new();
        private static DateTime _peripheralScanUtc = DateTime.MinValue;
        private static string[] _peripheralTokens = Array.Empty<string>();
        private static string? _oemCacheKey;
        private static string[] _oemTokens = Array.Empty<string>();

        private static string[] GetDetectedOemTokens()
        {
            string? manufacturer = OemManufacturerOverrideForTests;
            if (manufacturer == null)
            {
                try { manufacturer = BiosOptimizer.Core.V4.Environments.EnvironmentDetector.Instance.CurrentInfo.SystemManufacturer; }
                catch { manufacturer = null; }
            }
            lock (HardwareVendorLock)
            {
                if (string.Equals(_oemCacheKey, manufacturer ?? string.Empty, StringComparison.Ordinal)) return _oemTokens;
                _oemCacheKey = manufacturer ?? string.Empty;
                _oemTokens = ResolveOemTokens(manufacturer);
                return _oemTokens;
            }
        }

        private static string[] ResolveOemTokens(string? manufacturer)
        {
            string m = (manufacturer ?? string.Empty).Trim().ToLowerInvariant();
            if (m.Length == 0) return Array.Empty<string>();
            if (m.Contains("lenovo")) return new[] { "lenovo" };
            if (m.Contains("asus")) return new[] { "asus", "armoury", "rog" };
            if (m.Contains("hewlett") || m == "hp" || m.StartsWith("hp ") || m.StartsWith("hp,") || m.Contains("omen"))
                return new[] { "hp inc", "hp, inc", "hewlett-packard", "hp", "omen" };
            if (m.Contains("dell") || m.Contains("alienware")) return new[] { "dell", "alienware" };
            if (m.Contains("acer") || m.Contains("predator")) return new[] { "acer", "predator" };
            if (m.Contains("micro-star") || m.Contains("msi")) return new[] { "micro-star", "msi" };
            if (m.Contains("samsung")) return new[] { "samsung" };
            if (m.Contains("gigabyte") || m.Contains("aorus")) return new[] { "gigabyte", "aorus" };
            if (m.Contains("huawei")) return new[] { "huawei" };
            if (m.Contains("razer")) return new[] { "razer" };
            if (m.Contains("toshiba") || m.Contains("dynabook")) return new[] { "toshiba", "dynabook" };
            if (m.Contains("fujitsu")) return new[] { "fujitsu" };
            // Unknown OEM: first meaningful word is used as the vendor token (fail closed for that vendor's software).
            foreach (var w in m.Split(' ', ',', '.', '-'))
            {
                if (w.Length >= 4 && w is not ("system" or "default" or "microsoft" or "corporation" or "computer" or "technology" or "o.e.m"))
                    return new[] { w };
            }
            return Array.Empty<string>();
        }

        private static string[] GetConnectedPeripheralTokens()
        {
            lock (HardwareVendorLock)
            {
                if (ConnectedPeripheralVendorIdsOverrideForTests == null &&
                    DateTime.UtcNow - _peripheralScanUtc < TimeSpan.FromMinutes(5))
                    return _peripheralTokens;

                IEnumerable<string> vids;
                try
                {
                    if (ConnectedPeripheralVendorIdsOverrideForTests != null)
                    {
                        vids = ConnectedPeripheralVendorIdsOverrideForTests();
                    }
                    else
                    {
                        using var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB", false);
                        vids = usb?.GetSubKeyNames()
                                   .Where(n => n.StartsWith("VID_", StringComparison.OrdinalIgnoreCase) && n.Length >= 8)
                                   .Select(n => n.Substring(4, 4))
                                   .Distinct(StringComparer.OrdinalIgnoreCase)
                                   .ToArray() ?? Array.Empty<string>();
                    }
                }
                catch { vids = Array.Empty<string>(); }

                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var vid in vids)
                    foreach (var entry in PeripheralVendorIds)
                        if (entry.Vid.Equals(vid, StringComparison.OrdinalIgnoreCase))
                            foreach (var t in entry.Tokens) set.Add(t);

                _peripheralTokens = set.ToArray();
                if (ConnectedPeripheralVendorIdsOverrideForTests == null) _peripheralScanUtc = DateTime.UtcNow;
                return _peripheralTokens;
            }
        }

        /// <summary>
        /// Vendor signals (publisher, binary folder, service/display name prefix) for the detected laptop
        /// manufacturer and for vendors of currently connected USB peripherals. Microsoft/Windows-owned
        /// components are never matched here.
        /// </summary>
        private static ProtectedAppMatchResult EvaluateDetectedHardwareVendor(
            string svc, string display, string normPath, string? publisher)
        {
            string pub = (publisher ?? string.Empty).ToLowerInvariant();
            if (pub.Contains("microsoft") || normPath.Contains(@"\windows\") || normPath.Contains(@"\windowsapps\microsoft."))
                return ProtectedAppMatchResult.NotProtected;

            ProtectedAppMatchResult Match(string vendor, ProtectedAppCategory cat, string label, string how) => new()
            {
                IsProtected = true,
                VendorId = $"DETECTED_{vendor.ToUpperInvariant().Replace(' ', '_')}",
                VendorDisplayName = vendor,
                Category = cat,
                CategoryLabel = label,
                ClassificationTag = "PROTECTED_SERVICE",
                Reason = $"Protected {label.ToLowerInvariant()} component of detected hardware vendor '{vendor}' ({how}).",
                MonitorAllowed = true,
                OptimizeAllowed = false
            };

            static bool WordHit(string text, string token)
            {
                for (int i = text.IndexOf(token, StringComparison.Ordinal); i >= 0;
                     i = text.IndexOf(token, i + 1, StringComparison.Ordinal))
                {
                    bool startOk = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
                    int end = i + token.Length;
                    bool endOk = end >= text.Length || !char.IsLetter(text[end]) || token.Length >= 6;
                    if (startOk && endOk) return true;
                }
                return false;
            }

            bool Hits(string token) =>
                (pub.Length > 0 && WordHit(pub, token)) ||
                (normPath.Length > 0 && (normPath.Contains($@"\program files\{token}\") ||
                                         normPath.Contains($@"\program files (x86)\{token}\") ||
                                         normPath.Contains($@"\programdata\{token}\"))) ||
                (token.Length >= 4 && (svc.StartsWith(token, StringComparison.OrdinalIgnoreCase) ||
                                       display.StartsWith(token, StringComparison.OrdinalIgnoreCase)));

            foreach (var t in GetDetectedOemTokens())
                if (Hits(t)) return Match(t, ProtectedAppCategory.LaptopOem, "LAPTOP / OEM", "matches detected system manufacturer");
            foreach (var t in GetConnectedPeripheralTokens())
                if (Hits(t)) return Match(t, ProtectedAppCategory.PeripheralHardware, "PERIPHERAL / HARDWARE", "vendor of a connected USB device");

            return ProtectedAppMatchResult.NotProtected;
        }

        public ProtectedAppMatchResult EvaluateService(string? serviceName, string? displayName = null, string? binaryPath = null, string? publisher = null)
        {
            if (string.IsNullOrWhiteSpace(serviceName) && string.IsNullOrWhiteSpace(displayName))
                return ProtectedAppMatchResult.NotProtected;

            string cleanSvc = (serviceName ?? string.Empty).Trim();
            string cleanDisplay = (displayName ?? string.Empty).Trim();
            string normPath = NormalizePath(binaryPath);
            bool isUntrustedTempPath = IsUntrustedTemporaryPath(normPath);

            foreach (var profile in GetActiveProfiles())
            {
                if (isUntrustedTempPath)
                    continue;

                if (!string.IsNullOrEmpty(cleanSvc))
                {
                    if (profile.ExactServiceNames.Contains(cleanSvc) || MatchesAnyPrefix(cleanSvc, profile.ServicePrefixes))
                    {
                        return CreateMatch(profile, "PROTECTED_SERVICE",
                            $"Protected {profile.DisplayName} background service ({cleanSvc}).");
                    }
                }

                if (!string.IsNullOrEmpty(cleanDisplay))
                {
                    if (profile.ExactServiceNames.Contains(cleanDisplay) || MatchesAnyPrefix(cleanDisplay, profile.ServicePrefixes))
                    {
                        return CreateMatch(profile, "PROTECTED_SERVICE",
                            $"Protected {profile.DisplayName} service ({cleanDisplay}).");
                    }
                }

                if (!string.IsNullOrEmpty(normPath) && MatchesAnyToken(normPath, profile.VerifiedPathTokens))
                {
                    return CreateMatch(profile, "PROTECTED_SERVICE",
                        $"Protected {profile.DisplayName} service binary path ({binaryPath}).");
                }

                if (!string.IsNullOrWhiteSpace(publisher) && MatchesAnyToken(publisher, profile.PublisherTokens))
                {
                    return CreateMatch(profile, "PROTECTED_SERVICE",
                        $"Protected {profile.DisplayName} service signed by vendor ({publisher}).");
                }
            }

            return isUntrustedTempPath
                ? ProtectedAppMatchResult.NotProtected
                : EvaluateDetectedHardwareVendor(cleanSvc, cleanDisplay, normPath, publisher);
        }

        // ── 3. Scheduled Task Evaluation ──────────────────────────────────────

        public bool IsScheduledTaskProtected(string? taskPath, string? taskName = null, string? author = null, string? executeCommand = null)
        {
            return EvaluateScheduledTask(taskPath, taskName, author, executeCommand).IsProtected;
        }

        public ProtectedAppMatchResult EvaluateScheduledTask(
            string? taskPath,
            string? taskName = null,
            string? author = null,
            string? executeCommand = null)
        {
            string combinedTask = $"{taskPath} {taskName}".Trim();
            if (string.IsNullOrWhiteSpace(combinedTask) && string.IsNullOrWhiteSpace(author) && string.IsNullOrWhiteSpace(executeCommand))
                return ProtectedAppMatchResult.NotProtected;

            string normCmd = NormalizePath(executeCommand);

            foreach (var profile in GetActiveProfiles())
            {
                if (MatchesAnyToken(combinedTask, profile.TaskAndStartupTokens))
                {
                    return CreateMatch(profile, "PROTECTED_TASK",
                        $"Protected {profile.DisplayName} scheduled task ({combinedTask}).");
                }

                if (!string.IsNullOrWhiteSpace(author) && MatchesAnyToken(author, profile.PublisherTokens))
                {
                    return CreateMatch(profile, "PROTECTED_TASK",
                        $"Scheduled task authored by protected vendor {profile.DisplayName} ({author}).");
                }

                if (!string.IsNullOrWhiteSpace(normCmd) && !IsUntrustedTemporaryPath(normCmd) &&
                    MatchesAnyToken(normCmd, profile.VerifiedPathTokens))
                {
                    return CreateMatch(profile, "PROTECTED_TASK",
                        $"Scheduled task executes protected {profile.DisplayName} binary ({executeCommand}).");
                }
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        // ── 4. Startup Entry Evaluation ───────────────────────────────────────

        public bool IsStartupEntryProtected(string? entryName, string? command = null, string? publisher = null, string? location = null)
        {
            return EvaluateStartupEntry(entryName, command, publisher, location).IsProtected;
        }

        public ProtectedAppMatchResult EvaluateStartupEntry(
            string? entryName,
            string? command = null,
            string? publisher = null,
            string? location = null)
        {
            if (string.IsNullOrWhiteSpace(entryName) && string.IsNullOrWhiteSpace(command))
                return ProtectedAppMatchResult.NotProtected;

            string cleanName = (entryName ?? string.Empty).Trim();
            string normCmd = NormalizePath(command);

            // Self-protection: ERROR OPTIMIZER V4 must never disable its own "Start with Windows" entry.
            if (cleanName.Contains("error optimizer", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("error_optimizer", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("biosoptimizer", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("bios optimizer", StringComparison.OrdinalIgnoreCase) ||
                normCmd.Contains("error optimizer", StringComparison.OrdinalIgnoreCase) ||
                normCmd.Contains("error_optimizer", StringComparison.OrdinalIgnoreCase) ||
                normCmd.Contains("biosoptimizer", StringComparison.OrdinalIgnoreCase))
            {
                return BuildSoftwareProtection("SELF_PROTECTION",
                    $"Self-protection invariant: ERROR OPTIMIZER V4 startup entry ({cleanName}) is protected.");
            }

            bool isUntrustedTemp = IsUntrustedTemporaryPath(normCmd);

            foreach (var profile in GetActiveProfiles())
            {
                if (isUntrustedTemp)
                    continue;

                if (!string.IsNullOrEmpty(cleanName) &&
                    (profile.ExactProcessNames.Contains(NormalizeProcessName(cleanName)) ||
                     MatchesAnyToken(cleanName, profile.TaskAndStartupTokens)))
                {
                    return CreateMatch(profile, "PROTECTED_STARTUP",
                        $"Protected {profile.DisplayName} startup component ({cleanName}).");
                }

                if (!string.IsNullOrEmpty(normCmd) && MatchesAnyToken(normCmd, profile.VerifiedPathTokens))
                {
                    return CreateMatch(profile, "PROTECTED_STARTUP",
                        $"Startup entry launches protected {profile.DisplayName} binary ({command}).");
                }

                if (!string.IsNullOrWhiteSpace(publisher) && MatchesAnyToken(publisher, profile.PublisherTokens))
                {
                    return CreateMatch(profile, "PROTECTED_STARTUP",
                        $"Startup entry signed by protected vendor {profile.DisplayName} ({publisher}).");
                }
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        // ── 5. AppX / Background Package Evaluation ──────────────────────────

        public static bool IsProtectedPackage(string packageName) => Instance.IsAppXPackageProtected(packageName);

        public bool IsAppXPackageProtected(string? packageName, string? displayName = null, string? publisher = null)
        {
            return EvaluateAppXPackage(packageName, displayName, publisher).IsProtected;
        }

        public ProtectedAppMatchResult EvaluateAppXPackage(string? packageName, string? displayName = null, string? publisher = null)
        {
            if (string.IsNullOrWhiteSpace(packageName) && string.IsNullOrWhiteSpace(displayName))
                return ProtectedAppMatchResult.NotProtected;

            string combined = $"{packageName} {displayName}".Trim();

            foreach (var profile in GetActiveProfiles())
            {
                if (MatchesAnyToken(combined, profile.AppxPackageTokens))
                {
                    return CreateMatch(profile, "PROTECTED_PACKAGE",
                        $"Protected {profile.DisplayName} package ({packageName ?? displayName}).");
                }

                if (!string.IsNullOrWhiteSpace(publisher) && MatchesAnyToken(publisher, profile.PublisherTokens))
                {
                    return CreateMatch(profile, "PROTECTED_PACKAGE",
                        $"AppX package published by protected vendor {profile.DisplayName}.");
                }
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        // ── 6. Unified Candidate / Identifier Check ───────────────────────────

        public ProtectedAppMatchResult EvaluateCandidate(OptimizationCandidateDto? candidate)
        {
            if (candidate == null)
                return ProtectedAppMatchResult.NotProtected;

            return EvaluateActionTarget(candidate.TargetType, candidate.TargetIdentifier, candidate.DisplayName);
        }

        public ProtectedAppMatchResult EvaluateActionTarget(string? targetType, string? targetIdentifier, string? displayName = null)
        {
            if (string.IsNullOrWhiteSpace(targetIdentifier))
                return ProtectedAppMatchResult.NotProtected;

            string type = (targetType ?? string.Empty).Trim();

            if (type.Equals("Service", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("ServiceStop", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateService(targetIdentifier, displayName);
            }

            if (type.Equals("ScheduledTask", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("Task", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateScheduledTask(targetIdentifier, displayName);
            }

            if (type.Equals("Startup", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("StartupItem", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("StartupEntry", StringComparison.OrdinalIgnoreCase))
            {
                string entryName = targetIdentifier;
                int pipeIdx = targetIdentifier.IndexOf('|');
                if (pipeIdx >= 0 && pipeIdx + 1 < targetIdentifier.Length)
                {
                    entryName = targetIdentifier[(pipeIdx + 1)..];
                }
                return EvaluateStartupEntry(entryName, displayName);
            }

            if (type.Equals("AppXBackground", StringComparison.OrdinalIgnoreCase) ||
                type.Equals("AppX", StringComparison.OrdinalIgnoreCase))
            {
                return EvaluateAppXPackage(targetIdentifier, displayName);
            }

            // Default / Process check: targetIdentifier may be "ProcessName (PID)" or "ProcessName"
            string procName = ExtractProcessNameFromIdentifier(targetIdentifier);
            var procMatch = EvaluateProcessIdentity(procName);
            if (procMatch.IsProtected)
                return procMatch;

            if (!string.IsNullOrWhiteSpace(displayName))
            {
                string displayProc = ExtractProcessNameFromIdentifier(displayName);
                var displayMatch = EvaluateProcessIdentity(displayProc);
                if (displayMatch.IsProtected)
                    return displayMatch;
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        // ── 7. Installed Windows Software Removal Policy (Debloat Center) ────────

        private static readonly string[] AmbiguousOrUnknownTokens =
        {
            "unknown", "(unknown)", "n/a", "none", "null", "undefined", "untitled"
        };

        private static readonly string[] RuntimeAndDependencyTokens =
        {
            "webview2", "edgewebview", "edge webview",
            "visual c++", "vcredist", "microsoft.vclibs", "c++ redistributable", "universal crt",
            "windows desktop runtime", ".net runtime", ".net framework", ".net host", "microsoft.net.native",
            "windowsappruntime", "microsoft.ui.xaml"
        };

        private static readonly string[] SelfAndSecurityTokens =
        {
            "error optimizer", "biosoptimizer", "bios optimizer",
            "windows defender", "microsoft defender", "microsoft.sechealthui", "securityhealth",
            "windows security", "smartscreen", "crowdstrike", "sentinelone", "bitdefender", "kaspersky",
            "malwarebytes", "symantec", "norton", "mcafee", "eset", "sophos", "trend micro",
            "riot vanguard", "easyanticheat", "battleye", "faceit", "ricochet",
            "microsoft.windowsstore", "microsoft.storepurchaseapp", "microsoft.desktopappinstaller",
            "microsoft.shellexperiencehost", "microsoft.startmenuexperiencehost",
            "microsoft.windows.client.core", "microsoft.aad.brokerplugin",
            "microsoft.accountscontrol", "microsoft.asynctextservice", "microsoft.creddialoghost"
        };

        private static readonly string[] SafeguardWarningDriverTokens =
        {
            "nvidia graphics driver", "amd software", "amd adrenalin", "amd chipset",
            "intel(r) graphics", "intel graphics", "intel(r) wireless", "intel(r) wi-fi",
            "intel(r) rapid storage", "realtek high definition audio", "realtek audio",
            "display driver", "audio driver", "network adapter", "storage controller",
            "lenovo vantage", "lenovo system update", "dell command", "dell supportassist",
            "hp support assistant", "armoury crate", "myasus", "msi center"
        };

        /// <summary>
        /// Authoritative Installed Applications removal policy (separate from Debloat optimization catalog).
        /// Protects ONLY: ERROR OPTIMIZER V4 itself, critical Windows servicing/system paths,
        /// essential runtime/framework dependencies required by Windows/EO, security-critical components,
        /// and explicit administrator policy overrides.
        /// Never blanket-protects ordinary Microsoft, OEM, NVIDIA, Intel, Lenovo, or missing-publisher apps.
        /// </summary>
        public ProtectedAppMatchResult EvaluateInstalledSoftwareRemoval(
            string? displayName,
            string? publisher,
            string? installLocation,
            string? uninstallCommand,
            bool isSystemComponent,
            bool isNonRemovableOrFramework,
            bool isAppxPackage,
            string? packageOrProductId = null)
        {
            string cleanName = (displayName ?? string.Empty).Trim();
            string cleanPub = (publisher ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(cleanName) || IsAmbiguousOrUnknown(cleanName))
            {
                return BuildSoftwareProtection("UNKNOWN_IDENTITY", "Protected: missing or ambiguous application identity.");
            }

            string combined = $"{cleanName} {cleanPub} {packageOrProductId}".ToLowerInvariant();
            string normLoc = NormalizePath(installLocation);
            string normUninst = NormalizePath(uninstallCommand);

            // 1. Self-protection: ERROR OPTIMIZER V4 must never uninstall itself through its own UI
            if (cleanName.Contains("error optimizer", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("biosoptimizer", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("bios optimizer", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("{d41a28a1-889b-4923-9d22-ec3619572b20}", StringComparison.OrdinalIgnoreCase) ||
                normLoc.Contains(@"\error optimizer", StringComparison.OrdinalIgnoreCase))
            {
                return BuildSoftwareProtection("SELF_PROTECTION", $"Protected: '{cleanName}' cannot be uninstalled from inside ERROR OPTIMIZER V4.");
            }

            // 2. Explicit administrator custom protection policy
            foreach (var custom in _customProtectedApps.Values)
            {
                if (!IsVendorProtectionEnabled(custom.VendorId)) continue;
                if (MatchesAnyToken(combined, custom.PublisherTokens) ||
                    MatchesAnyToken(normLoc, custom.VerifiedPathTokens) ||
                    MatchesAnyToken(combined, custom.TaskAndStartupTokens) ||
                    (!string.IsNullOrWhiteSpace(packageOrProductId) && MatchesAnyToken(packageOrProductId, custom.AppxPackageTokens)))
                {
                    return BuildSoftwareProtection("ADMIN_POLICY", $"Protected by administrator policy ({custom.DisplayName}): '{cleanName}'.");
                }
            }

            // 3. SystemComponent / NonRemovable / Framework
            if (isSystemComponent || isNonRemovableOrFramework)
            {
                return BuildSoftwareProtection("SYSTEM_COMPONENT", $"Protected: '{cleanName}' is marked SystemComponent / NonRemovable / Framework by Windows.");
            }

            // 4. Critical Windows servicing & core OS installation paths
            if (normLoc.Contains(@"\windows\system32\", StringComparison.Ordinal) ||
                normLoc.Contains(@"\windows\syswow64\", StringComparison.Ordinal) ||
                normLoc.Contains(@"\windows\systemapps\", StringComparison.Ordinal) ||
                normLoc.Contains(@"\windows\servicing\", StringComparison.Ordinal))
            {
                return BuildSoftwareProtection("WINDOWS_SYSTEM_PATH", $"Protected critical Windows servicing/OS path component: '{cleanName}'.");
            }

            if ((normUninst.Contains("dism.exe", StringComparison.Ordinal) ||
                 normUninst.Contains("wusa.exe", StringComparison.Ordinal)) &&
                cleanPub.Contains("microsoft", StringComparison.OrdinalIgnoreCase))
            {
                return BuildSoftwareProtection("WINDOWS_SERVICING_COMPONENT", $"Protected Windows servicing/update component: '{cleanName}'.");
            }

            // 5. Essential Windows runtime/framework dependencies required by apps or EO host
            if (ContainsAnyToken(combined, RuntimeAndDependencyTokens))
            {
                return BuildSoftwareProtection("RUNTIME_DEPENDENCY", $"Protected essential Windows runtime/framework dependency: '{cleanName}'.");
            }

            // 6. Security-critical & core Windows Store identity components
            if (ContainsAnyToken(combined, SelfAndSecurityTokens) ||
                cleanName.StartsWith("Microsoft.Windows.", StringComparison.OrdinalIgnoreCase))
            {
                return BuildSoftwareProtection("SECURITY_COMPONENT", $"Protected security or core Windows component: '{cleanName}'.");
            }

            return ProtectedAppMatchResult.NotProtected;
        }

        /// <summary>
        /// Evaluates optional non-blocking warning layer for drivers / OEM hardware suites shown before uninstall confirmation.
        /// </summary>
        public (bool HasWarning, string WarningMessage) EvaluateInstalledSoftwareSafeguardWarning(
            string? displayName,
            string? publisher,
            string? installSourceType)
        {
            string cleanName = (displayName ?? string.Empty).Trim();
            string combined = $"{cleanName} {publisher}".ToLowerInvariant();
            if (ContainsAnyToken(combined, SafeguardWarningDriverTokens))
            {
                return (true, $"System impact caution: '{cleanName}' provides hardware driver or OEM control features; uninstalling may affect device or display functionality until reinstalled.");
            }
            if (cleanName.Contains("microsoft edge", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "System caution: removing or modifying Microsoft Edge may affect Windows WebView links that open external browser targets.");
            }
            if (!string.IsNullOrWhiteSpace(installSourceType) && installSourceType.Contains("Provisioned", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "Provisioned MSIX package: removal will unprovision the package for the current OS image as well as registered users.");
            }
            return (false, string.Empty);
        }

        private static bool IsAmbiguousOrUnknown(string val)
        {
            string lower = val.Trim().ToLowerInvariant();
            if (lower.Length < 2) return true;
            foreach (var t in AmbiguousOrUnknownTokens)
            {
                if (lower == t) return true;
            }
            return false;
        }

        private static bool ContainsAnyToken(string lowerCombined, string[] tokens)
        {
            foreach (var tok in tokens)
            {
                if (lowerCombined.Contains(tok, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        // ── Dependency propagation (service graph, shared hosts, running processes, loaded modules) ──

        public sealed record ServiceDependencyFact(
            string ServiceName, string DisplayName, string BinaryPath, string Publisher, IReadOnlyList<string> DependsOn);

        /// <summary>
        /// Finds services that are NOT directly matched by a vendor profile but must still be protected because a protected
        /// application relies on them: (1) services a protected service depends on (transitively), (2) services sharing a
        /// non-OS host executable with a protected service, (3) services whose binary lives in the install directory of a
        /// running protected process (or a descendant), and (4) services living in the directory of a module loaded by a
        /// running protected process (plugins, codecs, licensing helpers). Returns serviceName -> reason.
        /// </summary>
        public Dictionary<string, string> FindDependencyProtectedServices(
            IReadOnlyList<ServiceDependencyFact> services,
            IReadOnlyList<ProcessIdentityDto> processes,
            Func<ProcessIdentityDto, IReadOnlyList<string>>? loadedModulesProvider = null)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (services == null || services.Count == 0) return result;

            var byName = new Dictionary<string, ServiceDependencyFact>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in services) byName.TryAdd(s.ServiceName, s);

            var seeds = services
                .Where(s => EvaluateService(s.ServiceName, s.DisplayName, s.BinaryPath, s.Publisher).IsProtected)
                .ToList();
            var seedNames = new HashSet<string>(seeds.Select(s => s.ServiceName), StringComparer.OrdinalIgnoreCase);

            // 1. Required (transitive) dependencies of protected services
            var queue = new Queue<ServiceDependencyFact>(seeds);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (queue.Count > 0)
            {
                var owner = queue.Dequeue();
                if (!visited.Add(owner.ServiceName)) continue;
                foreach (var dep in owner.DependsOn ?? Array.Empty<string>())
                {
                    if (!byName.TryGetValue(dep, out var depSvc)) continue;
                    if (!seedNames.Contains(depSvc.ServiceName))
                        result.TryAdd(depSvc.ServiceName, $"Required dependency of protected service '{owner.ServiceName}'.");
                    queue.Enqueue(depSvc);
                }
            }

            // 2. Shared (non-OS) service host executable with a protected service
            var protectedExes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in seeds)
            {
                string exe = NormalizePath(ExtractExecutablePath(s.BinaryPath));
                if (exe.Length > 0 && !IsSharedOsHost(exe)) protectedExes.TryAdd(exe, s.ServiceName);
            }
            foreach (var s in services)
            {
                if (seedNames.Contains(s.ServiceName)) continue;
                string exe = NormalizePath(ExtractExecutablePath(s.BinaryPath));
                if (exe.Length > 0 && protectedExes.TryGetValue(exe, out var ownerName))
                    result.TryAdd(s.ServiceName, $"Shares its service host executable with protected service '{ownerName}'.");
            }

            // 3 + 4. Running protected processes (process tree) and the modules they have loaded
            if (processes != null && processes.Count > 0)
            {
                var tree = new Dictionary<int, ProcessIdentityDto>();
                foreach (var p in processes) tree.TryAdd(p.ProcessId, p);

                var dirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in processes.Where(p => IsProcessProtected(p, tree)).Take(24))
                {
                    string dir = GetApplicationDirectory(NormalizePath(p.ExecutablePath));
                    if (dir.Length > 0) dirs.TryAdd(dir, $"the install directory of running protected application '{p.ProcessName}'");

                    if (loadedModulesProvider == null) continue;
                    IReadOnlyList<string> modules;
                    try { modules = loadedModulesProvider(p) ?? Array.Empty<string>(); }
                    catch { continue; }
                    foreach (var m in modules)
                    {
                        string mdir = GetApplicationDirectory(NormalizePath(m));
                        if (mdir.Length > 0 && !mdir.Contains(@"\microsoft"))
                            dirs.TryAdd(mdir, $"the directory of a module loaded by running protected application '{p.ProcessName}'");
                    }
                }

                if (dirs.Count > 0)
                {
                    foreach (var s in services)
                    {
                        if (seedNames.Contains(s.ServiceName) || result.ContainsKey(s.ServiceName)) continue;
                        string exe = NormalizePath(ExtractExecutablePath(s.BinaryPath));
                        if (exe.Length == 0) continue;
                        foreach (var kv in dirs)
                        {
                            if (exe.StartsWith(kv.Key + "\\", StringComparison.OrdinalIgnoreCase))
                            {
                                result[s.ServiceName] = $"Service binary resides in {kv.Value}.";
                                break;
                            }
                        }
                    }
                }
            }

            return result;
        }

        private static string ExtractExecutablePath(string? binaryPath)
        {
            if (string.IsNullOrWhiteSpace(binaryPath)) return string.Empty;
            string p = binaryPath.Trim();
            if (p.StartsWith('"'))
            {
                int close = p.IndexOf('"', 1);
                return close > 1 ? p.Substring(1, close - 1) : p.Trim('"');
            }
            int exeIdx = p.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exeIdx > 0 ? p.Substring(0, exeIdx + 4) : p;
        }

        private static bool IsSharedOsHost(string exePath)
        {
            string n = exePath.Replace('/', '\\').ToLowerInvariant();
            return n.EndsWith(@"\svchost.exe") || n.Contains(@"\windows\");
        }

        /// <summary>Directory of an executable path when it is an application folder (not OS, not a drive/vendor root).</summary>
        private static string GetApplicationDirectory(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return string.Empty;
            int slash = normalizedPath.LastIndexOf('\\');
            if (slash <= 0) return string.Empty;
            string dir = normalizedPath.Substring(0, slash);
            if (dir.Contains(@"\windows\") || dir.EndsWith(@"\windows") || IsUntrustedTemporaryPath(dir + "\\")) return string.Empty;
            string[] parts = dir.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            // "c:\program files\vendor" has 3 parts (drive + 2); "c:\program files" has 2 and is a shared root.
            return parts.Length >= 3 ? dir : string.Empty;
        }

        private static ProtectedAppMatchResult BuildSoftwareProtection(string tag, string reason) => new()
        {
            IsProtected = true,
            VendorId = tag,
            VendorDisplayName = "System & Dependency Shield",
            Category = ProtectedAppCategory.None,
            CategoryLabel = "PROTECTED COMPONENT",
            ClassificationTag = tag,
            Reason = reason,
            MonitorAllowed = true,
            OptimizeAllowed = false
        };

        // ── Helpers ───────────────────────────────────────────────────────────

        private static ProtectedAppMatchResult CreateMatch(ProtectedVendorProfile profile, string classificationTag, string reason)
        {
            return new ProtectedAppMatchResult
            {
                IsProtected = true,
                VendorId = profile.VendorId,
                VendorDisplayName = profile.DisplayName,
                Category = profile.Category,
                CategoryLabel = profile.CategoryLabel,
                ClassificationTag = classificationTag,
                Reason = reason,
                MonitorAllowed = true,
                OptimizeAllowed = false
            };
        }

        private static string NormalizeProcessName(string name)
        {
            string trimmed = name.Trim();
            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^4];
            return trimmed;
        }

        private static string ExtractProcessNameFromIdentifier(string identifier)
        {
            string trimmed = identifier.Trim();
            if (trimmed.StartsWith("Process:", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed["Process:".Length..].Trim();

            int parenIdx = trimmed.LastIndexOf('(');
            if (parenIdx > 0 && trimmed.EndsWith(")", StringComparison.Ordinal))
            {
                trimmed = trimmed[..parenIdx].Trim();
            }

            return NormalizeProcessName(trimmed);
        }

        private static string NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            return path.Trim().Replace('/', '\\').ToLowerInvariant();
        }

        private static bool IsUntrustedTemporaryPath(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath))
                return false;

            foreach (var token in UntrustedTempPathTokens)
            {
                if (normalizedPath.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool MatchesAnyToken(string? input, string[] tokens)
        {
            if (string.IsNullOrWhiteSpace(input) || tokens == null || tokens.Length == 0)
                return false;

            foreach (var token in tokens)
            {
                if (!string.IsNullOrEmpty(token) && input.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool MatchesAnyPrefix(string? input, string[] prefixes)
        {
            if (string.IsNullOrWhiteSpace(input) || prefixes == null || prefixes.Length == 0)
                return false;

            foreach (var prefix in prefixes)
            {
                if (!string.IsNullOrEmpty(prefix) && input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static List<ProtectedVendorProfile> BuildDefaultProfiles()
        {
            return new List<ProtectedVendorProfile>
            {
                // 1. Adobe Creative Cloud & Editing Applications
                new ProtectedVendorProfile
                {
                    VendorId = "ADOBE",
                    DisplayName = "Adobe",
                    Category = ProtectedAppCategory.CreativeEditing,
                    CategoryLabel = "CREATIVE / EDITING",
                    Description = "Adobe Premiere Pro, After Effects, Photoshop, Media Encoder, Creative Cloud & licensing/sync services",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Adobe Premiere Pro", "AfterFX", "Photoshop", "Adobe Media Encoder", "AMECommand",
                        "Illustrator", "Adobe Audition", "Lightroom", "LightroomClassic", "Acrobat", "AcroRd32",
                        "Creative Cloud", "Creative Cloud Helper", "Creative Cloud UI Helper",
                        "Adobe Desktop Service", "AdobeIPCBroker", "CCXProcess", "CCLibrary", "CoreSync",
                        "AdobeARM", "AdobeARMHelper", "AdobeUpdateService", "AGMService", "AGSService",
                        "Adobe CEF Helper", "Adobe Crash Processor", "CRWindowsClientService",
                        "dynamiclinkmanager", "ImporterREDServer", "PProHeadless", "TeamProjectsLocalHub",
                        "AdobeNotificationClient", "AdobeGenuineHelper", "AdobeCollabSync", "node_adobe"
                    },
                    ProcessPrefixes = new[]
                    {
                        "Adobe Premiere", "Adobe Media", "Adobe CEF", "Adobe Desktop", "AdobeIPC"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "AdobeARMservice", "AGMService", "AGSService", "AdobeUpdateService",
                        "AdobeGenuineMonitorService", "AdobeGenuineSoftwareIntegrityService",
                        "CCLibrary", "AdobeIPCBroker"
                    },
                    ServicePrefixes = new[]
                    {
                        "AdobeARM", "AdobeUpdate", "AdobeGenuine"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\adobe\",
                        @"\program files (x86)\adobe\",
                        @"\program files\common files\adobe\",
                        @"\program files (x86)\common files\adobe\",
                        @"\appdata\local\adobe\",
                        @"\appdata\roaming\adobe\"
                    },
                    PublisherTokens = new[]
                    {
                        "Adobe Inc", "Adobe Systems"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Adobe Acrobat Update", "AdobeGCInvoker", "AdobeAAMUpdater", "AdobeARM",
                        "Adobe Creative Cloud", "CCXProcess", "AdobeUpdateService", @"\Adobe\"
                    },
                    AppxPackageTokens = new[]
                    {
                        "AdobeSystemsIncorporated", "Adobe.CC", "AdobeNotificationClient", "AcrobatNotificationClient"
                    }
                },

                // 2. Maxon & Red Giant (Cinema 4D, Maxon App, Redshift, ZBrush, Universe, Trapcode, Magic Bullet)
                new ProtectedVendorProfile
                {
                    VendorId = "MAXON_REDGIANT",
                    DisplayName = "Maxon / Red Giant",
                    Category = ProtectedAppCategory.CreativeEditing,
                    CategoryLabel = "CREATIVE / EDITING",
                    Description = "Cinema 4D, Maxon App, Red Giant Service, Universe, Trapcode, Magic Bullet, Redshift & ZBrush",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Cinema 4D", "Cinema4D", "c4dpy", "Maxon App", "MaxonApp", "MaxonAppGui",
                        "Maxon Install Helper", "Redshift", "redshiftBenchmark", "redshiftCmdLine",
                        "ZBrush", "Forger", "Cinebench", "mxnotify",
                        "Red Giant Service", "RedGiantService", "Red Giant Link", "RedGiantLink",
                        "Red Giant Application Manager", "PluralEyes"
                    },
                    ProcessPrefixes = new[]
                    {
                        "Maxon ", "MaxonApp", "Red Giant ", "RedGiant"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Maxon Install Helper", "MaxonAppService", "net.maxon.app.daemon", "RedshiftService",
                        "Red Giant Service", "RedGiantService", "com.redgiant.service"
                    },
                    ServicePrefixes = new[]
                    {
                        "Maxon", "Red Giant", "RedGiant"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\maxon",
                        @"\program files (x86)\maxon",
                        @"\programdata\maxon\",
                        @"\appdata\local\maxon\",
                        @"\program files\red giant",
                        @"\program files (x86)\red giant",
                        @"\programdata\red giant\",
                        @"\appdata\local\red giant\"
                    },
                    PublisherTokens = new[]
                    {
                        "Maxon Computer", "Maxon", "Red Giant"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Maxon", "Red Giant", "RedGiant", "Cinema 4D", "ZBrush"
                    },
                    AppxPackageTokens = new[]
                    {
                        "Maxon", "RedGiant"
                    }
                },

                // 3. Topaz Labs (Topaz Video AI, Photo AI, Gigapixel AI)
                new ProtectedVendorProfile
                {
                    VendorId = "TOPAZ",
                    DisplayName = "Topaz",
                    Category = ProtectedAppCategory.CreativeEditing,
                    CategoryLabel = "CREATIVE / EDITING",
                    Description = "Topaz Video AI, Topaz Photo AI, Topaz Gigapixel AI & active AI model/FFmpeg encoding workers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Topaz Video AI", "Topaz Photo AI", "Topaz Gigapixel AI",
                        "Topaz DeNoise AI", "Topaz Sharpen AI", "Topaz Video Enhance AI",
                        "tvai", "tpai", "tgai"
                    },
                    ProcessPrefixes = new[]
                    {
                        "Topaz Video", "Topaz Photo", "Topaz Gigapixel", "Topaz DeNoise", "Topaz Sharpen"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "TopazVideoAIService", "TopazPhotoAIService"
                    },
                    ServicePrefixes = new[]
                    {
                        "Topaz"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\topaz labs",
                        @"\program files\topaz labs llc",
                        @"\programdata\topaz labs",
                        @"\appdata\local\topaz labs"
                    },
                    PublisherTokens = new[]
                    {
                        "Topaz Labs"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Topaz Labs", "Topaz Video AI", "Topaz Photo AI", "Topaz Gigapixel AI"
                    },
                    AppxPackageTokens = new[]
                    {
                        "TopazLabs"
                    }
                },

                // 4. DaVinci Resolve / Blender / Verified Creative Suites
                new ProtectedVendorProfile
                {
                    VendorId = "CREATIVE_SUITES",
                    DisplayName = "DaVinci Resolve / Creative Suites",
                    Category = ProtectedAppCategory.CreativeEditing,
                    CategoryLabel = "CREATIVE / EDITING",
                    Description = "DaVinci Resolve, Blackmagic Design, Blender, Autodesk Maya/3ds Max, SideFX Houdini & VEGAS Pro",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Resolve", "DaVinci Resolve", "fuscript", "dpdecoder", "BMDPanelDaemon",
                        "DaVinciPanelDaemon", "FairlightStudioUtility", "BlackmagicRawPlayer", "BlackmagicRawSpeedTest",
                        "blender", "blender-launcher", "maya", "mayabatch", "3dsmax", "houdini", "houdinifx",
                        "vegas190", "vegas200", "vegas210", "Nuke", "AvidMediaComposer",
                        "CapCut", "CapCutWin", "VEDetector"
                    },
                    ProcessPrefixes = new[]
                    {
                        "DaVinci", "Blackmagic", "CapCut"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "BMDPanelDaemon", "DaVinciPanelDaemon", "QPSQLServer"
                    },
                    ServicePrefixes = new[]
                    {
                        "Blackmagic", "DaVinci"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\blackmagic design\",
                        @"\program files (x86)\blackmagic design\",
                        @"\program files\blender foundation\",
                        @"\program files\autodesk\",
                        @"\program files\side effects software\",
                        @"\program files\vegas\",
                        @"\appdata\local\capcut\",
                        @"\program files\capcut\"
                    },
                    PublisherTokens = new[]
                    {
                        "Blackmagic Design", "Blender Foundation", "Autodesk", "Side Effects Software"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Blackmagic Design", "DaVinci Resolve", "Blender Foundation"
                    },
                    AppxPackageTokens = new[]
                    {
                        "BlenderFoundation", "BlackmagicDesign"
                    }
                },

                // 5. UltraViewer (Remote Access)
                new ProtectedVendorProfile
                {
                    VendorId = "ULTRAVIEWER",
                    DisplayName = "UltraViewer",
                    Category = ProtectedAppCategory.RemoteAccess,
                    CategoryLabel = "REMOTE ACCESS",
                    Description = "UltraViewer remote desktop session host, service & background connection helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "UltraViewer_Desktop", "UltraViewer_Service", "UltraViewService", "UltraViewer"
                    },
                    ProcessPrefixes = new[]
                    {
                        "UltraViewer", "UltraViewService"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "UltraViewService", "UltraViewer_Service", "UltraViewer"
                    },
                    ServicePrefixes = new[]
                    {
                        "UltraViewer", "UltraViewService"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\ultraviewer\",
                        @"\program files (x86)\ultraviewer\",
                        @"\appdata\local\ultraviewer\"
                    },
                    PublisherTokens = new[]
                    {
                        "DucFabulous", "UltraViewer"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "UltraViewer", "UltraViewService"
                    },
                    AppxPackageTokens = Array.Empty<string>()
                },

                // 6. Spotify (Media & Audio Playback)
                new ProtectedVendorProfile
                {
                    VendorId = "SPOTIFY",
                    DisplayName = "Spotify",
                    Category = ProtectedAppCategory.Media,
                    CategoryLabel = "MEDIA",
                    Description = "Spotify desktop player, CEF playback/UI helpers, audio session & media key handlers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Spotify", "SpotifyWebHelper", "SpotifyMigrator", "SpotifyStartupTask", "SpotifyUpdate"
                    },
                    ProcessPrefixes = new[]
                    {
                        "Spotify"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "SpotifyService"
                    },
                    ServicePrefixes = new[]
                    {
                        "Spotify"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\appdata\roaming\spotify\",
                        @"\appdata\local\spotify\",
                        @"\windowsapps\spotifyab.spotifymusic"
                    },
                    PublisherTokens = new[]
                    {
                        "Spotify AB"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Spotify", "SpotifyWebHelper"
                    },
                    AppxPackageTokens = new[]
                    {
                        "SpotifyAB.SpotifyMusic"
                    }
                },

                // 7. Urban VPN (VPN & Network Tunneling)
                new ProtectedVendorProfile
                {
                    VendorId = "URBAN_VPN",
                    DisplayName = "Urban VPN",
                    Category = ProtectedAppCategory.VpnNetwork,
                    CategoryLabel = "VPN / NETWORK",
                    Description = "Urban VPN client, tunnel service, routing helpers & virtual TAP/Wintun network adapter",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "urban-vpn", "urban-vpn-service", "UrbanVPN", "UrbanVPN-Service", "urban-vpn-gui", "urbanvpn"
                    },
                    ProcessPrefixes = new[]
                    {
                        "urban-vpn", "UrbanVPN"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "UrbanVPN-Service", "urban-vpn-service", "UrbanVPN", "urban-vpn", "UrbanVPNTap", "UrbanVPNWintun"
                    },
                    ServicePrefixes = new[]
                    {
                        "UrbanVPN", "urban-vpn"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\urbanvpn\",
                        @"\program files (x86)\urbanvpn\",
                        @"\program files\urban vpn\",
                        @"\program files (x86)\urban vpn\",
                        @"\appdata\local\urbanvpn\"
                    },
                    PublisherTokens = new[]
                    {
                        "Urban VPN", "Urban Cyber Security"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "UrbanVPN", "Urban VPN", "urban-vpn"
                    },
                    AppxPackageTokens = new[]
                    {
                        "UrbanVPN"
                    }
                },

                // 8. Steam & Gaming Ecosystem
                new ProtectedVendorProfile
                {
                    VendorId = "STEAM",
                    DisplayName = "Steam",
                    Category = ProtectedAppCategory.Gaming,
                    CategoryLabel = "GAMING",
                    Description = "Steam client, Steam Client Service, steamwebhelper, GameOverlayUI, active games & anti-cheat",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "steam", "steamservice", "steamwebhelper", "GameOverlayUI",
                        "steamerrorreporter", "steamerrorreporter64", "streaming_client", "steam_monitor",
                        "EpicGamesLauncher", "EpicWebHelper", "Battle.net", "RiotClientServices",
                        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEDaisy", "vgc", "vgtray",
                        "EAAntiCheat.GameService", "EAAntiCheat.GameServiceLauncher", "FACEITService"
                    },
                    ProcessPrefixes = new[]
                    {
                        "steamwebhelper", "GameOverlayUI", "EasyAntiCheat", "EAAntiCheat"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Steam Client Service", "steamservice", "EasyAntiCheat", "EasyAntiCheat_EOS",
                        "BEService", "vgc", "EAAntiCheatService", "FACEITService"
                    },
                    ServicePrefixes = new[]
                    {
                        "Steam Client", "EasyAntiCheat", "EAAntiCheat"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files (x86)\steam\",
                        @"\program files\steam\",
                        @"\steamlibrary\steamapps\common\"
                    },
                    PublisherTokens = new[]
                    {
                        "Valve Corp", "Valve Corporation"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Steam", "SteamClient"
                    },
                    AppxPackageTokens = new[]
                    {
                        "Valve.Steam"
                    }
                },

                // 9. Lenovo Vantage & OEM Hardware/Thermal/Battery Control
                new ProtectedVendorProfile
                {
                    VendorId = "LENOVO_VANTAGE",
                    DisplayName = "Lenovo Vantage",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "Lenovo Vantage, LenovoVantageService, ImController, AddinHost, thermal/fan/battery & power mode controls",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "LenovoVantage", "LenovoVantageService",
                        "Lenovo.Modern.ImController",
                        "Lenovo.Modern.ImController.PluginHost",
                        "Lenovo.Modern.ImController.PluginHost.Device",
                        "Lenovo.Modern.ImController.PluginHost.CompanionApp",
                        "Lenovo.Modern.ImController.PluginHost.SettingsApp",
                        "Lenovo.Vantage.AddinHost",
                        "Lenovo.Vantage.AddinHost.x86",
                        "Lenovo.Vantage.AddinHost.amd64",
                        "LenovoPowerManagement", "LITSSvc", "LenovoSystemUpdate",
                        "LenovoUtility", "LenovoHotkeys", "UDClientService"
                    },
                    ProcessPrefixes = new[]
                    {
                        "LenovoVantage", "Lenovo.Modern.ImController", "Lenovo.Vantage."
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "LenovoVantageService", "ImControllerService", "Lenovo.Modern.ImController",
                        "LITSSvc", "LenovoFnAndFunctionKeys", "LenovoPowerManagement", "IBMPMSVC", "SUService"
                    },
                    ServicePrefixes = new[]
                    {
                        "LenovoVantage", "Lenovo.Modern.ImController"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\lenovo\",
                        @"\program files (x86)\lenovo\",
                        @"\programdata\lenovo\vantage\",
                        @"\programdata\lenovo\imcontroller\",
                        @"\windowsapps\e046963f.lenovocompanion",
                        @"\windowsapps\e0469640.lenovoutility"
                    },
                    PublisherTokens = new[]
                    {
                        "Lenovo"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        @"\Lenovo\", "LenovoVantage", "Lenovo.Modern.ImController", "ImController", "LenovoCompanion"
                    },
                    AppxPackageTokens = new[]
                    {
                        "E046963F.LenovoCompanion", "E0469640.LenovoUtility", "LenovoCompanion", "LenovoSettings"
                    }
                },

                // 10. Logitech G HUB & Hardware Peripheral Ecosystem (Keyboards, Mice, Headsets, Lightsync, Macros)
                new ProtectedVendorProfile
                {
                    VendorId = "LOGITECH",
                    DisplayName = "Logitech",
                    Category = ProtectedAppCategory.PeripheralHardware,
                    CategoryLabel = "PERIPHERAL / HARDWARE",
                    Description = "Logitech G HUB, Gaming Software, Options+, drivers, peripheral daemons, macros, lighting & device-management services",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "lghub", "lghub_agent", "lghub_system_tray", "lghub_updater",
                        "logioptionsplus", "logioptionsplus_agent", "logioptionsplus_updater", "logioptionsplus_appbroker",
                        "LCore", "LogitechGHub", "LogiBolt", "LogiOptions", "LogiOptionsMgr",
                        "LogiRegistryService", "logi_lamparray_service", "LogitechUpdate",
                        "LogiAnalyticsService", "LogiOptionsPlusAppBroker"
                    },
                    ProcessPrefixes = new[]
                    {
                        "lghub", "logioptions", "Logi", "Logitech"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "LGHUBConfigService", "LogiRegistryService", "logi_lamparray_service",
                        "LogiBoltService", "LogiOptionsPlusService", "LogitechUpdateService",
                        "LogiLampArrayService", "LGHUBAgentService"
                    },
                    ServicePrefixes = new[]
                    {
                        "LGHUB", "Logi", "Logitech"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\lghub\",
                        @"\program files\logitech\",
                        @"\program files (x86)\logitech\",
                        @"\program files\logi\",
                        @"\programdata\lghub\",
                        @"\appdata\local\lghub\",
                        @"\appdata\local\logioptionsplus\",
                        @"\appdata\roaming\logitech\"
                    },
                    PublisherTokens = new[]
                    {
                        "Logitech", "Logitech Inc", "Logitech Europe S.A.", "Logitech Europe SA", "Logitech Inc."
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "LGHUB", "Logitech", "LogiOptionsPlus", "LogiBolt", "LogiRegistryService", @"\Logitech\"
                    },
                    AppxPackageTokens = new[]
                    {
                        "Logitech", "LogiOptions"
                    }
                },

                // 11. Razer Synapse, Chroma & Peripheral Device Ecosystem (Keyboards, Mice, Headsets, Macros, Lighting)
                new ProtectedVendorProfile
                {
                    VendorId = "RAZER",
                    DisplayName = "Razer",
                    Category = ProtectedAppCategory.PeripheralHardware,
                    CategoryLabel = "PERIPHERAL / HARDWARE",
                    Description = "Razer Synapse, Razer Central, Chroma SDK, device-management services, macros, lighting & peripheral drivers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Razer Synapse Service", "Razer Synapse 3", "Razer Synapse",
                        "RazerCentralService", "RazerCentral", "RzActionEngine", "RzSDKServer",
                        "RzChromaStreamServer", "RzChromaSDKHost", "RzChromaAppServer",
                        "RzDeviceEngine", "RazerCortex", "RzGamerSync", "RazerUpdateHelper",
                        "RazerChromaStreamServer", "RzAppEngine", "RazerIngameEngine"
                    },
                    ProcessPrefixes = new[]
                    {
                        "Razer", "Rz"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "Razer Synapse Service", "RazerCentralService", "RzActionEngine", "RzSDKServer",
                        "RzChromaStreamServer", "RzDeviceEngineService", "Razer Chroma Stream Server",
                        "Razer Chroma SDK Server", "Razer Device Engine Service"
                    },
                    ServicePrefixes = new[]
                    {
                        "Razer", "Rz"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\razer\",
                        @"\program files (x86)\razer\",
                        @"\program files (x86)\razer chroma sdk\",
                        @"\programdata\razer\",
                        @"\appdata\local\razer\"
                    },
                    PublisherTokens = new[]
                    {
                        "Razer Inc", "Razer Inc.", "Razer USA Ltd.", "Razer USA Ltd"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "Razer", "RzSynapse", "RazerSynapse", "RazerCentral", "RazerCortex", @"\Razer\"
                    },
                    AppxPackageTokens = new[]
                    {
                        "Razer", "RazerInc"
                    }
                },

                // 9b. ASUS Armoury Crate / ROG / MyASUS (hardware controls, fan/power profiles, firmware helpers)
                new ProtectedVendorProfile
                {
                    VendorId = "ASUS_ARMOURY",
                    DisplayName = "ASUS Armoury Crate / MyASUS",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "Armoury Crate, ROG Live Service, MyASUS, ASUS System Control Interface, AsusCertService, firmware & hardware control helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "ArmouryCrate.UserSessionHelper.Core",
                        "ArmouryCrateControlInterface", "ArmouryCrateSE.Service", "ArmouryCrateSEService",
                        "AsusCertService", "ASUSOptimization", "ASUSSystemAnalysis", "ASUSSystemDiagnosis",
                        "ASUSSwitch", "ASUSSoftwareManager", "ASUSLiveUpdateAgent", "AsusROGLSLService",
                        "LightingService", "MyASUS", "AsusLinkRemote", "ROGLiveService"
                    },
                    ProcessPrefixes = new[] { "ArmouryCrate", "ASUS", "Asus", "ROGLive", "AsusSystem" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "ArmouryCrateControlInterface", "AsusAppService", "AsusCertService", "ASUSOptimization",
                        "ASUSSoftwareManager", "ASUSSwitch", "ASUSSystemAnalysis", "ASUSSystemDiagnosis",
                        "AsusROGLSLService", "ROG Live Service", "LightingService", "ArmouryCrate.Service",
                        "ASUS System Control Interface", "AsusFanControlService", "AsusUpdateCheck"
                    },
                    ServicePrefixes = new[] { "ArmouryCrate", "ASUS", "Asus", "ROG " },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\asus\", @"\program files (x86)\asus\", @"\programdata\asus\",
                        @"\windows\system32\drivers\asus", @"\windowsapps\b9eced6f.armourycrate",
                        @"\windowsapps\b9eced6f.myasus", @"\windowsapps\b9eced6f.asuspcassistant"
                    },
                    PublisherTokens = new[] { "ASUSTeK", "ASUS", "ASUSTek Computer" },
                    TaskAndStartupTokens = new[] { "ASUS", "ArmouryCrate", "ROG", @"\ASUS\", "MyASUS" },
                    AppxPackageTokens = new[] { "B9ECED6F.ArmouryCrate", "B9ECED6F.MyASUS", "ASUSPCAssistant", "ASUSTeK" }
                },

                // 9c. HP OMEN Gaming Hub / HP Support & System Event utilities
                new ProtectedVendorProfile
                {
                    VendorId = "HP_OMEN",
                    DisplayName = "HP OMEN Gaming Hub / HP Utilities",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "OMEN Gaming Hub, HP System Event Utility, HP Support Assistant, HP Smart Sense, thermal/fan/power controls & firmware helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "OmenCommandCenterBackground", "OMEN Gaming Hub", "OmenHsaService", "OmenCap", "HPSystemEventUtilityHost",
                        "HPSystemEventUtility", "HPSupportAssistant", "HPSmart", "HPAppHelperCap", "HPDiagsCap",
                        "HPNetworkCap", "HPSysInfoCap", "HPPowerManager", "HPTouchpointAnalyticsService", "HPOneAgent"
                    },
                    ProcessPrefixes = new[] { "Omen", "OMEN", "HPSystem", "HPSupport", "HPApp", "HPDiag", "HPNetwork", "HPSysInfo", "HPPower" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "HPSystemEventUtilityHost", "HPAppHelperCap", "HPDiagsCap", "HPNetworkCap", "HPSysInfoCap",
                        "HPPowerManager", "HPSupportAssistant", "OmenCap", "OmenHSA", "OmenHsaService",
                        "HPTouchpointAnalyticsService", "HP Comm Recovery", "HPOneAgentService", "hpqwmiex"
                    },
                    ServicePrefixes = new[] { "Omen", "OMEN", "HPSystem", "HPSupport", "HPApp", "HPDiag", "HPNetwork", "HPSysInfo", "HPPower", "HPOne" },
                    VerifiedPathTokens = new[]
                    {
                        // OEM control components only: HP printer/scan tools in \program files\hp\ are NOT hardware controls.
                        // (On a detected HP system the manufacturer-vendor rule additionally protects the whole HP folder.)
                        @"\program files\hp\hp system event", @"\program files\hp\hp support", @"\program files (x86)\hp\hp support",
                        @"\program files\hp\omen", @"\program files\omen", @"\programdata\hp\hpsupport",
                        @"\windowsapps\appup.omencommandcenter", @"\windowsapps\appup.omengaminghub",
                        @"\windowsapps\appup.myhp", @"\windowsapps\appup.hpsystemeventutility"
                    },
                    PublisherTokens = new[] { "OMEN by HP" },
                    TaskAndStartupTokens = new[] { "OMEN", @"\HP\", "HPSystemEventUtility", "HP Support", "HPSupportAssistant" },
                    AppxPackageTokens = new[] { "AD2F1837.OMENCommandCenter", "AD2F1837.HPSystemEventUtility", "AD2F1837.myHP", "AD2F1837.HPSupportAssistant", "AD2F1837" }
                },

                // 9d. Dell SupportAssist / Command | Power Manager / Alienware Command Center
                new ProtectedVendorProfile
                {
                    VendorId = "DELL_OEM",
                    DisplayName = "Dell / Alienware Utilities",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "Dell Command | Update & Power Manager, SupportAssist, Dell Optimizer, Alienware Command Center (AWCC), thermal/battery/firmware helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "DellPowerManagerService", "DellDataVault", "DellTechHub", "DellOptimizer", "DellCommandUpdate",
                        "DellUpdate", "SupportAssistAgent", "SupportAssist", "AWCCService", "AWCC", "AWCCServiceController",
                        "AlienFusionService", "DDVCollectorSvcApi", "DellClientManagementService"
                    },
                    ProcessPrefixes = new[] { "Dell", "SupportAssist", "AWCC", "Alienware", "AlienFusion", "DDV" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "DellPowerManagerService", "DellDataVault", "DellTechHub", "DellOptimizer", "DellClientManagementService",
                        "SupportAssistAgent", "SupportAssistAppService", "AWCCService", "AlienFusionService", "DDVCollectorSvcApi",
                        "DDVDataCollector", "DDVRulesProcessor", "DellHardwareSupport", "Dell Hardware Support"
                    },
                    ServicePrefixes = new[] { "Dell", "SupportAssist", "AWCC", "Alienware", "AlienFusion", "DDV" },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\dell\", @"\program files (x86)\dell\", @"\programdata\dell\",
                        @"\program files\alienware\", @"\windowsapps\dellinc.", @"\windowsapps\dell.alienware"
                    },
                    PublisherTokens = new[] { "Dell Inc", "Dell Technologies", "Dell Products", "Alienware" },
                    TaskAndStartupTokens = new[] { "Dell", "SupportAssist", "Alienware", "AWCC", @"\Dell\" },
                    AppxPackageTokens = new[] { "DellInc.", "DellInc.DellCommandUpdate", "DellInc.DellOptimizer", "DellInc.AlienwareCommandCenter" }
                },

                // 9e. Acer Care Center / PredatorSense / NitroSense
                new ProtectedVendorProfile
                {
                    VendorId = "ACER_OEM",
                    DisplayName = "Acer Care Center / PredatorSense",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "Acer Care Center, Quick Access, PredatorSense, NitroSense, Acer Power Manager, fan/thermal/keyboard-backlight & firmware helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "AcerPowerManager", "AcerQuickAccess", "AcerCareCenter", "AcerCareCenterService", "AcerSystemMonitorService",
                        "PredatorSense", "PredatorService", "NitroSense", "NitroSenseService", "QuickAccessService", "AcerDIAgent",
                        "AcerRegistrationBackgroundTask", "AOPSvc"
                    },
                    ProcessPrefixes = new[] { "Acer", "Predator", "NitroSense", "QuickAccess" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "AcerPowerManager", "AcerQuickAccess", "AcerCCService", "AcerSystemMonitorService", "PredatorService",
                        "NitroSenseService", "QASvc", "AOPSvc", "Acer Care Center Service", "AcerDIAgent", "LiveUpdateSvc"
                    },
                    ServicePrefixes = new[] { "Acer", "Predator", "NitroSense" },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\acer\", @"\program files (x86)\acer\", @"\programdata\acer\", @"\program files\predatorsense\",
                        @"\windowsapps\acercororation.", @"\windowsapps\acerincorporated."
                    },
                    PublisherTokens = new[] { "Acer Incorporated", "Acer Inc", "Acer Group" },
                    TaskAndStartupTokens = new[] { "Acer", "PredatorSense", "NitroSense", @"\Acer\" },
                    AppxPackageTokens = new[] { "AcerIncorporated", "AcerCorporation", "AcerCareCenter", "PredatorSense", "NitroSense" }
                },

                // 9f. MSI Center / Dragon Center / MSI Foundation (hardware controls, fan/power, firmware helpers)
                new ProtectedVendorProfile
                {
                    VendorId = "MSI_CENTER",
                    DisplayName = "MSI Center / Dragon Center",
                    Category = ProtectedAppCategory.LaptopOem,
                    CategoryLabel = "LAPTOP / OEM",
                    Description = "MSI Center, MSI Center Pro, Dragon Center, MSI Foundation Service, MSI SDK, Mystic Light, thermal/fan/power & firmware helpers",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "MSI Center", "MSI Center Pro", "MSICenter", "MSICenterService", "MSI_Central_Service", "MSI.CentralServer",
                        "DragonCenter", "Dragon Center", "DCService", "MSI Foundation Service", "MSIFoundationService",
                        "MSI SDK", "MSI_Companion", "MysticLight", "Mystic_Light", "MSI Dragon Center"
                    },
                    ProcessPrefixes = new[] { "MSI Center", "MSICenter", "MSI_Central", "MSI.Central", "DragonCenter", "MSI Foundation", "MSI SDK", "MSI_Companion", "MysticLight" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "MSI_Central_Service", "MSI Foundation Service", "MSIFoundationService", "MSICenterService", "MSICenter",
                        "DragonCenterService", "DCService", "MSI_Companion_Service", "MSI SDK Service", "MSI_Super_Charger_Service"
                    },
                    ServicePrefixes = new[] { "MSI Center", "MSICenter", "MSI_", "MSI Foundation", "MSI SDK", "DragonCenter", "MysticLight" },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\msi\", @"\program files (x86)\msi\", @"\programdata\msi\",
                        @"\windowsapps\4f9a1f93.msi", @"\windowsapps\msi.centeronline", @"\windowsapps\9426micro-starint"
                    },
                    PublisherTokens = new[] { "Micro-Star International", "MSI Co", "Micro Star" },
                    TaskAndStartupTokens = new[] { "MSI Center", "MSI_", "DragonCenter", "Dragon Center", @"\MSI\", "MSI Foundation" },
                    AppxPackageTokens = new[] { "MSI.CentralServer", "MSI.MSICenter", "9426MICRO-STARINTERNATION", "MSI.DragonCenter" }
                },

                // 11b. Corsair iCUE / SteelSeries GG / HyperX NGENUITY / Wacom / headset & audio-interface software
                new ProtectedVendorProfile
                {
                    VendorId = "PERIPHERAL_VENDORS",
                    DisplayName = "Peripheral & Audio Device Software",
                    Category = ProtectedAppCategory.PeripheralHardware,
                    CategoryLabel = "PERIPHERAL / HARDWARE",
                    Description = "Corsair iCUE, SteelSeries GG, HyperX NGENUITY, ROCCAT Swarm, Wacom, Jabra Direct, Sennheiser, Focusrite & other keyboard/mouse/mic/headset/speaker device services",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "iCUE", "iCUE Launcher", "Corsair.Service", "CorsairService", "CorsairLLAccessService", "CueLLAccessService",
                        "SteelSeriesGG", "SteelSeriesEngine", "SteelSeriesGGClient", "SteelSeriesSonar", "SteelSeriesPrism",
                        "NGENUITY", "HyperXNGenuity", "ROCCAT_Swarm", "SwarmService", "Wacom_Tablet", "WTabletServicePro", "WacomDesktopCenter",
                        "JabraDirect", "JabraPCSuite", "SennheiserSmartControl", "FocusriteControl", "FocusriteControlServer", "NahimicService", "NahimicSvc64"
                    },
                    ProcessPrefixes = new[] { "iCUE", "Corsair", "SteelSeries", "NGENUITY", "HyperX", "Wacom", "Jabra", "Sennheiser", "Focusrite", "Nahimic", "ROCCAT" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "CorsairService", "CorsairLLAccessService", "CueLLAccessService", "Corsair Service",
                        "SteelSeriesGG", "SteelSeriesEngine", "SteelSeries GG Service", "HyperXService", "NGENUITYService",
                        "WTabletServicePro", "WTabletServiceCon", "WacomDesktopCenterService", "JabraDirectService", "FocusriteControlServer",
                        "NahimicService", "SwarmService"
                    },
                    ServicePrefixes = new[] { "Corsair", "SteelSeries", "HyperX", "NGENUITY", "Wacom", "WTabletService", "Jabra", "Sennheiser", "Focusrite", "Nahimic" },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\corsair\", @"\program files (x86)\corsair\", @"\programdata\corsair\",
                        @"\program files\steelseries\", @"\programdata\steelseries\", @"\program files\hyperx\",
                        @"\program files\tablet\wacom\", @"\program files\wacom\", @"\program files (x86)\roccat\",
                        @"\program files\jabra\", @"\program files (x86)\jabra\", @"\program files\sennheiser\",
                        @"\program files\focusrite\", @"\program files\nahimic\"
                    },
                    PublisherTokens = new[]
                    {
                        "Corsair Memory", "SteelSeries", "HyperX", "Wacom Technology", "Jabra", "GN Audio", "Sennheiser", "Focusrite", "Nahimic", "A-Volute", "ROCCAT"
                    },
                    TaskAndStartupTokens = new[] { "iCUE", "Corsair", "SteelSeries", "NGENUITY", "HyperX", "Wacom", "Jabra", "Nahimic" },
                    AppxPackageTokens = new[] { "Corsair", "SteelSeries", "HyperX", "Wacom", "Jabra", "Nahimic" }
                },

                // 11c. Third-party creative plugin, extension and licensing ecosystems that host apps (AE / Premiere / Photoshop / Resolve / Blender / Topaz) depend on
                new ProtectedVendorProfile
                {
                    VendorId = "CREATIVE_PLUGIN_LICENSING",
                    DisplayName = "Creative Plugin Licensing",
                    Category = ProtectedAppCategory.CreativeEditing,
                    CategoryLabel = "CREATIVE / EDITING",
                    Description = "FlexNet / Flexera licensing and Boris FX / Sapphire / Neat Video licensing services. Plugin helper processes themselves are protected dynamically while their host (AE, Premiere, Photoshop, Resolve, Blender) runs.",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "FlexNet Licensing Service", "FNPLicensingService", "FNPLicensingService64", "lmgrd", "rlm",
                        "SapphireLicensing", "NeatVideoLicense"
                    },
                    ProcessPrefixes = new[] { "FNPLicensing" },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "FlexNet Licensing Service", "FlexNet Licensing Service 64", "FNPLicensingService", "FNPLicensingService64",
                        "BorisFXLicensing", "SapphireLicenseService", "NeatVideoLicenseService", "BlackmagicDesktopVideoService"
                    },
                    ServicePrefixes = new[] { "FlexNet", "FNPLicensing", "SapphireLicens" },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\common files\macrovision shared\flexnet",
                        @"\program files (x86)\common files\macrovision shared\flexnet"
                    },
                    PublisherTokens = new[] { "Flexera", "Macrovision" },
                    TaskAndStartupTokens = new[] { "FlexNet" },
                    AppxPackageTokens = Array.Empty<string>()
                },

                // 12. OBS Studio & Broadcasting / Capture Ecosystem (OBS, Streamlabs, Virtual Audio, Elgato)
                new ProtectedVendorProfile
                {
                    VendorId = "STREAMING_BROADCAST",
                    DisplayName = "OBS Studio / Broadcast",
                    Category = ProtectedAppCategory.StreamingBroadcast,
                    CategoryLabel = "STREAMING / BROADCAST",
                    Description = "OBS Studio, Streamlabs, live capture, encoding processes, virtual audio cables & webcam/capture-card services",
                    ExactProcessNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "obs64", "obs32", "obs", "streamlabs obs", "Streamlabs Desktop",
                        "prism live studio", "twitch studio", "vmix64", "vmix",
                        "WaveLink", "WaveLinkServer", "Voicemeeter", "voicemeeter8", "voicemeeterpro",
                        "elgato capture device service", "CameraHub", "Control Center"
                    },
                    ProcessPrefixes = new[]
                    {
                        "obs", "streamlabs", "voicemeeter", "WaveLink"
                    },
                    ExactServiceNames = new(StringComparer.OrdinalIgnoreCase)
                    {
                        "ElgatoCaptureDeviceService", "WaveLinkAudioService"
                    },
                    ServicePrefixes = new[]
                    {
                        "Elgato", "WaveLink"
                    },
                    VerifiedPathTokens = new[]
                    {
                        @"\program files\obs-studio\",
                        @"\program files (x86)\obs-studio\",
                        @"\program files\streamlabs obs\",
                        @"\program files\elgato\",
                        @"\program files (x86)\elgato\",
                        @"\program files\vb\voicemeeter\"
                    },
                    PublisherTokens = new[]
                    {
                        "OBS Project", "Streamlabs", "Elgato Systems", "Corsair Memory, Inc.", "VB-Audio Software"
                    },
                    TaskAndStartupTokens = new[]
                    {
                        "OBS", "Streamlabs", "Voicemeeter", "Elgato"
                    },
                    AppxPackageTokens = Array.Empty<string>()
                }
            };
        }
    }
}
