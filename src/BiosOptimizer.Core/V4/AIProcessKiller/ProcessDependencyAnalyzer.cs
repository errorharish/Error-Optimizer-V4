#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Verifies parent/child process trees, plugins, extensions, helpers, licensing daemons,
    /// and shared component dependencies for third-party processes.
    /// Uncertain dependency graphs always fail closed as PROTECTED.
    /// </summary>
    public sealed class ProcessDependencyAnalyzer
    {
        private static readonly string[] LicensingTokens =
        {
            "flexnet", "fnplicensing", "lmgrd", "pacelicenseservices", "ilok",
            "codemeter", "wibu", "hasplms", "sentinel", "adobe_lic", "adobelicensing",
            "activation", "licensemanager", "licensingsvc", "drm", "easyanticheat", "battleye"
        };

        private static readonly string[] PluginOrExtensionTokens =
        {
            "plugin", "extension", "nativemessaging", "cephtmlengine", "bridge",
            "vst", "audioengine", "crashhandler", "cefsharp", "qtwebengine"
        };

        public DependencyAnalysisResult AnalyzeProcess(
            DiscoveredComponentRecord process,
            OwnershipAnalysisResult ownership,
            IReadOnlyList<DiscoveredComponentRecord> allComponents,
            IReadOnlyDictionary<string, OwnershipAnalysisResult> ownershipMap,
            IReadOnlySet<string> protectedKeys)
        {
            if (process.Kind != ComponentKind.Process)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.UnknownOrUncertain,
                    Reason = "Invalid non-process component passed to ProcessDependencyAnalyzer."
                };
            }

            if (!ownership.HasCertainOwnership)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.UnknownOrUncertain,
                    Reason = $"Ownership uncertain: {ownership.ActivityEvidence}"
                };
            }

            if (ownership.IsUserActive)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.ActiveApplication,
                    Reason = ownership.ActivityEvidence
                };
            }

            string meta = string.Join(" ", process.Name, process.DisplayName, process.ExecutablePath, process.CommandLine, process.ProductName);

            // 1. Licensing / DRM / Anti-cheat protection
            if (LicensingTokens.Any(t => meta.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.LicensingService,
                    Reason = $"Licensing/DRM/anti-cheat dependency '{process.Name}' must remain protected."
                };
            }

            // 2. Service-hosting processes are governed exclusively through SCM / ServiceDependencyAnalyzer, never killed directly
            if (!string.IsNullOrWhiteSpace(process.HostedServiceName))
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.SharedDependency,
                    Reason = $"Process hosts Windows service '{process.HostedServiceName}'; governed exclusively by ServiceDependencyAnalyzer."
                };
            }

            // 3. Parent/Child tree checks
            var procByPid = allComponents
                .Where(c => c.Kind == ComponentKind.Process)
                .GroupBy(c => c.ProcessId)
                .ToDictionary(g => g.Key, g => g.First());

            if (process.ParentProcessId > 4 && procByPid.TryGetValue(process.ParentProcessId, out var parent))
            {
                bool parentProtected = protectedKeys.Contains(parent.ComponentKey) ||
                                       (ownershipMap.TryGetValue(parent.ComponentKey, out var parentOwn) && parentOwn.IsUserActive);
                if (parentProtected)
                {
                    return new DependencyAnalysisResult
                    {
                        HasDependencyOrUncertainty = true,
                        Category = ProtectionCategory.ParentChildDependency,
                        Reason = $"Child of active/protected parent '{parent.Name}' (PID {parent.ProcessId}).",
                        RelatedTargets = new List<string> { parent.ComponentKey }
                    };
                }
            }

            foreach (var child in allComponents.Where(c => c.Kind == ComponentKind.Process && c.ParentProcessId == process.ProcessId))
            {
                bool childProtected = protectedKeys.Contains(child.ComponentKey) ||
                                      (ownershipMap.TryGetValue(child.ComponentKey, out var childOwn) && childOwn.IsUserActive);
                if (childProtected)
                {
                    return new DependencyAnalysisResult
                    {
                        HasDependencyOrUncertainty = true,
                        Category = ProtectionCategory.ParentChildDependency,
                        Reason = $"Parent of active/protected child '{child.Name}' (PID {child.ProcessId}).",
                        RelatedTargets = new List<string> { child.ComponentKey }
                    };
                }
            }

            // 4. Plugin / extension / shared helper bound to any active application
            bool anyActiveApp = ownershipMap.Values.Any(o => o.IsUserActive);
            if (anyActiveApp && PluginOrExtensionTokens.Any(t => meta.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.PluginOrExtension,
                    Reason = $"Plugin, extension, or shared helper '{process.Name}' cannot be verified independent of active applications."
                };
            }

            return new DependencyAnalysisResult
            {
                HasDependencyOrUncertainty = false,
                Category = ProtectionCategory.ActiveApplication,
                Reason = $"Confirmed idle, standalone third-party process owned by '{ownership.ApplicationName}' with no active GUI session, parent/child lock, or plugin/licensing dependency."
            };
        }
    }
}
