#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Builds explainable cleanup candidates and protection decisions from live scan discovery,
    /// dynamic hardware/role protection, application ownership, and process/service dependency graphs.
    /// </summary>
    public sealed class AdaptiveCleanupPlanner
    {
        private readonly ThirdPartyProcessServiceScanner _scanner;
        private readonly ApplicationOwnershipDetector _ownershipDetector;
        private readonly ProcessDependencyAnalyzer _processAnalyzer;
        private readonly ServiceDependencyAnalyzer _serviceAnalyzer;

        public AdaptiveCleanupPlanner(
            ThirdPartyProcessServiceScanner scanner,
            ApplicationOwnershipDetector ownershipDetector,
            ProcessDependencyAnalyzer processAnalyzer,
            ServiceDependencyAnalyzer serviceAnalyzer)
        {
            _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
            _ownershipDetector = ownershipDetector ?? throw new ArgumentNullException(nameof(ownershipDetector));
            _processAnalyzer = processAnalyzer ?? throw new ArgumentNullException(nameof(processAnalyzer));
            _serviceAnalyzer = serviceAnalyzer ?? throw new ArgumentNullException(nameof(serviceAnalyzer));
        }

        public AIProcessScanPlan BuildPlan(bool allowConfirmedStandaloneServiceCleanup = false)
        {
            var sw = Stopwatch.StartNew();
            var scan = _scanner.Scan();
            var sessionFacts = _ownershipDetector.CaptureSessionFacts();
            var ownershipMap = _ownershipDetector.AnalyzeOwnership(
                scan.EligibleThirdPartyComponents,
                scan.AllComponents,
                sessionFacts);

            var protectedList = new List<ProtectedComponentRecord>(scan.ProtectedComponents);
            var protectedKeys = new HashSet<string>(protectedList.Select(p => p.ComponentKey), StringComparer.OrdinalIgnoreCase);
            var candidates = new List<CleanupCandidateRecord>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var comp in scan.EligibleThirdPartyComponents)
            {
                if (!seenKeys.Add(comp.ComponentKey))
                    continue;

                var own = ownershipMap.TryGetValue(comp.ComponentKey, out var o)
                    ? o
                    : new OwnershipAnalysisResult
                    {
                        ComponentKey = comp.ComponentKey,
                        ApplicationName = comp.Name,
                        HasCertainOwnership = false
                    };

                DependencyAnalysisResult dep = comp.Kind == ComponentKind.Process
                    ? _processAnalyzer.AnalyzeProcess(comp, own, scan.AllComponents, ownershipMap, protectedKeys)
                    : _serviceAnalyzer.AnalyzeService(comp, own, scan.AllComponents, ownershipMap, allowConfirmedStandaloneServiceCleanup);

                if (dep.HasDependencyOrUncertainty)
                {
                    protectedKeys.Add(comp.ComponentKey);
                    protectedList.Add(BuildProtectedRecord(comp, own, dep));
                }
                else
                {
                    candidates.Add(new CleanupCandidateRecord
                    {
                        ComponentKey = comp.ComponentKey,
                        Kind = comp.Kind,
                        Name = comp.Name,
                        DisplayName = comp.DisplayName,
                        ProcessId = comp.ProcessId,
                        StartTimeUtc = comp.StartTimeUtc,
                        ServiceName = comp.ServiceName,
                        ExecutablePath = comp.ExecutablePath,
                        IconBase64 = comp.IconBase64,
                        Publisher = comp.Publisher,
                        OwningApplication = own.ApplicationName,
                        WorkingSetMb = comp.WorkingSetMb,
                        Reason = dep.Reason,
                        SafetyNotes = "Verified third-party user component with no active GUI session, parent/child dependency, or licensing/plugin tie.",
                        SourceComponent = comp
                    });
                }
            }

            // Fixed-point dependency propagation: ensure parent/child protection propagates regardless of PID enumeration order
            bool promoted;
            do
            {
                promoted = false;
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    var cand = candidates[i];
                    if (cand.Kind != ComponentKind.Process || cand.SourceComponent == null)
                        continue;

                    var own = ownershipMap.TryGetValue(cand.ComponentKey, out var o)
                        ? o
                        : new OwnershipAnalysisResult
                        {
                            ComponentKey = cand.ComponentKey,
                            ApplicationName = cand.OwningApplication,
                            HasCertainOwnership = false
                        };

                    var dep = _processAnalyzer.AnalyzeProcess(cand.SourceComponent, own, scan.AllComponents, ownershipMap, protectedKeys);
                    if (dep.HasDependencyOrUncertainty)
                    {
                        candidates.RemoveAt(i);
                        protectedKeys.Add(cand.ComponentKey);
                        protectedList.Add(BuildProtectedRecord(cand.SourceComponent, own, dep));
                        promoted = true;
                    }
                }
            } while (promoted);

            // Build active application sessions from ALL active non-system user applications
            // (including main GUI apps protected by SafetyKernel window/foreground guards) as well as active third-party helpers.
            var protectedByKey = protectedList.ToDictionary(p => p.ComponentKey, StringComparer.OrdinalIgnoreCase);
            var sessionGroups = new Dictionary<string, List<(DiscoveredComponentRecord Comp, string AppName, string InstallDir)>>(StringComparer.OrdinalIgnoreCase);

            static bool IsInfrastructureSessionExcluded(ProtectionCategory cat) =>
                cat is ProtectionCategory.WindowsSystem
                    or ProtectionCategory.MicrosoftSystem
                    or ProtectionCategory.HardwareDriver
                    or ProtectionCategory.GpuInfrastructure
                    or ProtectionCategory.OemDeviceManagement
                    or ProtectionCategory.SecurityInfrastructure
                    or ProtectionCategory.SelfHost
                    or ProtectionCategory.UnknownOrUncertain;

            foreach (var comp in scan.AllComponents)
            {
                bool isDirectActiveUserWindow = comp.Kind == ComponentKind.Process &&
                    ApplicationOwnershipDetector.IsPidActiveInSession(comp.ProcessId, comp.HasVisibleWindow, sessionFacts);
                bool isOwnershipActive = ownershipMap.TryGetValue(comp.ComponentKey, out var own) && own.IsUserActive;

                if (!isDirectActiveUserWindow && !isOwnershipActive)
                    continue;

                if (protectedByKey.TryGetValue(comp.ComponentKey, out var protRec) &&
                    IsInfrastructureSessionExcluded(protRec.Category))
                {
                    continue;
                }

                string appKey = own != null && !string.IsNullOrWhiteSpace(own.ApplicationId)
                    ? own.ApplicationId
                    : ApplicationOwnershipDetector.BuildAppId(comp);
                string appName = own != null && !string.IsNullOrWhiteSpace(own.ApplicationName)
                    ? own.ApplicationName
                    : ApplicationOwnershipDetector.ResolveApplicationName(comp);
                string installDir = own != null && !string.IsNullOrWhiteSpace(own.InstallDirectory)
                    ? own.InstallDirectory
                    : comp.InstallDirectory;

                if (string.IsNullOrWhiteSpace(appKey)) continue;
                if (!sessionGroups.TryGetValue(appKey, out var list))
                {
                    list = new List<(DiscoveredComponentRecord, string, string)>();
                    sessionGroups[appKey] = list;
                }
                list.Add((comp, appName, installDir));
            }

            var activeSessions = sessionGroups.Select(kvp =>
            {
                var first = kvp.Value[0];
                DateTime earliestStart = kvp.Value
                    .Where(x => x.Comp.StartTimeUtc > DateTime.MinValue)
                    .Select(x => x.Comp.StartTimeUtc)
                    .DefaultIfEmpty(DateTime.UtcNow)
                    .Min();
                string bestInstallDir = kvp.Value
                    .Select(x => x.InstallDir)
                    .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) ?? string.Empty;
                return new ActiveApplicationSessionRecord
                {
                    SessionId = $"session:{kvp.Key}",
                    AppId = kvp.Key,
                    DisplayName = first.AppName,
                    InstallDirectory = bestInstallDir,
                    State = "Active",
                    StartTimeUtc = earliestStart,
                    ProcessIds = kvp.Value.Where(x => x.Comp.Kind == ComponentKind.Process && x.Comp.ProcessId > 0).Select(x => x.Comp.ProcessId).Distinct().ToList(),
                    RequiredProcesses = kvp.Value.Where(x => x.Comp.Kind == ComponentKind.Process).Select(x => x.Comp.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    RequiredServices = kvp.Value.Where(x => x.Comp.Kind == ComponentKind.Service && !string.IsNullOrWhiteSpace(x.Comp.ServiceName)).Select(x => x.Comp.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                };
            }).ToList();

            sw.Stop();
            return new AIProcessScanPlan
            {
                ScannedAtUtc = DateTime.UtcNow,
                DurationMs = sw.ElapsedMilliseconds,
                HardwareFacts = scan.HardwareFacts,
                TotalScannedCount = scan.TotalScannedCount,
                DiscoveredThirdPartyComponents = scan.EligibleThirdPartyComponents,
                ProtectedComponents = protectedList,
                CleanupCandidates = candidates,
                ActiveSessions = activeSessions,
                OwnershipByKey = ownershipMap
            };
        }

        private static ProtectedComponentRecord BuildProtectedRecord(
            DiscoveredComponentRecord comp,
            OwnershipAnalysisResult own,
            DependencyAnalysisResult dep) => new()
        {
            ComponentKey = comp.ComponentKey,
            Kind = comp.Kind,
            Name = comp.Name,
            DisplayName = comp.DisplayName,
            ProcessId = comp.ProcessId,
            ServiceName = comp.ServiceName,
            Publisher = comp.Publisher,
            ExecutablePath = comp.ExecutablePath,
            IconBase64 = comp.IconBase64,
            OwningApplication = own.ApplicationName,
            Category = dep.Category,
            Reason = dep.Reason
        };
    }
}
