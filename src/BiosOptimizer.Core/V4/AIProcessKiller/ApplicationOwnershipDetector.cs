#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Safety;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public sealed class ActiveUserSessionFacts
    {
        public int ForegroundPid { get; init; }
        public HashSet<int> ActiveGuiPids { get; init; } = new();
        public HashSet<int> MinimizedPids { get; init; } = new();
        public HashSet<int> TrayPids { get; init; } = new();
    }

    /// <summary>
    /// Identifies the owning application for every discovered third-party process/service
    /// and resolves active user presence (foreground window, visible GUI, minimized window, system tray,
    /// or active sibling process under the same installation directory / application family).
    /// </summary>
    public sealed class ApplicationOwnershipDetector
    {
        private readonly Func<ActiveUserSessionFacts>? _sessionOverride;

        public ApplicationOwnershipDetector(Func<ActiveUserSessionFacts>? sessionOverride = null)
        {
            _sessionOverride = sessionOverride;
        }

        public ActiveUserSessionFacts CaptureSessionFacts()
        {
            if (_sessionOverride != null)
                return _sessionOverride();

            var (gui, min, tray) = SystemProcessServiceDiscovery.CollectLocalSessionWindowAndTrayPids();
            uint fg = InteractiveSessionBridge.GetActiveForegroundPid();
            var bridge = InteractiveSessionBridge.GetActiveSessionState();

            var guiSet = new HashSet<int>(gui);
            var minSet = new HashSet<int>(min);
            var traySet = new HashSet<int>(tray);
            if (bridge != null)
            {
                if (bridge.ActiveGuiPids != null) foreach (int id in bridge.ActiveGuiPids) guiSet.Add(id);
                if (bridge.MinimizedPids != null) foreach (int id in bridge.MinimizedPids) minSet.Add(id);
                if (bridge.TrayPids != null) foreach (int id in bridge.TrayPids) traySet.Add(id);
            }

            return new ActiveUserSessionFacts
            {
                ForegroundPid = (int)fg,
                ActiveGuiPids = guiSet,
                MinimizedPids = minSet,
                TrayPids = traySet
            };
        }

        public Dictionary<string, OwnershipAnalysisResult> AnalyzeOwnership(
            IReadOnlyList<DiscoveredComponentRecord> thirdPartyComponents,
            IReadOnlyList<DiscoveredComponentRecord> allComponents,
            ActiveUserSessionFacts sessionFacts)
        {
            // Collect active app keys from ALL processes with visible/minimized/tray/foreground presence
            var activeAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var c in allComponents.Where(x => x.Kind == ComponentKind.Process))
            {
                bool directlyActive = IsPidActiveInSession(c.ProcessId, c.HasVisibleWindow, sessionFacts);
                if (!directlyActive) continue;

                string appId = BuildAppId(c);
                if (!string.IsNullOrWhiteSpace(appId)) activeAppIds.Add(appId);
                if (!string.IsNullOrWhiteSpace(c.InstallDirectory)) activeInstallDirs.Add(c.InstallDirectory);
            }

            var map = new Dictionary<string, OwnershipAnalysisResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in thirdPartyComponents)
            {
                string appId = BuildAppId(c);
                string appName = ResolveApplicationName(c);
                bool hasCertain = !string.IsNullOrWhiteSpace(c.ExecutablePath) &&
                                  (!string.IsNullOrWhiteSpace(c.Publisher) || !string.IsNullOrWhiteSpace(c.ProductName) || c.IsSignatureValid);

                bool pidActive = c.Kind == ComponentKind.Process && IsPidActiveInSession(c.ProcessId, c.HasVisibleWindow, sessionFacts);
                bool siblingActive = !string.IsNullOrWhiteSpace(appId) && activeAppIds.Contains(appId);
                bool dirActive = IsDirectoryHierarchyActive(c.InstallDirectory, activeInstallDirs);
                bool isProtectedSuite = ProtectedApplicationPolicy.Instance
                    .EvaluateProcessIdentity(c.Name, c.ExecutablePath, c.Publisher, c.IsSignatureValid).IsProtected;

                bool isActive = pidActive || siblingActive || dirActive || isProtectedSuite;
                string evidence = pidActive
                    ? "Active foreground/visible/minimized/tray user window."
                    : siblingActive
                        ? $"Owning application '{appName}' has an active user session."
                        : dirActive
                            ? $"Sibling component in '{c.InstallDirectory}' is currently active."
                            : isProtectedSuite
                                ? $"Protected creative/communication/OEM suite '{appName}'."
                                : hasCertain
                                    ? $"Owning application '{appName}' has no active GUI/tray session."
                                    : "Component publisher/product ownership could not be verified.";

                map[c.ComponentKey] = new OwnershipAnalysisResult
                {
                    ComponentKey = c.ComponentKey,
                    ApplicationId = appId,
                    ApplicationName = appName,
                    InstallDirectory = c.InstallDirectory,
                    HasCertainOwnership = hasCertain,
                    IsUserActive = isActive,
                    ActivityEvidence = evidence
                };
            }

            return map;
        }

        public static bool IsPidActiveInSession(int pid, bool hasVisibleWindow, ActiveUserSessionFacts s) =>
            pid > 0 &&
            (hasVisibleWindow ||
             pid == s.ForegroundPid ||
             s.ActiveGuiPids.Contains(pid) ||
             s.MinimizedPids.Contains(pid) ||
             s.TrayPids.Contains(pid));

        public static string BuildAppId(DiscoveredComponentRecord c)
        {
            if (!string.IsNullOrWhiteSpace(c.ProductName))
                return NormalizeToken(c.ProductName);
            if (!string.IsNullOrWhiteSpace(c.InstallDirectory))
                return c.InstallDirectory.TrimEnd('\\').ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(c.Publisher))
                return $"{NormalizeToken(c.Publisher)}:{NormalizeToken(c.Name)}";
            return NormalizeToken(c.Name);
        }

        public static string ResolveApplicationName(DiscoveredComponentRecord c)
        {
            if (!string.IsNullOrWhiteSpace(c.ProductName)) return c.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(c.Publisher)) return $"{c.Publisher.Trim()} ({c.Name})";
            if (!string.IsNullOrWhiteSpace(c.ExecutablePath)) return Path.GetFileNameWithoutExtension(c.ExecutablePath);
            return c.Name;
        }

        private static bool IsDirectoryHierarchyActive(string installDir, HashSet<string> activeDirs)
        {
            if (string.IsNullOrWhiteSpace(installDir) || activeDirs.Count == 0) return false;
            string norm = installDir.TrimEnd('\\');
            if (IsGenericRootDir(norm)) return false;
            if (activeDirs.Contains(installDir)) return true;

            foreach (var activeDir in activeDirs)
            {
                string normActive = activeDir.TrimEnd('\\');
                if (IsGenericRootDir(normActive)) continue;
                if (norm.StartsWith(normActive + "\\", StringComparison.OrdinalIgnoreCase) ||
                    normActive.StartsWith(norm + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsGenericRootDir(string dir)
        {
            string lower = dir.TrimEnd('\\').ToLowerInvariant();
            return lower.Length <= 3 ||
                   lower.EndsWith(":\\program files") ||
                   lower.EndsWith(":\\program files (x86)") ||
                   lower.EndsWith(":\\programdata") ||
                   lower.EndsWith(":\\users") ||
                   lower.EndsWith(":\\windows");
        }

        private static string NormalizeToken(string s) =>
            new string(s.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }
}
