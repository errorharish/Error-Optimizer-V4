#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Xml.Linq;
using BiosOptimizer.Core.V4.Intelligence;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed class DiscoveredProcessInfo
    {
        public ProcessStableIdentity Identity { get; init; } = null!;
        public string Publisher { get; init; } = string.Empty;
        public string FileDescription { get; init; } = string.Empty;
        public string ProductName { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string CommandLine { get; init; } = string.Empty;
        public double WorkingSetMb { get; init; }
        public double CpuPercent { get; init; }
        public bool IsSignedOrHasPublisher { get; init; }
        public bool IsSignatureValid { get; init; }
        public string SignerSubject { get; init; } = string.Empty;
        public bool HasInstallDirInRegistry { get; init; }
        public string? HostedServiceName { get; init; }
        public uint HostedServiceType { get; init; }
        public bool ProcessStartTimeKnown { get; init; } = true;
        public ProcessLaunchProvenance LaunchProvenance { get; internal set; } = ProcessLaunchProvenance.Unknown;
        public string LaunchProvenanceReason { get; internal set; } = string.Empty;
    }

    public sealed class DiscoveredServiceInfo
    {
        public string ServiceName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string BinaryPath { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public bool IsSignatureValid { get; init; }
        public string SignerSubject { get; init; } = string.Empty;
        public string ProductName { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string ServiceAccount { get; init; } = string.Empty;
        public string ServiceGroup { get; init; } = string.Empty;
        public uint ServiceType { get; init; }
        public uint ControlsAccepted { get; init; }
        public uint RawStartType { get; init; }
        public int HostingProcessId { get; init; }
        public string HostingProcessName { get; init; } = string.Empty;
        public ServiceRunningState RunningState { get; init; }
        public ServiceStartupType StartupType { get; init; }
        public bool IsDelayedAutoStart => StartupType == ServiceStartupType.AutomaticDelayedStart;
        public bool IsTriggerStart { get; init; }
        public List<string> DependsOnServices { get; init; } = new();
        public List<string> DependentServices { get; init; } = new();
        public List<string> RunningDependentServices { get; init; } = new();
    }

    /// <summary>
    /// Stage 1 & Stage 2 of the single execution pipeline:
    /// Discovers live Windows processes, Win32 SCM services (with real ServiceType, ControlsAccepted,
    /// StartType, PID, and dependency graph), and third-party startup sources with verified identity metadata.
    /// </summary>
    public sealed class UnifiedDiscoveryAndIdentityEngine
    {
        private static readonly Lazy<UnifiedDiscoveryAndIdentityEngine> _instance =
            new(() => new UnifiedDiscoveryAndIdentityEngine());
        public static UnifiedDiscoveryAndIdentityEngine Instance => _instance.Value;

        private readonly object _snapshotCacheLock = new();
        private DiscoverySnapshot? _cachedSnapshot;
        private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(5);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Pid, long StartTicks), (long ProcTicks, DateTime SampleUtc, double LastCpuPercent)> _cpuSampleCache = new();
        private DateTime _lastCpuPruneUtc = DateTime.UtcNow;

        private readonly object _serviceGraphLock = new();
        private readonly Dictionary<string, (List<string> DependsOn, List<string> Dependents, DateTime CapturedUtc)> _serviceGraphCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ServiceGraphTtl = TimeSpan.FromSeconds(30);

        public DiscoverySnapshot GetOrCaptureSnapshot(bool forceRefresh = false)
        {
            lock (_snapshotCacheLock)
            {
                if (!forceRefresh && _cachedSnapshot != null &&
                    DateTime.UtcNow - _cachedSnapshot.CapturedUtc < SnapshotCacheTtl)
                {
                    return _cachedSnapshot;
                }

                var fresh = CaptureLiveSnapshot();
                _cachedSnapshot = fresh;
                return fresh;
            }
        }

        public sealed record DiscoverySnapshot(
            IReadOnlyList<DiscoveredProcessInfo> Processes,
            IReadOnlyDictionary<int, DiscoveredProcessInfo> ProcessByPid,
            IReadOnlyList<DiscoveredServiceInfo> Services,
            IReadOnlyList<StartupSourceCandidate> StartupCandidates,
            DateTime CapturedUtc);

        /// <summary>
        /// Captures a stable PID+StartTime identity for a single running process.
        /// </summary>
        public static ProcessStableIdentity? CaptureStableIdentity(int pid)
        {
            if (pid <= 4) return null;
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return null;

                bool hasStart = TryGetProcessStartTimeUtc(proc, out DateTime startUtc);
                if (!hasStart) return null;

                string exePath = string.Empty;
                if (BiosOptimizer.Core.V4.Safety.ProcessIdentitySafety.TryResolveExecutablePath(proc.Id, proc, out string resolvedExe, out _, out _))
                {
                    exePath = NormalizeExecutablePath(resolvedExe);
                }
                else
                {
                    try { exePath = NormalizeExecutablePath(proc.MainModule?.FileName); } catch { }
                }

                var (_, hierarchy) = ProcessIntelligenceEngine.BuildRealProcessHierarchy();
                int parentPid = 0;
                string parentName = string.Empty;
                if (hierarchy.TryGetValue(pid, out var pInfo))
                {
                    parentPid = pInfo.ParentPid;
                    parentName = pInfo.ParentName ?? string.Empty;
                }

                return new ProcessStableIdentity(
                    pid,
                    startUtc,
                    proc.ProcessName,
                    exePath,
                    proc.SessionId,
                    parentPid,
                    parentName);
            }
            catch
            {
                return null;
            }
        }

        public DiscoverySnapshot CaptureLiveSnapshot()
        {
            var (_, parentMap) = ProcessIntelligenceEngine.BuildRealProcessHierarchy();
            var rawProcs = Process.GetProcesses();
            var procNameByPid = new Dictionary<int, string>(rawProcs.Length);
            foreach (var p in rawProcs)
            {
                try { if (p.Id > 0) procNameByPid[p.Id] = p.ProcessName; } catch { }
            }

            var services = DiscoverAllServicesInternal(procNameByPid);

            var pidToService = new Dictionary<int, (string Name, uint ServiceType)>();
            foreach (var svc in services)
            {
                if (svc.HostingProcessId > 4 && !pidToService.ContainsKey(svc.HostingProcessId))
                {
                    pidToService[svc.HostingProcessId] = (svc.ServiceName, svc.ServiceType);
                }
            }

            var startupCandidates = DiscoverStartupEntries();
            var startupExeSet = new HashSet<string>(
                startupCandidates.Where(s => !string.IsNullOrWhiteSpace(s.ExecutablePath)).Select(s => s.ExecutablePath),
                StringComparer.OrdinalIgnoreCase);

            var procList = new List<DiscoveredProcessInfo>();
            var procByPid = new Dictionary<int, DiscoveredProcessInfo>();
            DateTime nowUtc = DateTime.UtcNow;
            var liveCpuKeys = new HashSet<(int, long)>();
            var monitor = ProcessLifecycleMonitor.Instance;

            foreach (var p in rawProcs)
            {
                try
                {
                    if (p.Id <= 4) continue;

                    bool hasStartTime = TryGetProcessStartTimeUtc(p, out DateTime startUtc);
                    if (!hasStartTime)
                        startUtc = DateTime.MinValue;

                    string exePath = string.Empty;
                    if (BiosOptimizer.Core.V4.Safety.ProcessIdentitySafety.TryResolveExecutablePath(p.Id, p, out string resolvedExe, out _, out _))
                    {
                        exePath = NormalizeExecutablePath(resolvedExe);
                    }
                    else
                    {
                        try { exePath = NormalizeExecutablePath(p.MainModule?.FileName); } catch { }
                    }

                    double wsMb = 0;
                    try { wsMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1); } catch { }

                    double cpuPercent = hasStartTime ? SampleProcessCpuPercent(p, startUtc, nowUtc, liveCpuKeys) : 0;

                    string cmdLine = string.Empty;
                    if (p.SessionId > 0 || !string.IsNullOrEmpty(exePath))
                    {
                        cmdLine = TryReadProcessCommandLine(p.Id);
                    }

                    var binId = InspectBinaryIdentity(exePath);
                    string publisher = binId.Publisher;
                    string desc = binId.FileDescription;
                    string prod = binId.ProductName;
                    bool hasPub = !string.IsNullOrWhiteSpace(publisher) || binId.IsSignatureValid;

                    int parentPid = 0;
                    string parentName = string.Empty;
                    if (parentMap.TryGetValue(p.Id, out var pNode))
                    {
                        parentPid = pNode.ParentPid;
                        parentName = pNode.ParentName ?? string.Empty;
                    }

                    pidToService.TryGetValue(p.Id, out var svcHost);

                    var provenance = monitor.ClassifyLaunchProvenance(
                        p.Id,
                        parentPid,
                        p.ProcessName,
                        parentName,
                        exePath,
                        cmdLine,
                        p.SessionId,
                        startUtc,
                        hasStartTime,
                        isExplicitUserLaunched: false,
                        hasVisibleUserWindow: !string.IsNullOrWhiteSpace(p.MainWindowTitle),
                        isKnownStartupRegistration: !string.IsNullOrEmpty(exePath) && startupExeSet.Contains(exePath),
                        out string provReason);

                    var stable = new ProcessStableIdentity(
                        p.Id,
                        startUtc,
                        p.ProcessName,
                        exePath,
                        p.SessionId,
                        parentPid,
                        parentName);

                    var item = new DiscoveredProcessInfo
                    {
                        Identity = stable,
                        Publisher = publisher,
                        FileDescription = desc,
                        ProductName = prod,
                        InstallDirectory = ExtractInstallDir(exePath),
                        CommandLine = cmdLine,
                        WorkingSetMb = wsMb,
                        CpuPercent = cpuPercent,
                        IsSignedOrHasPublisher = hasPub,
                        IsSignatureValid = binId.IsSignatureValid,
                        SignerSubject = binId.SignerSubject,
                        HasInstallDirInRegistry = !string.IsNullOrEmpty(exePath) && !string.IsNullOrEmpty(publisher),
                        HostedServiceName = svcHost.Name,
                        HostedServiceType = svcHost.ServiceType,
                        ProcessStartTimeKnown = hasStartTime,
                        LaunchProvenance = provenance,
                        LaunchProvenanceReason = provReason
                    };

                    procList.Add(item);
                    procByPid[p.Id] = item;
                }
                catch { }
                finally { p.Dispose(); }
            }

            // Propagate snapshot-level parent launch provenance to pre-existing child processes
            // (e.g., crashpad_handler spawned by an AUTOMATIC_BACKGROUND_LAUNCH launcher prior to service start).
            bool provChanged = true;
            for (int depth = 0; provChanged && depth < 8; depth++)
            {
                provChanged = false;
                for (int i = 0; i < procList.Count; i++)
                {
                    var child = procList[i];
                    if (child.LaunchProvenance != ProcessLaunchProvenance.Unknown ||
                        child.Identity.ParentProcessId <= 4)
                    {
                        continue;
                    }

                    if (!procByPid.TryGetValue(child.Identity.ParentProcessId, out var parent) ||
                        parent.LaunchProvenance == ProcessLaunchProvenance.Unknown)
                    {
                        continue;
                    }

                    bool startOrderValid = !child.ProcessStartTimeKnown || !parent.ProcessStartTimeKnown ||
                        parent.Identity.StartTimeUtc <= child.Identity.StartTimeUtc.AddSeconds(2);
                    if (!startOrderValid) continue;

                    child.LaunchProvenance = parent.LaunchProvenance;
                    child.LaunchProvenanceReason = $"Inherited {parent.LaunchProvenance} from parent '{parent.Identity.ProcessName}' (PID {parent.Identity.ProcessId}).";
                    provChanged = true;
                }
            }

            if ((nowUtc - _lastCpuPruneUtc).TotalSeconds >= 15 && liveCpuKeys.Count > 0)
            {
                _lastCpuPruneUtc = nowUtc;
                foreach (var k in _cpuSampleCache.Keys)
                {
                    if (!liveCpuKeys.Contains(k))
                        _cpuSampleCache.TryRemove(k, out _);
                }
            }

            return new DiscoverySnapshot(procList, procByPid, services, startupCandidates, DateTime.UtcNow);
        }

        private double SampleProcessCpuPercent(Process p, DateTime startUtc, DateTime nowUtc, HashSet<(int, long)> liveKeys)
        {
            try
            {
                long totalProcTicks = p.TotalProcessorTime.Ticks;
                var key = (p.Id, startUtc.Ticks);
                liveKeys.Add(key);

                if (_cpuSampleCache.TryGetValue(key, out var prev))
                {
                    double wallTicks = (nowUtc - prev.SampleUtc).Ticks;
                    double cpuPct = prev.LastCpuPercent;
                    if (wallTicks >= TimeSpan.FromMilliseconds(250).Ticks)
                    {
                        long procDelta = Math.Max(0, totalProcTicks - prev.ProcTicks);
                        cpuPct = Math.Clamp((procDelta / (wallTicks * Math.Max(1, Environment.ProcessorCount))) * 100.0, 0.0, 100.0);
                        _cpuSampleCache[key] = (totalProcTicks, nowUtc, cpuPct);
                    }
                    return Math.Round(cpuPct, 2);
                }

                _cpuSampleCache[key] = (totalProcTicks, nowUtc, 0.0);
            }
            catch { }
            return 0.0;
        }

        public List<DiscoveredServiceInfo> DiscoverAllServices() => DiscoverAllServicesInternal(null);

        private List<DiscoveredServiceInfo> DiscoverAllServicesInternal(Dictionary<int, string>? procNameByPidOverride)
        {
            var results = new List<DiscoveredServiceInfo>();
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);

            try
            {
                ServiceController[] controllers = ServiceController.GetServices();
                var liveStatuses = new Dictionary<string, ServiceControllerStatus>(controllers.Length, StringComparer.OrdinalIgnoreCase);
                foreach (var scStatus in controllers)
                {
                    try { liveStatuses[scStatus.ServiceName] = scStatus.Status; } catch { }
                }

                Dictionary<int, string> procNameByPid;
                if (procNameByPidOverride != null)
                {
                    procNameByPid = procNameByPidOverride;
                }
                else
                {
                    procNameByPid = new Dictionary<int, string>();
                    try
                    {
                        foreach (var p in Process.GetProcesses())
                        {
                            try { if (p.Id > 0) procNameByPid[p.Id] = p.ProcessName; }
                            catch { }
                            finally { try { p.Dispose(); } catch { } }
                        }
                    }
                    catch { }
                }

                DateTime nowUtc = DateTime.UtcNow;

                foreach (var sc in controllers)
                {
                    try
                    {
                        string name = sc.ServiceName;
                        string display = sc.DisplayName ?? name;
                        var runningState = MapRunningState(liveStatuses.TryGetValue(name, out var cachedSt) ? cachedSt : sc.Status);

                        List<string> dependsOn;
                        List<string> dependents;
                        bool graphHit = false;
                        lock (_serviceGraphLock)
                        {
                            if (_serviceGraphCache.TryGetValue(name, out var g) && (nowUtc - g.CapturedUtc) < ServiceGraphTtl)
                            {
                                dependsOn = g.DependsOn;
                                dependents = g.Dependents;
                                graphHit = true;
                            }
                            else
                            {
                                dependsOn = new List<string>();
                                dependents = new List<string>();
                            }
                        }

                        if (!graphHit)
                        {
                            try
                            {
                                foreach (var d in sc.ServicesDependedOn)
                                    dependsOn.Add(d.ServiceName);
                            }
                            catch { }

                            try
                            {
                                foreach (var dep in sc.DependentServices)
                                    dependents.Add(dep.ServiceName);
                            }
                            catch { }

                            lock (_serviceGraphLock)
                            {
                                if (_serviceGraphCache.Count > 2048) _serviceGraphCache.Clear();
                                _serviceGraphCache[name] = (dependsOn, dependents, nowUtc);
                            }
                        }

                        var runningDependents = new List<string>();
                        var visitedDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var queueDeps = new Queue<string>(dependents);
                        while (queueDeps.Count > 0)
                        {
                            string depName = queueDeps.Dequeue();
                            if (!visitedDeps.Add(depName)) continue;

                            if (liveStatuses.TryGetValue(depName, out var depSt) &&
                                depSt != ServiceControllerStatus.Stopped &&
                                depSt != ServiceControllerStatus.StopPending)
                            {
                                runningDependents.Add(depName);
                            }

                            lock (_serviceGraphLock)
                            {
                                if (_serviceGraphCache.TryGetValue(depName, out var nextG))
                                {
                                    foreach (var nextDep in nextG.Dependents)
                                        queueDeps.Enqueue(nextDep);
                                }
                            }
                        }

                        QueryServiceDetailsFromScm(
                            scm,
                            name,
                            out uint serviceType,
                            out uint startType,
                            out uint controlsAccepted,
                            out int hostPid,
                            out string rawBinaryPath,
                            out string account,
                            out string loadOrderGroup,
                            out string description);

                        string binPath = NormalizeExecutablePath(rawBinaryPath);
                        if (string.IsNullOrEmpty(binPath))
                        {
                            binPath = ReadServiceImagePathFromRegistry(name);
                        }

                        var svcBin = InspectBinaryIdentity(binPath);
                        string publisher = svcBin.Publisher;

                        var startupMapped = MapStartupType(startType, name);
                        bool hasTriggerStart = HasServiceTriggerInfo(name);

                        results.Add(new DiscoveredServiceInfo
                        {
                            ServiceName = name,
                            DisplayName = display,
                            Description = description,
                            BinaryPath = binPath,
                            Publisher = publisher,
                            IsSignatureValid = svcBin.IsSignatureValid,
                            SignerSubject = svcBin.SignerSubject,
                            ProductName = svcBin.ProductName,
                            InstallDirectory = ExtractInstallDir(binPath),
                            ServiceAccount = account,
                            ServiceGroup = loadOrderGroup,
                            ServiceType = serviceType,
                            ControlsAccepted = controlsAccepted,
                            RawStartType = startType,
                            HostingProcessId = hostPid,
                            HostingProcessName = hostPid > 0 && procNameByPid.TryGetValue(hostPid, out var hpName) ? hpName : string.Empty,
                            RunningState = runningState,
                            StartupType = startupMapped,
                            IsTriggerStart = hasTriggerStart,
                            DependsOnServices = dependsOn,
                            DependentServices = dependents,
                            RunningDependentServices = runningDependents
                        });
                    }
                    catch { }
                    finally { sc.Dispose(); }
                }
            }
            catch { }
            finally
            {
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            return results;
        }

        public static bool TryQuerySingleServiceScm(
            string serviceName,
            out uint serviceType,
            out uint controlsAccepted,
            out uint startType,
            out int hostingPid,
            out ServiceRunningState runningState,
            out List<string> runningDependents)
        {
            serviceType = 0x10;
            controlsAccepted = 0;
            startType = 0x03;
            hostingPid = 0;
            runningState = ServiceRunningState.Unknown;
            runningDependents = new List<string>();

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                bool ok = QueryServiceDetailsFromScm(
                    scm,
                    serviceName,
                    out serviceType,
                    out startType,
                    out controlsAccepted,
                    out hostingPid,
                    out _,
                    out _,
                    out _,
                    out _);

                using var sc = new ServiceController(serviceName);
                runningState = MapRunningState(sc.Status);
                foreach (var dep in sc.DependentServices)
                {
                    try
                    {
                        if (dep.Status != ServiceControllerStatus.Stopped && dep.Status != ServiceControllerStatus.StopPending)
                            runningDependents.Add(dep.ServiceName);
                    }
                    catch { }
                }
                return ok;
            }
            catch
            {
                return false;
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static bool TryQuerySingleServiceStartupDetails(
            string serviceName,
            out ServiceStartupType startupType,
            out bool isDelayedAutoStart,
            out bool hasTriggerStart,
            out ServiceRunningState runningState,
            out uint serviceType,
            out uint controlsAccepted,
            out uint rawStartType,
            out int hostingPid,
            out List<string> runningDependents)
        {
            startupType = ServiceStartupType.Unknown;
            isDelayedAutoStart = false;
            hasTriggerStart = HasServiceTriggerInfo(serviceName);
            runningState = ServiceRunningState.Unknown;
            serviceType = 0x10;
            controlsAccepted = 0;
            rawStartType = 0x03;
            hostingPid = 0;
            runningDependents = new List<string>();

            if (string.IsNullOrWhiteSpace(serviceName))
                return false;

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                bool ok = QueryServiceDetailsFromScm(
                    scm,
                    serviceName,
                    out serviceType,
                    out rawStartType,
                    out controlsAccepted,
                    out hostingPid,
                    out _,
                    out _,
                    out _,
                    out _);
                if (!ok) return false;

                startupType = MapStartupType(rawStartType, serviceName);
                isDelayedAutoStart = startupType == ServiceStartupType.AutomaticDelayedStart;

                using var sc = new ServiceController(serviceName);
                runningState = MapRunningState(sc.Status);
                foreach (var dep in sc.DependentServices)
                {
                    try
                    {
                        if (dep.Status != ServiceControllerStatus.Stopped && dep.Status != ServiceControllerStatus.StopPending)
                            runningDependents.Add(dep.ServiceName);
                    }
                    catch { }
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static List<StartupSourceCandidate> DiscoverStartupEntries()
        {
            var list = new List<StartupSourceCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool isSystem = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsRunningAsSystem();
            var activeSids = isSystem
                ? BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.GetInteractiveUserSids()
                : new List<string>();

            // 1. User hives (HKCU direct when interactive; HKEY_USERS\<SID> when LocalSystem)
            var userRegistrySpecs = new (StartupSourceType Type, string SubPath, string ApprovedSubPath, string AltApprovedSubPath, string DisplayLocation, string Scope)[]
            {
                (StartupSourceType.RegistryRun, @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", string.Empty, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "CurrentUser"),
                (StartupSourceType.RegistryRunOnce, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce", string.Empty, @"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce", "CurrentUser"),
                (StartupSourceType.PoliciesRun, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", string.Empty, string.Empty, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "CurrentUser"),
                (StartupSourceType.RegistryRun, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"HKCU\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "CurrentUser32"),
                (StartupSourceType.RegistryRunOnce, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce", @"HKCU\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "CurrentUser32")
            };

            if (!isSystem)
            {
                foreach (var spec in userRegistrySpecs)
                {
                    ScanRegistryRunHive(Registry.CurrentUser, spec.SubPath, spec.ApprovedSubPath, spec.AltApprovedSubPath, spec.DisplayLocation, spec.Type, spec.Scope, string.Empty, list, seen);
                }
            }
            else
            {
                foreach (string sid in activeSids)
                {
                    foreach (var spec in userRegistrySpecs)
                    {
                        string approved = string.IsNullOrEmpty(spec.ApprovedSubPath) ? string.Empty : $@"{sid}\{spec.ApprovedSubPath}";
                        string altApproved = string.IsNullOrEmpty(spec.AltApprovedSubPath) ? string.Empty : $@"{sid}\{spec.AltApprovedSubPath}";
                        ScanRegistryRunHive(Registry.Users, $@"{sid}\{spec.SubPath}", approved, altApproved, spec.DisplayLocation, spec.Type, spec.Scope, sid, list, seen);
                    }
                }
            }

            // 2. Machine hives (64-bit, 32-bit WOW6432Node, Policies, RunOnce)
            var machineRegistrySpecs = new (StartupSourceType Type, string SubPath, string ApprovedSubPath, string AltApprovedSubPath, string DisplayLocation, string Scope)[]
            {
                (StartupSourceType.RegistryRun, @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", string.Empty, @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", "LocalMachine"),
                (StartupSourceType.RegistryRunOnce, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce", string.Empty, @"HKLM\Software\Microsoft\Windows\CurrentVersion\RunOnce", "LocalMachine"),
                (StartupSourceType.PoliciesRun, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", string.Empty, string.Empty, @"HKLM\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", "LocalMachine"),
                (StartupSourceType.RegistryRun, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "LocalMachine32"),
                (StartupSourceType.RegistryRunOnce, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "LocalMachine32")
            };

            foreach (var spec in machineRegistrySpecs)
            {
                ScanRegistryRunHive(Registry.LocalMachine, spec.SubPath, spec.ApprovedSubPath, spec.AltApprovedSubPath, spec.DisplayLocation, spec.Type, spec.Scope, string.Empty, list, seen, isSystem ? activeSids : null);
            }

            // 3. Startup Folders (User Profile resolved for Session 0 + Common All Users)
            if (!isSystem)
            {
                string userFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                ScanStartupFolderPath(userFolder, "StartupFolder (User)", "CurrentUser", string.Empty,
                    Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", list, seen);
            }
            else
            {
                foreach (string sid in activeSids)
                {
                    string userFolder = ResolveUserStartupFolderPath(sid);
                    ScanStartupFolderPath(userFolder, "StartupFolder (User)", "CurrentUser", sid,
                        Registry.Users, $@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", list, seen);
                }
            }

            string commonFolder = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
            ScanStartupFolderPath(commonFolder, "StartupFolder (Common)", "LocalMachine", string.Empty,
                Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", list, seen, isSystem ? activeSids : null);

            // 4. MSIX / Store AppModel StartupTask + BackgroundTask registrations (Spotify, Telegram, etc.)
            ScanMsixStartupTasks(isSystem, activeSids, list, seen);
            ScanMsixBackgroundTasks(isSystem, activeSids, list, seen);

            // 5. Scheduled Tasks (Logon / Boot / Registration / SessionStateChange triggers) via XML DOM parsing
            try
            {
                string tasksRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
                if (Directory.Exists(tasksRoot))
                {
                    foreach (string taskFile in Directory.EnumerateFiles(tasksRoot, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            string relTaskPath = "\\" + Path.GetRelativePath(tasksRoot, taskFile);
                            if (relTaskPath.StartsWith("\\Microsoft\\", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string xml = File.ReadAllText(taskFile);
                            if (xml.Length > 262144) continue;
                            if (!TryParseScheduledTaskXml(xml, out bool hasStartupTrigger, out bool isEnabled, out string cmd, out string args, out string author, out string taskDesc))
                                continue;
                            if (!hasStartupTrigger) continue;

                            string exe = ResolveCommandExecutable(Environment.ExpandEnvironmentVariables(cmd), args);
                            var binId = InspectBinaryIdentity(exe);
                            string pub = !string.IsNullOrWhiteSpace(binId.Publisher) ? binId.Publisher : author;
                            string dedupe = $"ScheduledTask|{relTaskPath}";
                            if (!seen.Add(dedupe)) continue;

                            list.Add(new StartupSourceCandidate
                            {
                                SourceType = StartupSourceType.ScheduledTask,
                                LocationPath = "TaskScheduler",
                                ValueOrTaskName = relTaskPath,
                                ExecutablePath = exe,
                                Publisher = pub,
                                ProductName = binId.ProductName,
                                Description = taskDesc,
                                Arguments = args,
                                IsSignatureValid = binId.IsSignatureValid,
                                SignerSubject = binId.SignerSubject,
                                OriginalEnabledState = isEnabled,
                                OriginalConfiguration = string.IsNullOrWhiteSpace(args) ? cmd : $"{cmd} {args}",
                                UserScope = "SystemTasks",
                                OwningAppId = Path.GetFileNameWithoutExtension(!string.IsNullOrEmpty(exe) ? exe : relTaskPath)
                            });
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return list;
        }

        private static void ScanRegistryRunHive(
            RegistryKey hive,
            string subPath,
            string approvedSubPath,
            string altApprovedSubPath,
            string displayLocation,
            StartupSourceType sourceType,
            string scope,
            string ownerSid,
            List<StartupSourceCandidate> list,
            HashSet<string> seen,
            List<string>? userOverrideSids = null)
        {
            try
            {
                using var key = hive.OpenSubKey(subPath, writable: false);
                if (key == null) return;

                using var approvedKey = !string.IsNullOrEmpty(approvedSubPath) ? hive.OpenSubKey(approvedSubPath, writable: false) : null;
                using var altApprovedKey = !string.IsNullOrEmpty(altApprovedSubPath) ? hive.OpenSubKey(altApprovedSubPath, writable: false) : null;

                foreach (string valName in key.GetValueNames())
                {
                    if (key.GetValue(valName) is not string rawCmd || string.IsNullOrWhiteSpace(rawCmd))
                        continue;

                    string dedupe = $"{displayLocation}|{ownerSid}|{valName}";
                    if (!seen.Add(dedupe)) continue;

                    bool isEnabled = true;
                    string origHex = string.Empty;
                    string effectiveApproved = !string.IsNullOrEmpty(approvedSubPath)
                        ? approvedSubPath
                        : subPath;

                    byte[]? approvedBytes = (approvedKey?.GetValue(valName) as byte[]) ?? (altApprovedKey?.GetValue(valName) as byte[]);
                    if (approvedBytes == null && userOverrideSids != null && !string.IsNullOrEmpty(approvedSubPath))
                    {
                        foreach (string uSid in userOverrideSids)
                        {
                            try
                            {
                                using var uApp = Registry.Users.OpenSubKey($@"{uSid}\{approvedSubPath}", false);
                                if (uApp?.GetValue(valName) is byte[] ub && ub.Length > 0)
                                {
                                    approvedBytes = ub;
                                    break;
                                }
                            }
                            catch { }
                        }
                    }

                    if (approvedBytes != null && approvedBytes.Length >= 1)
                    {
                        isEnabled = (approvedBytes[0] % 2 == 0);
                        origHex = Convert.ToHexString(approvedBytes);
                    }

                    string expanded = Environment.ExpandEnvironmentVariables(rawCmd);
                    string exe = ResolveCommandExecutable(expanded, ExtractArguments(expanded));
                    var binId = InspectBinaryIdentity(exe);

                    list.Add(new StartupSourceCandidate
                    {
                        SourceType = sourceType,
                        LocationPath = displayLocation,
                        ValueOrTaskName = valName,
                        ExecutablePath = exe,
                        Publisher = binId.Publisher,
                        ProductName = binId.ProductName,
                        Description = binId.FileDescription,
                        Arguments = ExtractArguments(expanded),
                        IsSignatureValid = binId.IsSignatureValid,
                        SignerSubject = binId.SignerSubject,
                        RawOriginalBytesHex = origHex,
                        OriginalEnabledState = isEnabled,
                        OriginalConfiguration = rawCmd,
                        UserScope = scope,
                        OwnerUserSid = ownerSid,
                        ApprovedRegistryPath = effectiveApproved,
                        OwningAppId = !string.IsNullOrWhiteSpace(binId.ProductName)
                            ? binId.ProductName
                            : Path.GetFileNameWithoutExtension(!string.IsNullOrEmpty(exe) ? exe : valName)
                    });
                }
            }
            catch { }
        }

        private static void ScanStartupFolderPath(
            string folderPath,
            string label,
            string scope,
            string ownerSid,
            RegistryKey approvedHive,
            string approvedSubPath,
            List<StartupSourceCandidate> list,
            HashSet<string> seen,
            List<string>? userOverrideSids = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
                using var approvedKey = approvedHive.OpenSubKey(approvedSubPath, writable: false);

                foreach (string filePath in Directory.EnumerateFiles(folderPath))
                {
                    string fileName = Path.GetFileName(filePath);
                    if (string.IsNullOrWhiteSpace(fileName) ||
                        fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string dedupe = $"{label}|{ownerSid}|{fileName}";
                    if (!seen.Add(dedupe)) continue;

                    bool isDisabledSuffix = fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                    bool isEnabled = !isDisabledSuffix;
                    string origHex = string.Empty;

                    byte[]? bytes = approvedKey?.GetValue(fileName) as byte[];
                    if (bytes == null && userOverrideSids != null)
                    {
                        foreach (string uSid in userOverrideSids)
                        {
                            try
                            {
                                using var uApp = Registry.Users.OpenSubKey($@"{uSid}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", false);
                                if (uApp?.GetValue(fileName) is byte[] ub && ub.Length > 0)
                                {
                                    bytes = ub;
                                    break;
                                }
                            }
                            catch { }
                        }
                    }

                    if (bytes != null && bytes.Length >= 1)
                    {
                        isEnabled = isEnabled && (bytes[0] % 2 == 0);
                        origHex = Convert.ToHexString(bytes);
                    }

                    string exe = filePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                        ? ResolveShortcutTargetPath(filePath)
                        : filePath;
                    if (string.IsNullOrWhiteSpace(exe) && !isDisabledSuffix) exe = filePath;

                    var binId = InspectBinaryIdentity(exe);

                    list.Add(new StartupSourceCandidate
                    {
                        SourceType = StartupSourceType.StartupFolder,
                        LocationPath = label,
                        ValueOrTaskName = fileName,
                        ExecutablePath = exe,
                        Publisher = binId.Publisher,
                        ProductName = binId.ProductName,
                        Description = binId.FileDescription,
                        IsSignatureValid = binId.IsSignatureValid,
                        SignerSubject = binId.SignerSubject,
                        RawOriginalBytesHex = origHex,
                        OriginalEnabledState = isEnabled,
                        OriginalConfiguration = filePath,
                        UserScope = scope,
                        OwnerUserSid = ownerSid,
                        ApprovedRegistryPath = approvedSubPath,
                        OwningAppId = !string.IsNullOrWhiteSpace(binId.ProductName)
                            ? binId.ProductName
                            : Path.GetFileNameWithoutExtension(!string.IsNullOrEmpty(exe) ? exe : fileName)
                    });
                }
            }
            catch { }
        }

        private static void ScanMsixStartupTasks(
            bool isSystem,
            List<string> activeSids,
            List<StartupSourceCandidate> list,
            HashSet<string> seen)
        {
            const string relAppModel = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
            var targets = new List<(RegistryKey Hive, string Path, string Sid)>();
            if (!isSystem)
            {
                targets.Add((Registry.CurrentUser, relAppModel, string.Empty));
            }
            else
            {
                foreach (string sid in activeSids)
                    targets.Add((Registry.Users, $@"{sid}\{relAppModel}", sid));
            }

            foreach (var (hive, rootPath, ownerSid) in targets)
            {
                try
                {
                    using var rootKey = hive.OpenSubKey(rootPath, false);
                    if (rootKey == null) continue;

                    foreach (string pkgFamily in rootKey.GetSubKeyNames())
                    {
                        var pkgMeta = ResolveMsixPackageMetadata(pkgFamily, activeSids);
                        if (!pkgMeta.HasStartupTask) continue;

                        using var pkgKey = rootKey.OpenSubKey(pkgFamily, false);
                        if (pkgKey == null) continue;

                        foreach (string taskId in pkgKey.GetSubKeyNames())
                        {
                            if (taskId.Equals("PSR", StringComparison.OrdinalIgnoreCase) ||
                                taskId.Equals("Schemas", StringComparison.OrdinalIgnoreCase))
                                continue;

                            using var taskKey = pkgKey.OpenSubKey(taskId, false);
                            if (taskKey?.GetValue("State") is not int stateInt) continue;

                            string dedupe = $"MSIX|{ownerSid}|{pkgFamily}|{taskId}";
                            if (!seen.Add(dedupe)) continue;

                            bool isEnabled = stateInt == 2 || stateInt == 4;
                            var binId = InspectBinaryIdentity(pkgMeta.ExecutablePath);
                            string publisher = !string.IsNullOrWhiteSpace(pkgMeta.Publisher) ? pkgMeta.Publisher : binId.Publisher;
                            string appTitle = !string.IsNullOrWhiteSpace(pkgMeta.DisplayName) ? pkgMeta.DisplayName : taskId;

                            list.Add(new StartupSourceCandidate
                            {
                                SourceType = StartupSourceType.MsixStartupTask,
                                LocationPath = $@"AppModel\{pkgFamily}",
                                ValueOrTaskName = taskId,
                                ExecutablePath = pkgMeta.ExecutablePath,
                                Publisher = publisher,
                                ProductName = appTitle,
                                Description = $"Packaged Store App StartupTask ({pkgFamily})",
                                PackageFamilyName = pkgFamily,
                                IsSignatureValid = binId.IsSignatureValid || !string.IsNullOrWhiteSpace(pkgMeta.Publisher),
                                SignerSubject = !string.IsNullOrWhiteSpace(binId.SignerSubject) ? binId.SignerSubject : pkgMeta.Publisher,
                                RawOriginalDword = stateInt,
                                OriginalEnabledState = isEnabled,
                                OriginalConfiguration = $@"{rootPath}\{pkgFamily}\{taskId}",
                                UserScope = "CurrentUser",
                                OwnerUserSid = ownerSid,
                                ApprovedRegistryPath = $@"{relAppModel}\{pkgFamily}\{taskId}",
                                OwningAppId = appTitle
                            });
                        }
                    }
                }
                catch { }
            }
        }

        private static void ScanMsixBackgroundTasks(
            bool isSystem,
            List<string> activeSids,
            List<StartupSourceCandidate> list,
            HashSet<string> seen)
        {
            const string relBgApps = @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications";
            var targets = new List<(RegistryKey Hive, string Path, string Sid)>();
            if (!isSystem)
            {
                targets.Add((Registry.CurrentUser, relBgApps, string.Empty));
            }
            else
            {
                foreach (string sid in activeSids)
                    targets.Add((Registry.Users, $@"{sid}\{relBgApps}", sid));
            }

            foreach (var (hive, rootPath, ownerSid) in targets)
            {
                try
                {
                    using var rootKey = hive.OpenSubKey(rootPath, false);
                    if (rootKey == null) continue;

                    foreach (string pkgFamily in rootKey.GetSubKeyNames())
                    {
                        if (pkgFamily.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                            pkgFamily.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase) ||
                            pkgFamily.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var pkgMeta = ResolveMsixPackageMetadata(pkgFamily, activeSids);
                        if (!pkgMeta.HasBackgroundTask) continue;

                        string dedupe = $"MSIX_BG|{ownerSid}|{pkgFamily}";
                        if (!seen.Add(dedupe)) continue;

                        using var pkgKey = rootKey.OpenSubKey(pkgFamily, false);
                        int disabled = Convert.ToInt32(pkgKey?.GetValue("Disabled", 0) ?? 0);
                        int disabledByUser = Convert.ToInt32(pkgKey?.GetValue("DisabledByUser", 0) ?? 0);
                        bool isEnabled = !(disabled == 1 && disabledByUser == 1);
                        int packedState = ((disabledByUser & 1) << 1) | (disabled & 1);

                        var binId = InspectBinaryIdentity(pkgMeta.ExecutablePath);
                        string publisher = !string.IsNullOrWhiteSpace(pkgMeta.Publisher) ? pkgMeta.Publisher : binId.Publisher;
                        string appTitle = !string.IsNullOrWhiteSpace(pkgMeta.DisplayName) ? pkgMeta.DisplayName : pkgFamily;

                        list.Add(new StartupSourceCandidate
                        {
                            SourceType = StartupSourceType.MsixBackgroundTask,
                            LocationPath = $@"BackgroundAccessApplications\{pkgFamily}",
                            ValueOrTaskName = pkgFamily,
                            ExecutablePath = pkgMeta.ExecutablePath,
                            Publisher = publisher,
                            ProductName = appTitle,
                            Description = $"Packaged App Background/SessionConnected Task ({pkgFamily})",
                            PackageFamilyName = pkgFamily,
                            IsSignatureValid = binId.IsSignatureValid || !string.IsNullOrWhiteSpace(pkgMeta.Publisher),
                            SignerSubject = !string.IsNullOrWhiteSpace(binId.SignerSubject) ? binId.SignerSubject : pkgMeta.Publisher,
                            RawOriginalDword = packedState,
                            OriginalEnabledState = isEnabled,
                            OriginalConfiguration = $@"{relBgApps}\{pkgFamily}",
                            UserScope = "CurrentUser",
                            OwnerUserSid = ownerSid,
                            ApprovedRegistryPath = $@"{relBgApps}\{pkgFamily}",
                            OwningAppId = appTitle
                        });
                    }
                }
                catch { }
            }
        }

        private static string ResolveUserStartupFolderPath(string sid)
        {
            try
            {
                using var shellFolders = Registry.Users.OpenSubKey($@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", false);
                string? rawStartup = shellFolders?.GetValue("Startup") as string;
                using var profKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", false);
                string? profPath = profKey?.GetValue("ProfileImagePath") as string;

                if (!string.IsNullOrWhiteSpace(rawStartup) && !string.IsNullOrWhiteSpace(profPath))
                {
                    string expanded = rawStartup.Replace("%USERPROFILE%", profPath, StringComparison.OrdinalIgnoreCase);
                    if (Directory.Exists(expanded)) return expanded;
                }
                if (!string.IsNullOrWhiteSpace(profPath))
                {
                    string fallback = Path.Combine(profPath, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
                    if (Directory.Exists(fallback)) return fallback;
                }
            }
            catch { }
            return string.Empty;
        }

        private static readonly object _msixMetaLock = new();
        private static Dictionary<string, (string DisplayName, string Publisher, string ExecutablePath, bool HasStartupTask, bool HasBackgroundTask)> _msixMetaCache = new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _msixMetaCacheUtc = DateTime.MinValue;

        private static (string DisplayName, string Publisher, string ExecutablePath, bool HasStartupTask, bool HasBackgroundTask) ResolveMsixPackageMetadata(
            string packageFamilyName,
            IReadOnlyList<string>? activeSids = null)
        {
            lock (_msixMetaLock)
            {
                if (_msixMetaCache.Count == 0 || (DateTime.UtcNow - _msixMetaCacheUtc).TotalMinutes >= 3)
                {
                    var rebuilt = new Dictionary<string, (string DisplayName, string Publisher, string ExecutablePath, bool HasStartupTask, bool HasBackgroundTask)>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        using var pkgs = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications", false);
                        if (pkgs != null)
                        {
                            foreach (string fullName in pkgs.GetSubKeyNames())
                            {
                                try
                                {
                                    using var sub = pkgs.OpenSubKey(fullName, false);
                                    string? manifestPath = sub?.GetValue("Path") as string;
                                    if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath)) continue;
                                    PopulateMsixManifestEntry(fullName, manifestPath, rebuilt);
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }

                    var repoKeys = new List<(RegistryKey Root, string SubPath)>
                    {
                        (Registry.ClassesRoot, @"Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages")
                    };
                    if (activeSids != null)
                    {
                        foreach (string sid in activeSids)
                        {
                            repoKeys.Add((Registry.Users, $@"{sid}_Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"));
                        }
                    }

                    foreach (var (rHive, rPath) in repoKeys)
                    {
                        try
                        {
                            using var repo = rHive.OpenSubKey(rPath, false);
                            if (repo == null) continue;
                            foreach (string fullName in repo.GetSubKeyNames())
                            {
                                try
                                {
                                    using var sub = repo.OpenSubKey(fullName, false);
                                    string? rootFolder = sub?.GetValue("PackageRootFolder") as string;
                                    string? display = sub?.GetValue("DisplayName") as string;
                                    if (string.IsNullOrWhiteSpace(rootFolder)) continue;
                                    string manifest = Path.Combine(rootFolder, "AppxManifest.xml");
                                    if (File.Exists(manifest))
                                        PopulateMsixManifestEntry(fullName, manifest, rebuilt, display);
                                }
                                catch { }
                            }
                        }
                        catch { }
                    }

                    _msixMetaCache = rebuilt;
                    _msixMetaCacheUtc = DateTime.UtcNow;
                }

                return _msixMetaCache.TryGetValue(packageFamilyName, out var found)
                    ? found
                    : (packageFamilyName, string.Empty, string.Empty, false, false);
            }
        }

        private static void PopulateMsixManifestEntry(
            string fullName,
            string manifestPath,
            Dictionary<string, (string DisplayName, string Publisher, string ExecutablePath, bool HasStartupTask, bool HasBackgroundTask)> cache,
            string? fallbackDisplay = null)
        {
            string xml = File.ReadAllText(manifestPath);
            bool hasStartupTask = xml.Contains("windows.startupTask", StringComparison.OrdinalIgnoreCase);
            bool hasBackgroundTask =
                xml.Contains("windows.backgroundTasks", StringComparison.OrdinalIgnoreCase) ||
                xml.Contains("windows.preInstalledConfigTask", StringComparison.OrdinalIgnoreCase);

            if (!hasStartupTask && !hasBackgroundTask)
                return;

            // FamilyName = <Name>_<PublisherId> (last '_' segment)
            int firstUnderscore = fullName.IndexOf('_');
            int lastUnderscore = fullName.LastIndexOf('_');
            if (firstUnderscore <= 0 || lastUnderscore <= firstUnderscore) return;
            string family = $"{fullName[..firstUnderscore]}_{fullName[(lastUnderscore + 1)..]}";
            if (cache.TryGetValue(family, out var prev))
            {
                cache[family] = (
                    prev.DisplayName,
                    prev.Publisher,
                    prev.ExecutablePath,
                    prev.HasStartupTask || hasStartupTask,
                    prev.HasBackgroundTask || hasBackgroundTask);
                return;
            }

            string displayName = ExtractXmlTagValue(xml, "DisplayName");
            if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                displayName = fallbackDisplay ?? fullName[..firstUnderscore];

            string pub = ExtractXmlTagValue(xml, "PublisherDisplayName");
            if (pub.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) pub = string.Empty;

            string rootDir = Path.GetDirectoryName(manifestPath) ?? string.Empty;
            string exeAttr = string.Empty;
            int idx = xml.IndexOf("windows.startupTask", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                int windowStart = Math.Max(0, idx - 350);
                string snippet = xml.Substring(windowStart, Math.Min(700, xml.Length - windowStart));
                int eIdx = snippet.IndexOf("Executable=\"", StringComparison.OrdinalIgnoreCase);
                if (eIdx >= 0)
                {
                    int valStart = eIdx + 12;
                    int valEnd = snippet.IndexOf('"', valStart);
                    if (valEnd > valStart) exeAttr = snippet[valStart..valEnd];
                }
            }
            if (string.IsNullOrWhiteSpace(exeAttr))
            {
                int appIdx = xml.IndexOf("<Application ", StringComparison.OrdinalIgnoreCase);
                if (appIdx >= 0)
                {
                    string snippet = xml.Substring(appIdx, Math.Min(400, xml.Length - appIdx));
                    int eIdx = snippet.IndexOf("Executable=\"", StringComparison.OrdinalIgnoreCase);
                    if (eIdx >= 0)
                    {
                        int valStart = eIdx + 12;
                        int valEnd = snippet.IndexOf('"', valStart);
                        if (valEnd > valStart) exeAttr = snippet[valStart..valEnd];
                    }
                }
            }

            string exePath = !string.IsNullOrWhiteSpace(exeAttr) && !string.IsNullOrWhiteSpace(rootDir)
                ? Path.Combine(rootDir, exeAttr.Replace('/', '\\'))
                : rootDir;

            cache[family] = (displayName, pub, exePath, hasStartupTask, hasBackgroundTask);
        }

        private static bool TryParseScheduledTaskXml(
            string xml,
            out bool hasStartupTrigger,
            out bool isEnabled,
            out string command,
            out string arguments,
            out string author,
            out string description)
        {
            hasStartupTrigger = false;
            isEnabled = true;
            command = string.Empty;
            arguments = string.Empty;
            author = string.Empty;
            description = string.Empty;

            try
            {
                var doc = XDocument.Parse(xml, LoadOptions.None);
                var root = doc.Root;
                if (root == null) return false;

                var triggersEl = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Triggers", StringComparison.OrdinalIgnoreCase));
                if (triggersEl != null)
                {
                    foreach (var trig in triggersEl.Elements())
                    {
                        string tName = trig.Name.LocalName;
                        if (tName.Equals("LogonTrigger", StringComparison.OrdinalIgnoreCase) ||
                            tName.Equals("BootTrigger", StringComparison.OrdinalIgnoreCase) ||
                            tName.Equals("RegistrationTrigger", StringComparison.OrdinalIgnoreCase) ||
                            tName.Equals("SessionStateChangeTrigger", StringComparison.OrdinalIgnoreCase))
                        {
                            hasStartupTrigger = true;
                            break;
                        }
                    }
                }

                if (!hasStartupTrigger) return false;

                var settingsEl = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Settings", StringComparison.OrdinalIgnoreCase));
                var enabledEl = settingsEl?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Enabled", StringComparison.OrdinalIgnoreCase));
                if (enabledEl != null && bool.TryParse(enabledEl.Value.Trim(), out bool parsedEnabled))
                {
                    isEnabled = parsedEnabled;
                }

                var regInfo = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("RegistrationInfo", StringComparison.OrdinalIgnoreCase));
                author = regInfo?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Author", StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;
                description = regInfo?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Description", StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;

                var actionsEl = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Actions", StringComparison.OrdinalIgnoreCase));
                var execEl = actionsEl?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Exec", StringComparison.OrdinalIgnoreCase));
                if (execEl != null)
                {
                    command = execEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Command", StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;
                    arguments = execEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Arguments", StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractXmlTagValue(string xml, string tagName)
        {
            string open = $"<{tagName}>";
            string close = $"</{tagName}>";
            int s = xml.IndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (s < 0) return string.Empty;
            s += open.Length;
            int e = xml.IndexOf(close, s, StringComparison.OrdinalIgnoreCase);
            return e > s ? xml[s..e].Trim() : string.Empty;
        }

        private static string ResolveShortcutTargetPath(string lnkPath)
        {
            try
            {
                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return string.Empty;
                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null) return string.Empty;
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                string target = shortcut.TargetPath as string ?? string.Empty;
                return NormalizeExecutablePath(target);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool QueryServiceDetailsFromScm(
            IntPtr scm,
            string serviceName,
            out uint serviceType,
            out uint startType,
            out uint controlsAccepted,
            out int hostingPid,
            out string binaryPath,
            out string serviceAccount,
            out string loadOrderGroup,
            out string description)
        {
            serviceType = 0x10;
            startType = 0x03;
            controlsAccepted = 0;
            hostingPid = 0;
            binaryPath = string.Empty;
            serviceAccount = string.Empty;
            loadOrderGroup = string.Empty;
            description = string.Empty;

            if (scm == IntPtr.Zero) return false;
            IntPtr svc = OpenService(scm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;

            try
            {
                // QueryServiceStatusEx
                int needed = 0;
                IntPtr stBuf = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_STATUS_PROCESS>());
                try
                {
                    if (QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, stBuf, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out needed))
                    {
                        var st = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(stBuf);
                        serviceType = st.dwServiceType;
                        controlsAccepted = st.dwControlsAccepted;
                        hostingPid = (int)st.dwProcessId;
                    }
                }
                finally { Marshal.FreeHGlobal(stBuf); }

                // QueryServiceConfigW
                QueryServiceConfig(svc, IntPtr.Zero, 0, out uint cfgNeeded);
                if (cfgNeeded > 0)
                {
                    IntPtr cfgBuf = Marshal.AllocHGlobal((int)cfgNeeded);
                    try
                    {
                        if (QueryServiceConfig(svc, cfgBuf, cfgNeeded, out _))
                        {
                            var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(cfgBuf);
                            if (serviceType == 0) serviceType = cfg.dwServiceType;
                            startType = cfg.dwStartType;
                            binaryPath = cfg.lpBinaryPathName ?? string.Empty;
                            serviceAccount = cfg.lpServiceStartName ?? string.Empty;
                            loadOrderGroup = cfg.lpLoadOrderGroup ?? string.Empty;
                        }
                    }
                    finally { Marshal.FreeHGlobal(cfgBuf); }
                }

                // Read description from registry cleanly (fast, zero extra alloc risk)
                try
                {
                    using var reg = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                    if (reg?.GetValue("Description") is string d && !d.StartsWith("@", StringComparison.Ordinal))
                        description = d;
                }
                catch { }

                return true;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }

        private static string ReadServiceImagePathFromRegistry(string serviceName)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                if (k?.GetValue("ImagePath") is string raw)
                {
                    return NormalizeExecutablePath(Environment.ExpandEnvironmentVariables(raw));
                }
            }
            catch { }
            return string.Empty;
        }

        private static ServiceRunningState MapRunningState(ServiceControllerStatus st) => st switch
        {
            ServiceControllerStatus.Running => ServiceRunningState.Running,
            ServiceControllerStatus.Stopped => ServiceRunningState.Stopped,
            ServiceControllerStatus.StartPending => ServiceRunningState.StartPending,
            ServiceControllerStatus.StopPending => ServiceRunningState.StopPending,
            ServiceControllerStatus.Paused => ServiceRunningState.Paused,
            _ => ServiceRunningState.Unknown
        };

        private static ServiceStartupType MapStartupType(uint rawStartType, string serviceName)
        {
            switch (rawStartType)
            {
                case 2:
                    try
                    {
                        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                        if (k?.GetValue("DelayedAutostart") is int d && d == 1)
                            return ServiceStartupType.AutomaticDelayedStart;
                    }
                    catch { }
                    return ServiceStartupType.Automatic;
                case 3:
                    return ServiceStartupType.Manual;
                case 4:
                    return ServiceStartupType.Disabled;
                default:
                    return ServiceStartupType.Unknown;
            }
        }

        private static bool HasServiceTriggerInfo(string serviceName)
        {
            try
            {
                IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr svc = OpenService(scm, serviceName, SERVICE_QUERY_CONFIG);
                        if (svc != IntPtr.Zero)
                        {
                            try
                            {
                                QueryServiceConfig2W(svc, SERVICE_CONFIG_TRIGGER_INFO, IntPtr.Zero, 0, out uint needed);
                                if (needed > 8)
                                {
                                    IntPtr buf = Marshal.AllocHGlobal((int)needed);
                                    try
                                    {
                                        if (QueryServiceConfig2W(svc, SERVICE_CONFIG_TRIGGER_INFO, buf, needed, out _))
                                        {
                                            uint cTriggers = (uint)Marshal.ReadInt32(buf);
                                            if (cTriggers > 0) return true;
                                        }
                                    }
                                    finally { Marshal.FreeHGlobal(buf); }
                                }
                            }
                            finally { CloseServiceHandle(svc); }
                        }
                    }
                    finally { CloseServiceHandle(scm); }
                }
            }
            catch { }

            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}\TriggerInfo", false);
                return k != null && k.SubKeyCount > 0;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetProcessStartTimeUtc(Process proc, out DateTime startUtc)
        {
            startUtc = DateTime.MinValue;
            try
            {
                startUtc = proc.StartTime.ToUniversalTime();
                return true;
            }
            catch { }

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
            if (hProc == IntPtr.Zero) return false;
            try
            {
                if (GetProcessTimes(hProc, out long creationFt, out _, out _, out _) && creationFt > 0)
                {
                    startUtc = DateTime.FromFileTimeUtc(creationFt);
                    return true;
                }
            }
            catch { }
            finally { CloseHandle(hProc); }
            return false;
        }

        public static string TryReadProcessCommandLine(int pid)
        {
            if (pid <= 4) return string.Empty;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;
            try
            {
                int needed = 0;
                int status = NtQueryInformationProcess(hProc, PROCESS_COMMAND_LINE_INFORMATION, IntPtr.Zero, 0, out needed);
                if (needed <= IntPtr.Size * 2 || needed > 65536)
                    return string.Empty;

                IntPtr buf = Marshal.AllocHGlobal(needed);
                try
                {
                    status = NtQueryInformationProcess(hProc, PROCESS_COMMAND_LINE_INFORMATION, buf, needed, out _);
                    if (status != 0) return string.Empty;
                    var ustr = Marshal.PtrToStructure<UNICODE_STRING>(buf);
                    if (ustr.Length == 0 || ustr.Buffer == IntPtr.Zero) return string.Empty;
                    return Marshal.PtrToStringUni(ustr.Buffer, ustr.Length / 2)?.Trim() ?? string.Empty;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        public sealed record BinaryIdentityInfo(
            string Publisher,
            string ProductName,
            string FileDescription,
            bool IsSignatureValid,
            string SignerSubject,
            bool FileExists);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, long LastWriteTicks, BinaryIdentityInfo Info)> _binaryIdentityCache =
            new(StringComparer.OrdinalIgnoreCase);

        public static BinaryIdentityInfo InspectBinaryIdentity(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new BinaryIdentityInfo(string.Empty, string.Empty, string.Empty, false, string.Empty, false);

            try
            {
                var fi = new FileInfo(filePath);
                long len = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;

                if (_binaryIdentityCache.TryGetValue(filePath, out var cached) &&
                    cached.Size == len &&
                    cached.LastWriteTicks == ticks)
                {
                    return cached.Info;
                }

                string company = string.Empty;
                string product = string.Empty;
                string desc = string.Empty;
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(filePath);
                    company = fvi.CompanyName?.Trim() ?? string.Empty;
                    product = fvi.ProductName?.Trim() ?? string.Empty;
                    desc = fvi.FileDescription?.Trim() ?? string.Empty;
                }
                catch { }

                string signer = ReadSignerSubjectCn(filePath);
                bool sigValid = !string.IsNullOrWhiteSpace(signer) && VerifyAuthenticodeSignature(filePath);
                string publisher = !string.IsNullOrWhiteSpace(company) ? company : signer;

                var info = new BinaryIdentityInfo(publisher, product, desc, sigValid, signer, true);
                if (_binaryIdentityCache.Count > 4096)
                {
                    int evicted = 0;
                    foreach (var k in _binaryIdentityCache.Keys)
                    {
                        _binaryIdentityCache.TryRemove(k, out _);
                        if (++evicted >= 1024) break;
                    }
                }
                _binaryIdentityCache[filePath] = (len, ticks, info);
                return info;
            }
            catch
            {
                return new BinaryIdentityInfo(string.Empty, string.Empty, string.Empty, false, string.Empty, File.Exists(filePath));
            }
        }

        public static string ExtractArguments(string? rawCommand)
        {
            if (string.IsNullOrWhiteSpace(rawCommand)) return string.Empty;
            string s = rawCommand.Trim();
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int q = s.IndexOf('"', 1);
                return q > 0 && q + 1 < s.Length ? s[(q + 1)..].Trim() : string.Empty;
            }
            int exeIdx = s.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
            return exeIdx > 0 && exeIdx + 5 <= s.Length ? s[(exeIdx + 5)..].Trim() : string.Empty;
        }

        public static string ResolveCommandExecutable(string? rawCmd, string? args)
        {
            string exe = NormalizeExecutablePath(rawCmd);
            if (string.IsNullOrEmpty(exe)) return string.Empty;

            // If wrapped in a script/interpreter host (e.g. wscript/powershell/cmd/mshta), extract referenced target only if unambiguous on disk
            string file = Path.GetFileName(exe);
            if (!string.IsNullOrWhiteSpace(args) &&
                (file.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ||
                 file.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) ||
                 file.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
                 file.Equals("wscript.exe", StringComparison.OrdinalIgnoreCase) ||
                 file.Equals("cscript.exe", StringComparison.OrdinalIgnoreCase)))
            {
                string nested = NormalizeExecutablePath(args);
                if (!string.IsNullOrEmpty(nested) && File.Exists(nested))
                    return nested;
                return string.Empty; // Script-only wrapper stays unresolved -> fail-closed UNKNOWN_NEEDS_REVIEW
            }

            return exe;
        }

        public static string ReadSignerSubjectCn(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return string.Empty;
            try
            {
#pragma warning disable SYSLIB0057
                using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                string subject = cert.Subject ?? string.Empty;
                int cnIdx = subject.IndexOf("CN=", StringComparison.OrdinalIgnoreCase);
                if (cnIdx < 0) return subject.Trim();
                string rest = subject[(cnIdx + 3)..];
                if (rest.StartsWith("\"", StringComparison.Ordinal))
                {
                    int endQuote = rest.IndexOf('"', 1);
                    if (endQuote > 1) return rest[1..endQuote].Trim();
                }
                int comma = rest.IndexOf(',');
                return (comma > 0 ? rest[..comma] : rest).Trim().Trim('"');
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool VerifyAuthenticodeSignature(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return false;

            IntPtr pFileInfo = IntPtr.Zero;
            IntPtr pTrustData = IntPtr.Zero;
            try
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = filePath,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };

                pFileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, pFileInfo, false);

                var trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE (fast local chain check)
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = pFileInfo,
                    dwStateAction = 0, // WTD_STATEACTION_IGNORE
                    dwProvFlags = 0x00001000 // WTD_CACHE_ONLY_URL_RETRIEVAL
                };

                pTrustData = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());
                Marshal.StructureToPtr(trustData, pTrustData, false);

                Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
                int status = WinVerifyTrust(IntPtr.Zero, ref action, pTrustData);
                return status == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pTrustData != IntPtr.Zero) Marshal.FreeHGlobal(pTrustData);
                if (pFileInfo != IntPtr.Zero) Marshal.FreeHGlobal(pFileInfo);
            }
        }

        public static string ExtractInstallDir(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return string.Empty;
            try
            {
                string? dir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(dir)) return string.Empty;
                var di = new DirectoryInfo(dir);
                if (di.Name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) && di.Parent != null)
                    return di.Parent.FullName;
                return dir;
            }
            catch { return string.Empty; }
        }

        public static string NormalizeExecutablePath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s[4..];
            if (s.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase))
                s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), s[11..]);
            if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), s[12..]);

            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int q = s.IndexOf('"', 1);
                if (q > 1) s = s.Substring(1, q - 1);
            }
            else
            {
                int idx = s.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
                if (idx > 0) s = s.Substring(0, idx + 4);
            }
            return s.Replace('/', '\\').Trim();
        }

        #region Win32 Advapi32 SCM P/Invoke
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
        private const uint SERVICE_QUERY_CONFIG = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_CONFIG_TRIGGER_INFO = 8;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int PROCESS_COMMAND_LINE_INFORMATION = 60;

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
            public uint dwProcessId;
            public uint dwServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct QUERY_SERVICE_CONFIG
        {
            public uint dwServiceType;
            public uint dwStartType;
            public uint dwErrorControl;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpBinaryPathName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpLoadOrderGroup;
            public uint dwTagId;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDependencies;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpServiceStartName;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDisplayName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfig(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, IntPtr pWVTData);
        #endregion
    }
}
