#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Persistent
{
    public enum ServiceRunningState
    {
        Unknown = 0,
        Running = 1,
        Stopped = 2,
        StartPending = 3,
        StopPending = 4,
        Paused = 5
    }

    public enum ServiceStartupType
    {
        Unknown = 0,
        Automatic = 1,
        AutomaticDelayedStart = 2,
        Manual = 3,
        Disabled = 4
    }

    public sealed record ProcessStableIdentity(
        int ProcessId,
        DateTime StartTimeUtc,
        string ProcessName,
        string ExecutablePath,
        int SessionId,
        int ParentProcessId,
        string ParentProcessName);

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
        public string? HostedServiceName { get; init; }
        public uint HostedServiceType { get; init; }
        public bool ProcessStartTimeKnown { get; init; } = true;
        public bool HasVisibleWindow { get; init; }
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

    public sealed record BinaryIdentityInfo(
        string Publisher,
        string ProductName,
        string FileDescription,
        bool IsSignatureValid,
        string SignerSubject,
        bool FileExists);

    public sealed record SystemDiscoverySnapshot(
        IReadOnlyList<DiscoveredProcessInfo> Processes,
        IReadOnlyDictionary<int, DiscoveredProcessInfo> ProcessByPid,
        IReadOnlyList<DiscoveredServiceInfo> Services,
        DateTime CapturedUtc);

    /// <summary>
    /// Shared, read-only Windows process, SCM service graph, binary signature, and active window discovery helper.
    /// Used by both ServiceDependencyEngine (Core Optimization) and the rebuilt AI Process Killer scanner.
    /// </summary>
    public sealed class SystemProcessServiceDiscovery
    {
        private static readonly Lazy<SystemProcessServiceDiscovery> _instance =
            new(() => new SystemProcessServiceDiscovery());
        public static SystemProcessServiceDiscovery Instance => _instance.Value;

        private readonly object _snapshotLock = new();
        private SystemDiscoverySnapshot? _cachedSnapshot;
        private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(4);

        private readonly object _serviceGraphLock = new();
        private readonly Dictionary<string, (List<string> DependsOn, List<string> Dependents, DateTime CapturedUtc)> _serviceGraphCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ServiceGraphTtl = TimeSpan.FromSeconds(30);

        private static readonly ConcurrentDictionary<string, (long Size, long LastWriteTicks, BinaryIdentityInfo Info)> _binaryCache =
            new(StringComparer.OrdinalIgnoreCase);

        public SystemDiscoverySnapshot GetOrCaptureSnapshot(bool forceRefresh = false)
        {
            lock (_snapshotLock)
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

        public List<DiscoveredServiceInfo> DiscoverAllServices() => DiscoverAllServicesInternal(null);

        public static ProcessStableIdentity? CaptureStableIdentity(int pid)
        {
            if (pid <= 4) return null;
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return null;
                if (!TryGetProcessStartTimeUtc(proc, out DateTime startUtc))
                    return null;

                string exePath = string.Empty;
                if (ProcessIdentitySafety.TryResolveExecutablePath(proc.Id, proc, out string resolvedExe, out _, out _))
                    exePath = NormalizeExecutablePath(resolvedExe);
                else
                    try { exePath = NormalizeExecutablePath(proc.MainModule?.FileName); } catch { }

                var (_, hierarchy) = ProcessIntelligenceEngine.BuildRealProcessHierarchy();
                int parentPid = 0;
                string parentName = string.Empty;
                if (hierarchy.TryGetValue(pid, out var pNode))
                {
                    parentPid = pNode.ParentPid;
                    parentName = pNode.ParentName ?? string.Empty;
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

        public SystemDiscoverySnapshot CaptureLiveSnapshot()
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
                    pidToService[svc.HostingProcessId] = (svc.ServiceName, svc.ServiceType);
            }

            var procList = new List<DiscoveredProcessInfo>(rawProcs.Length);
            var procByPid = new Dictionary<int, DiscoveredProcessInfo>(rawProcs.Length);

            foreach (var p in rawProcs)
            {
                try
                {
                    if (p.Id <= 4) continue;

                    bool hasStartTime = TryGetProcessStartTimeUtc(p, out DateTime startUtc);
                    if (!hasStartTime) startUtc = DateTime.MinValue;

                    string exePath = string.Empty;
                    if (ProcessIdentitySafety.TryResolveExecutablePath(p.Id, p, out string resolvedExe, out _, out _))
                        exePath = NormalizeExecutablePath(resolvedExe);
                    else
                        try { exePath = NormalizeExecutablePath(p.MainModule?.FileName); } catch { }

                    double wsMb = 0;
                    try { wsMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1); } catch { }

                    string cmdLine = (p.SessionId > 0 || !string.IsNullOrEmpty(exePath))
                        ? TryReadProcessCommandLine(p.Id)
                        : string.Empty;

                    var binId = InspectBinaryIdentity(exePath);
                    bool hasPub = !string.IsNullOrWhiteSpace(binId.Publisher) || binId.IsSignatureValid;

                    int parentPid = 0;
                    string parentName = string.Empty;
                    if (parentMap.TryGetValue(p.Id, out var pNode))
                    {
                        parentPid = pNode.ParentPid;
                        parentName = pNode.ParentName ?? string.Empty;
                    }

                    pidToService.TryGetValue(p.Id, out var svcHost);

                    bool hasVisWin = false;
                    try { hasVisWin = p.MainWindowHandle != IntPtr.Zero || !string.IsNullOrWhiteSpace(p.MainWindowTitle); } catch { }

                    var item = new DiscoveredProcessInfo
                    {
                        Identity = new ProcessStableIdentity(
                            p.Id,
                            startUtc,
                            p.ProcessName,
                            exePath,
                            p.SessionId,
                            parentPid,
                            parentName),
                        Publisher = binId.Publisher,
                        FileDescription = binId.FileDescription,
                        ProductName = binId.ProductName,
                        InstallDirectory = ExtractInstallDir(exePath),
                        CommandLine = cmdLine,
                        WorkingSetMb = wsMb,
                        CpuPercent = 0,
                        IsSignedOrHasPublisher = hasPub,
                        IsSignatureValid = binId.IsSignatureValid,
                        SignerSubject = binId.SignerSubject,
                        HostedServiceName = svcHost.Name,
                        HostedServiceType = svcHost.ServiceType,
                        ProcessStartTimeKnown = hasStartTime,
                        HasVisibleWindow = hasVisWin
                    };

                    procList.Add(item);
                    procByPid[p.Id] = item;
                }
                catch { }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            return new SystemDiscoverySnapshot(procList, procByPid, services, DateTime.UtcNow);
        }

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
                            try { foreach (var d in sc.ServicesDependedOn) dependsOn.Add(d.ServiceName); } catch { }
                            try { foreach (var dep in sc.DependentServices) dependents.Add(dep.ServiceName); } catch { }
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
                            binPath = ReadServiceImagePathFromRegistry(name);

                        var svcBin = InspectBinaryIdentity(binPath);
                        var startupMapped = MapStartupType(startType, name);
                        bool hasTriggerStart = HasServiceTriggerInfo(name);

                        results.Add(new DiscoveredServiceInfo
                        {
                            ServiceName = name,
                            DisplayName = display,
                            Description = description,
                            BinaryPath = binPath,
                            Publisher = svcBin.Publisher,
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
                    finally { try { sc.Dispose(); } catch { } }
                }
            }
            catch { }
            finally
            {
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            return results;
        }

        public static (List<int> ActiveGuiPids, List<int> MinimizedPids, List<int> TrayPids) CollectLocalSessionWindowAndTrayPids()
        {
            var gui = new HashSet<int>();
            var min = new HashSet<int>();
            var tray = new HashSet<int>();

            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(hWnd, out uint wPid);
                        int pid = (int)wPid;
                        if (pid <= 4) return true;

                        bool isVisible = IsWindowVisible(hWnd);
                        bool isMinimized = IsIconic(hWnd);
                        string title = ReadWindowTitle(hWnd);
                        string cls = ReadWindowClass(hWnd);

                        if (isMinimized)
                            min.Add(pid);
                        else if (isVisible && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                            gui.Add(pid);
                        else if (!isVisible && !IsInternalFrameworkHelperWindow(title, cls) && (!string.IsNullOrWhiteSpace(title) || IsKnownAppWindowClass(cls)))
                            tray.Add(pid);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            return (gui.ToList(), min.ToList(), tray.ToList());
        }

        private static bool IsKnownAppWindowClass(string cls) =>
            cls.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("MozillaWindowClass", StringComparison.OrdinalIgnoreCase);

        private static bool IsInternalFrameworkHelperWindow(string title, string cls) =>
            cls.Equals("IME", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("GDI+ Hook Window Class", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(title, "Default IME", StringComparison.OrdinalIgnoreCase);

        private static string ReadWindowTitle(IntPtr hWnd)
        {
            try
            {
                int len = GetWindowTextLengthW(hWnd);
                if (len <= 0 || len > 512) return string.Empty;
                var sb = new StringBuilder(len + 1);
                _ = GetWindowTextW(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        private static string ReadWindowClass(IntPtr hWnd)
        {
            try
            {
                var sb = new StringBuilder(128);
                _ = GetClassNameW(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        public static BinaryIdentityInfo InspectBinaryIdentity(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new BinaryIdentityInfo(string.Empty, string.Empty, string.Empty, false, string.Empty, false);

            try
            {
                var fi = new FileInfo(filePath);
                long len = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;
                if (_binaryCache.TryGetValue(filePath, out var cached) && cached.Size == len && cached.LastWriteTicks == ticks)
                    return cached.Info;

                string company = string.Empty, product = string.Empty, desc = string.Empty;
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
                if (_binaryCache.Count > 4096) _binaryCache.Clear();
                _binaryCache[filePath] = (len, ticks, info);
                return info;
            }
            catch
            {
                return new BinaryIdentityInfo(string.Empty, string.Empty, string.Empty, false, string.Empty, File.Exists(filePath));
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

        public static string ReadSignerSubjectCn(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return string.Empty;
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
            catch { return string.Empty; }
        }

        private static bool VerifyAuthenticodeSignature(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
            IntPtr pFileInfo = IntPtr.Zero;
            IntPtr pTrustData = IntPtr.Zero;
            try
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = filePath
                };
                pFileInfo = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, pFileInfo, false);

                var trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    dwUIChoice = 2,
                    fdwRevocationChecks = 0,
                    dwUnionChoice = 1,
                    pFile = pFileInfo,
                    dwStateAction = 0,
                    dwProvFlags = 0x00001000
                };
                pTrustData = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());
                Marshal.StructureToPtr(trustData, pTrustData, false);

                Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
                return WinVerifyTrust(IntPtr.Zero, ref action, pTrustData) == 0;
            }
            catch { return false; }
            finally
            {
                if (pTrustData != IntPtr.Zero) Marshal.FreeHGlobal(pTrustData);
                if (pFileInfo != IntPtr.Zero) Marshal.FreeHGlobal(pFileInfo);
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
                IntPtr stBuf = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_STATUS_PROCESS>());
                try
                {
                    if (QueryServiceStatusEx(svc, 0, stBuf, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    {
                        var st = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(stBuf);
                        serviceType = st.dwServiceType;
                        controlsAccepted = st.dwControlsAccepted;
                        hostingPid = (int)st.dwProcessId;
                    }
                }
                finally { Marshal.FreeHGlobal(stBuf); }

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

                try
                {
                    using var reg = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                    if (reg?.GetValue("Description") is string d && !d.StartsWith("@", StringComparison.Ordinal))
                        description = d;
                }
                catch { }

                return true;
            }
            finally { CloseServiceHandle(svc); }
        }

        private static string ReadServiceImagePathFromRegistry(string serviceName)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                if (k?.GetValue("ImagePath") is string raw)
                    return NormalizeExecutablePath(Environment.ExpandEnvironmentVariables(raw));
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

        private static ServiceStartupType MapStartupType(uint rawStartType, string serviceName) => rawStartType switch
        {
            2 => IsDelayedAuto(serviceName) ? ServiceStartupType.AutomaticDelayedStart : ServiceStartupType.Automatic,
            3 => ServiceStartupType.Manual,
            4 => ServiceStartupType.Disabled,
            _ => ServiceStartupType.Unknown
        };

        private static bool IsDelayedAuto(string serviceName)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
                return k?.GetValue("DelayedAutostart") is int d && d == 1;
            }
            catch { return false; }
        }

        private static bool HasServiceTriggerInfo(string serviceName)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}\TriggerInfo", false);
                return k != null && k.SubKeyCount > 0;
            }
            catch { return false; }
        }

        public static bool TryGetProcessStartTimeUtc(Process proc, out DateTime startUtc)
        {
            startUtc = DateTime.MinValue;
            try { startUtc = proc.StartTime.ToUniversalTime(); return true; } catch { }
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
                int status = NtQueryInformationProcess(hProc, PROCESS_COMMAND_LINE_INFORMATION, IntPtr.Zero, 0, out int needed);
                if (needed <= IntPtr.Size * 2 || needed > 65536) return string.Empty;
                IntPtr buf = Marshal.AllocHGlobal(needed);
                try
                {
                    if (NtQueryInformationProcess(hProc, PROCESS_COMMAND_LINE_INFORMATION, buf, needed, out _) != 0)
                        return string.Empty;
                    var ustr = Marshal.PtrToStructure<UNICODE_STRING>(buf);
                    return (ustr.Length > 0 && ustr.Buffer != IntPtr.Zero)
                        ? Marshal.PtrToStringUni(ustr.Buffer, ustr.Length / 2)?.Trim() ?? string.Empty
                        : string.Empty;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return string.Empty; }
            finally { CloseHandle(hProc); }
        }

        #region Win32 Interop
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
        private const uint SERVICE_QUERY_CONFIG = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int PROCESS_COMMAND_LINE_INFORMATION = 60;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING { public ushort Length; public ushort MaximumLength; public IntPtr Buffer; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct QUERY_SERVICE_CONFIG
        {
            public uint dwServiceType, dwStartType, dwErrorControl;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpBinaryPathName, lpLoadOrderGroup;
            public uint dwTagId;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDependencies, lpServiceStartName, lpDisplayName;
        }

        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO { public uint cbStruct; [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath; public IntPtr hFile, pgKnownSubject; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA { public uint cbStruct; public IntPtr pPolicyCallbackData, pSIPClientData; public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice; public IntPtr pFile; public uint dwStateAction; public IntPtr hWVTStateData, pwszURLReference; public uint dwProvFlags, dwUIContext, pSignatureSettings; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint dwDesiredAccess);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, int cbBufSize, out int pcbBytesNeeded);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfig(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);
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
        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, IntPtr pWVTData);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        #endregion
    }
}
