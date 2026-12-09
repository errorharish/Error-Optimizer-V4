#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed record OwnershipProtection(DeterministicProcessState State, string Reason);

    /// <summary>
    /// Final fail-closed ownership check for anything the AI Process Killer is about to stop or reconfigure.
    /// It can only withdraw eligibility, never grant it. Order: identity, Windows/driver/hardware vendor,
    /// enabled Windows Startup entries, running user applications. Anything uncertain stays protected.
    /// </summary>
    public sealed partial class BackgroundClassificationEngine
    {
        private static readonly Regex HardwareVendorPattern = new(
            "(?<![A-Za-z0-9])(" +
            string.Join("|", AudioAndHardwareProtectionEngine.HardwareDriverVendors
                .Append("Windows Hardware Compatibility")
                .Select(Regex.Escape)) +
            ")(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] HardwareVendorFolders = { "intel", "nvidia", "nvidia corporation", "amd" };

        // Publishers and folders shared by unrelated products: not evidence that two components belong together.
        private static readonly HashSet<string> SharedPublisherKeys = new(StringComparer.Ordinal)
        {
            "microsoft", "microsoftwindows", "microsoftwindowspublisher", "unknown"
        };

        private static readonly HashSet<string> SharedFolderKeys = new(StringComparer.Ordinal)
        {
            "microsoft", "commonfiles", "common", "shared", "windows", "windowsapps", "temp",
            "packages", "packagecache", "programs"
        };

        private static readonly HashSet<string> SharedExecutableNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "update.exe", "updater.exe", "setup.exe", "launcher.exe", "helper.exe", "service.exe", "agent.exe"
        };

        public OwnershipProtection? FindOwnershipProtection(
            HostDependencySubject subject,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            IReadOnlyList<DetectedApplicationSession> sessions)
        {
            try
            {
                return FindUnverifiableIdentity(subject)
                    ?? FindSystemOrHardwareOwnership(subject)
                    ?? FindStartupOwnership(subject, snapshot)
                    ?? FindActiveApplicationOwnership(subject, snapshot.Processes, sessions);
            }
            catch (Exception ex)
            {
                return new OwnershipProtection(
                    DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                    $"Ownership check failed ({ex.Message}); kept fail-safe.");
            }
        }

        private static OwnershipProtection? FindUnverifiableIdentity(HostDependencySubject s)
        {
            string? problem =
                string.IsNullOrWhiteSpace(s.BinaryPath) || !Path.IsPathRooted(s.BinaryPath) ? "executable path is unknown" :
                string.IsNullOrWhiteSpace(s.Publisher) && string.IsNullOrWhiteSpace(s.SignerSubject) && !s.IsSigned
                    ? "publisher and signature cannot be verified"
                    : null;

            return problem == null
                ? null
                : new OwnershipProtection(DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                    $"Unknown dependency: {problem}; protected.");
        }

        private static OwnershipProtection? FindSystemOrHardwareOwnership(HostDependencySubject s)
        {
            // Defender, Media Player and similar Windows features install outside the Windows directory.
            bool windowsFeature =
                (VendorKey(s.Publisher) == "microsoft" || s.SignerSubject.Contains("Microsoft Windows", StringComparison.OrdinalIgnoreCase)) &&
                s.BinaryPath.Split('\\').Any(part => part.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase));
            if (windowsFeature || IsWindowsPath(s.BinaryPath))
            {
                return new OwnershipProtection(DeterministicProcessState.WINDOWS_SYSTEM_PROTECTED,
                    "Windows component; protected.");
            }

            bool vendorFolder = s.BinaryPath.Split('\\')
                .Any(part => HardwareVendorFolders.Contains(part, StringComparer.OrdinalIgnoreCase));
            if (vendorFolder || HardwareVendorPattern.IsMatch($"{s.Publisher} | {s.SignerSubject}"))
            {
                return new OwnershipProtection(DeterministicProcessState.DRIVER_PROTECTED,
                    "Hardware, driver or device vendor component; protected.");
            }

            return null;
        }

        private static OwnershipProtection? FindStartupOwnership(
            HostDependencySubject s,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot)
        {
            var ancestors = AncestorsOf(s.ProcessId, snapshot.Processes);
            string fileName = Path.GetFileName(s.BinaryPath);
            string name = NormalizeName(s.Name);

            foreach (var entry in snapshot.StartupCandidates)
            {
                if (!entry.OriginalEnabledState) continue;

                // A Windows launcher (rundll32, cmd, ...) says nothing about ownership; its arguments do.
                string exe = IsWindowsPath(entry.ExecutablePath) ? string.Empty : entry.ExecutablePath;
                string commandLine = $"{entry.OriginalConfiguration} {entry.Arguments}";
                string entryName = entry.ValueOrTaskName.Split('\\').LastOrDefault() ?? string.Empty;

                string? evidence =
                    exe.Length > 0 && exe.Equals(s.BinaryPath, StringComparison.OrdinalIgnoreCase) ? "its executable" :
                    exe.Length > 0 && ancestors.Any(a => exe.Equals(a.Identity.ExecutablePath, StringComparison.OrdinalIgnoreCase)) ? "a process it started" :
                    commandLine.Contains(s.BinaryPath, StringComparison.OrdinalIgnoreCase) ? "referenced by its command" :
                    fileName.Length >= 6 && !SharedExecutableNames.Contains(fileName) &&
                        commandLine.Contains(fileName, StringComparison.OrdinalIgnoreCase) ? "referenced by its command" :
                    name.Length >= 4 && NormalizeName(entryName).Equals(name, StringComparison.OrdinalIgnoreCase) ? "same name" :
                    IsSamePackage(s.BinaryPath, entry.PackageFamilyName) ? "same app package" :
                    FindSharedOwnership(s, exe, entry.Publisher, UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(exe));

                if (evidence != null)
                {
                    return new OwnershipProtection(DeterministicProcessState.USER_LAUNCHED_BACKGROUND,
                        $"Belongs to enabled Windows Startup entry '{entryName}' ({evidence}); protected.");
                }
            }

            return null;
        }

        private static OwnershipProtection? FindActiveApplicationOwnership(
            HostDependencySubject s,
            IReadOnlyList<DiscoveredProcessInfo> processes,
            IReadOnlyList<DetectedApplicationSession> sessions)
        {
            var sessionPids = new HashSet<int>(sessions.Where(x => x.IsUserActive).SelectMany(x => x.MemberPids));

            bool IsRunningUserApp(DiscoveredProcessInfo p) =>
                !IsWindowsPath(p.Identity.ExecutablePath) &&
                (sessionPids.Contains(p.Identity.ProcessId) ||
                 p.LaunchProvenance == ProcessLaunchProvenance.USER_INITIATED_LAUNCH ||
                 TryGetCreativeHost(p.Identity.ProcessName, out _, out _));

            static OwnershipProtection Owned(string app, string evidence) => new(
                DeterministicProcessState.REQUIRED_CHILD_PROCESS,
                $"Required by running application '{app}' ({evidence}); protected.");

            var parent = AncestorsOf(s.ProcessId, processes).FirstOrDefault(IsRunningUserApp);
            if (parent != null) return Owned(parent.Identity.ProcessName, "started by it");

            foreach (var p in processes)
            {
                if (p.Identity.ProcessId == s.ProcessId || !IsRunningUserApp(p)) continue;
                string? evidence = FindSharedOwnership(s, p.Identity.ExecutablePath, p.Publisher,
                    UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(p.Identity.ExecutablePath));
                if (evidence != null) return Owned(p.Identity.ProcessName, evidence);
            }

            foreach (var session in sessions)
            {
                if (!session.IsUserActive || IsWindowsPath(session.ExecutablePath)) continue;
                string? evidence = FindSharedOwnership(s, session.ExecutablePath, session.Publisher, session.InstallDirectory);
                if (evidence != null) return Owned(session.ApplicationName, evidence);
            }

            return null;
        }

        /// <summary>Evidence that two binaries are parts of the same product or vendor installation.</summary>
        private static string? FindSharedOwnership(HostDependencySubject s, string ownerPath, string ownerPublisher, string ownerDir)
        {
            if (!string.IsNullOrWhiteSpace(ownerDir) && !IsSharedSystemOrRootDirectory(ownerDir))
            {
                if (IsUnderDirectory(s.BinaryPath, ownerDir)) return "same installation folder";
                if (s.CommandLine.Contains(ownerDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    return "command line references it";
            }

            string folder = VendorRootKey(s.BinaryPath);
            if (folder.Length > 0 && folder == VendorRootKey(ownerPath)) return "same vendor folder";

            string publisher = VendorKey(s.Publisher);
            if (publisher.Length >= 3 && !SharedPublisherKeys.Contains(publisher) && publisher == VendorKey(ownerPublisher))
                return "same publisher";

            return null;
        }

        /// <summary>Product or vendor folder below Program Files, ProgramData or AppData.</summary>
        private static string VendorRootKey(string? path)
        {
            var parts = (path ?? string.Empty).Split('\\', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                int v;
                if (parts[i].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase) ||
                    parts[i].Equals("ProgramData", StringComparison.OrdinalIgnoreCase))
                {
                    v = i + 1;
                    if (v < parts.Length && parts[v].Equals("Common Files", StringComparison.OrdinalIgnoreCase)) v++;
                }
                else if (parts[i].Equals("AppData", StringComparison.OrdinalIgnoreCase))
                {
                    v = i + 2; // skip Local / Roaming / LocalLow
                    if (v < parts.Length && parts[v].Equals("Programs", StringComparison.OrdinalIgnoreCase)) v++;
                }
                else
                {
                    continue;
                }

                if (v >= parts.Length - 1) return string.Empty;
                string key = Compact(parts[v]);
                return SharedFolderKeys.Contains(key) ? string.Empty : key;
            }
            return string.Empty;
        }

        private static List<DiscoveredProcessInfo> AncestorsOf(int processId, IReadOnlyList<DiscoveredProcessInfo> processes)
        {
            var chain = new List<DiscoveredProcessInfo>();
            if (processId <= 4) return chain;

            var byPid = new Dictionary<int, DiscoveredProcessInfo>();
            foreach (var p in processes) byPid[p.Identity.ProcessId] = p;

            var seen = new HashSet<int> { processId };
            byPid.TryGetValue(processId, out var node);
            while (node != null)
            {
                int parentId = node.Identity.ParentProcessId;
                if (parentId <= 4 || !seen.Add(parentId) || !byPid.TryGetValue(parentId, out var parent)) break;
                if (parent.Identity.StartTimeUtc > node.Identity.StartTimeUtc.AddSeconds(2)) break; // recycled PID
                chain.Add(parent);
                node = parent;
            }
            return chain;
        }

        private static bool IsSamePackage(string path, string? packageFamilyName)
        {
            string package = (packageFamilyName ?? string.Empty).Split('_')[0];
            return package.Length > 0 && path.Contains($@"\WindowsApps\{package}_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsWindowsPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return (windows.Length > 0 && IsUnderDirectory(path, windows)) ||
                   path.Contains(@":\Windows\", StringComparison.OrdinalIgnoreCase);
        }
    }
}
