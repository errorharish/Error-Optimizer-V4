#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Evaluates Windows service ownership, shared service hosting, dependent services, licensing/OEM/driver roles,
    /// and active clients.
    /// Non-negotiable invariant: NEVER recommends terminating a service simply because its associated main GUI
    /// application is closed. Services with uncertain dependencies or shared hosts always fail closed as PROTECTED.
    /// </summary>
    public sealed class ServiceDependencyAnalyzer
    {
        private const uint ServiceWin32ShareProcess = 0x20;

        private static readonly string[] ProtectedServiceRoleTokens =
        {
            "license", "licensing", "flexnet", "pace", "ilok", "codemeter", "wibu",
            "sentinel", "update", "updater", "helper", "telemetry", "sync",
            "cloud", "driver", "audio", "gpu", "overlay", "anticheat", "vanguard"
        };

        public DependencyAnalysisResult AnalyzeService(
            DiscoveredComponentRecord service,
            OwnershipAnalysisResult ownership,
            IReadOnlyList<DiscoveredComponentRecord> allComponents,
            IReadOnlyDictionary<string, OwnershipAnalysisResult> ownershipMap,
            bool allowConfirmedStandaloneCleanup = false)
        {
            if (service.Kind != ComponentKind.Service)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.UnknownOrUncertain,
                    Reason = "Non-service component passed to ServiceDependencyAnalyzer."
                };
            }

            if (!ownership.HasCertainOwnership)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.UnknownOrUncertain,
                    Reason = $"Service '{service.ServiceName}' has unverified ownership — protected by fail-closed policy."
                };
            }

            // 1. Shared svchost processes must never be terminated or blindly modified
            if ((service.ServiceType & ServiceWin32ShareProcess) != 0)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.SharedDependency,
                    Reason = $"Shared host service (Win32ShareProcess 0x20) '{service.ServiceName}' protected."
                };
            }

            // 2. Dependent services or running dependents
            if (service.RunningDependentServices.Count > 0 || service.DependentServices.Count > 0)
            {
                var deps = service.RunningDependentServices.Count > 0 ? service.RunningDependentServices : service.DependentServices;
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.SharedDependency,
                    Reason = $"Service '{service.ServiceName}' has dependent services: {string.Join(", ", deps)}.",
                    RelatedTargets = deps.ToList()
                };
            }

            // 3. Windows trigger-started services are managed by OS triggers
            if (service.IsTriggerStart)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.CriticalInfrastructure,
                    Reason = $"Trigger-start service '{service.ServiceName}' is OS event-governed and protected."
                };
            }

            // 4. Active user client owning application
            if (ownership.IsUserActive)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.ActiveServiceClient,
                    Reason = $"Active client session detected for owning application '{ownership.ApplicationName}'."
                };
            }

            // 5. Licensing / updater / hardware / uncertain third-party service roles
            string meta = string.Join(" ", service.ServiceName, service.DisplayName, service.ExecutablePath, service.ProductName);
            if (ProtectedServiceRoleTokens.Any(t => meta.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.LicensingService,
                    Reason = $"Service '{service.ServiceName}' performs protected licensing, updater, or hardware/sync support role."
                };
            }

            // 6. Core non-negotiable rule: never terminate a service solely because its GUI application is closed!
            if (!allowConfirmedStandaloneCleanup)
            {
                return new DependencyAnalysisResult
                {
                    HasDependencyOrUncertainty = true,
                    Category = ProtectionCategory.ActiveServiceClient,
                    Reason = $"Closed-app protection: background service '{service.ServiceName}' is preserved rather than stopped merely because its GUI app is not open."
                };
            }

            // Only reached when explicitly verified as an isolated, non-shared, non-dependent, explicitly eligible service
            return new DependencyAnalysisResult
            {
                HasDependencyOrUncertainty = false,
                Category = ProtectionCategory.ActiveServiceClient,
                Reason = $"Confirmed standalone unused third-party service '{service.ServiceName}' with zero dependents or active clients."
            };
        }
    }
}
