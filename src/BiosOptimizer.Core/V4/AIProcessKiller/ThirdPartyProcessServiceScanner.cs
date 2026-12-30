#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.V4.Persistent;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public sealed record ScanDiscoveryOutput(
        int TotalScannedCount,
        DeviceHardwareFacts HardwareFacts,
        List<DiscoveredComponentRecord> AllComponents,
        List<DiscoveredComponentRecord> EligibleThirdPartyComponents,
        List<ProtectedComponentRecord> ProtectedComponents);

    /// <summary>
    /// Discovers running Windows processes and active Win32 services, filters out system/driver/GPU/OEM/
    /// security/audio/unknown items via UniversalProtectedComponentDetector, and outputs only verified
    /// third-party components for dependency analysis.
    /// </summary>
    public sealed class ThirdPartyProcessServiceScanner
    {
        private readonly UniversalProtectedComponentDetector _detector;
        private readonly Func<SystemDiscoverySnapshot>? _snapshotOverride;

        public ThirdPartyProcessServiceScanner(
            UniversalProtectedComponentDetector detector,
            Func<SystemDiscoverySnapshot>? snapshotOverride = null)
        {
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
            _snapshotOverride = snapshotOverride;
        }

        public ScanDiscoveryOutput Scan()
        {
            var snap = _snapshotOverride != null
                ? _snapshotOverride()
                : SystemProcessServiceDiscovery.Instance.GetOrCaptureSnapshot(forceRefresh: true);

            var hw = _detector.CaptureHardwareFacts();
            var allComponents = new List<DiscoveredComponentRecord>(snap.Processes.Count + snap.Services.Count);
            var thirdParty = new List<DiscoveredComponentRecord>();
            var protectedList = new List<ProtectedComponentRecord>();

            foreach (var p in snap.Processes)
            {
                var id = p.Identity;
                var rec = new DiscoveredComponentRecord
                {
                    ComponentKey = BuildProcessKey(id.ProcessId, id.StartTimeUtc),
                    Kind = ComponentKind.Process,
                    ProcessId = id.ProcessId,
                    StartTimeUtc = id.StartTimeUtc,
                    SessionId = id.SessionId,
                    ParentProcessId = id.ParentProcessId,
                    ParentProcessName = id.ParentProcessName,
                    Name = id.ProcessName,
                    DisplayName = !string.IsNullOrWhiteSpace(p.FileDescription) ? p.FileDescription : id.ProcessName,
                    Publisher = p.Publisher,
                    ProductName = p.ProductName,
                    SignerSubject = p.SignerSubject,
                    IsSignatureValid = p.IsSignatureValid,
                    ExecutablePath = id.ExecutablePath,
                    IconBase64 = ExtractExeIconBase64(id.ExecutablePath),
                    InstallDirectory = p.InstallDirectory,
                    CommandLine = p.CommandLine,
                    WorkingSetMb = p.WorkingSetMb,
                    HasVisibleWindow = p.HasVisibleWindow,
                    HostedServiceName = p.HostedServiceName,
                    ServiceType = p.HostedServiceType
                };

                allComponents.Add(rec);
                var decision = _detector.Evaluate(rec, hw);
                if (decision.IsProtected)
                {
                    protectedList.Add(new ProtectedComponentRecord
                    {
                        ComponentKey = rec.ComponentKey,
                        Kind = rec.Kind,
                        Name = rec.Name,
                        DisplayName = rec.DisplayName,
                        ProcessId = rec.ProcessId,
                        Publisher = rec.Publisher,
                        ExecutablePath = rec.ExecutablePath,
                        IconBase64 = rec.IconBase64,
                        OwningApplication = ResolveAppLabel(rec),
                        Category = decision.Category,
                        Reason = decision.Reason
                    });
                }
                else
                {
                    thirdParty.Add(rec);
                }
            }

            foreach (var svc in snap.Services.Where(s => s.RunningState == ServiceRunningState.Running))
            {
                var rec = new DiscoveredComponentRecord
                {
                    ComponentKey = BuildServiceKey(svc.ServiceName),
                    Kind = ComponentKind.Service,
                    ProcessId = svc.HostingProcessId,
                    Name = svc.ServiceName,
                    DisplayName = string.IsNullOrWhiteSpace(svc.DisplayName) ? svc.ServiceName : svc.DisplayName,
                    ServiceName = svc.ServiceName,
                    Publisher = svc.Publisher,
                    ProductName = svc.ProductName,
                    SignerSubject = svc.SignerSubject,
                    IsSignatureValid = svc.IsSignatureValid,
                    ExecutablePath = svc.BinaryPath,
                    IconBase64 = ExtractExeIconBase64(svc.BinaryPath),
                    InstallDirectory = svc.InstallDirectory,
                    ServiceType = svc.ServiceType,
                    StartupType = svc.StartupType,
                    RunningState = svc.RunningState,
                    IsTriggerStart = svc.IsTriggerStart,
                    HostingProcessId = svc.HostingProcessId,
                    HostingProcessName = svc.HostingProcessName,
                    DependsOnServices = svc.DependsOnServices.ToList(),
                    DependentServices = svc.DependentServices.ToList(),
                    RunningDependentServices = svc.RunningDependentServices.ToList()
                };

                allComponents.Add(rec);
                var decision = _detector.Evaluate(rec, hw);
                if (decision.IsProtected)
                {
                    protectedList.Add(new ProtectedComponentRecord
                    {
                        ComponentKey = rec.ComponentKey,
                        Kind = rec.Kind,
                        Name = rec.Name,
                        DisplayName = rec.DisplayName,
                        ProcessId = rec.ProcessId,
                        ServiceName = rec.ServiceName,
                        Publisher = rec.Publisher,
                        ExecutablePath = rec.ExecutablePath,
                        IconBase64 = rec.IconBase64,
                        OwningApplication = ResolveAppLabel(rec),
                        Category = decision.Category,
                        Reason = decision.Reason
                    });
                }
                else
                {
                    thirdParty.Add(rec);
                }
            }

            return new ScanDiscoveryOutput(allComponents.Count, hw, allComponents, thirdParty, protectedList);
        }

        public static string BuildProcessKey(int pid, DateTime startUtc)
            => $"PROC:{pid}:{startUtc.Ticks}";

        public static string BuildServiceKey(string serviceName)
            => $"SVC:{serviceName.Trim().ToUpperInvariant()}";

        private static string ResolveAppLabel(DiscoveredComponentRecord rec)
        {
            if (!string.IsNullOrWhiteSpace(rec.ProductName)) return rec.ProductName;
            if (!string.IsNullOrWhiteSpace(rec.Publisher)) return rec.Publisher;
            return rec.Name;
        }

        private static string? ExtractExeIconBase64(string? rawPath)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(rawPath)) return null;
            string trimmed = Environment.ExpandEnvironmentVariables(rawPath.Trim());
            string exePath = trimmed;
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = trimmed.IndexOf('"', 1);
                if (end > 1) exePath = trimmed[1..end];
            }
            else
            {
                int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0) exePath = trimmed[..(exeIdx + 4)];
            }
            exePath = exePath.Trim().Trim('"');
            return BiosOptimizer.Core.Implementations.Startup.WindowsStartupManager.ExtractIconBase64(exePath);
        }
    }
}
