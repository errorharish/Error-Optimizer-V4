#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Net.NetworkInformation;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Environments;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Workloads;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Persistent
{
    public static class ServiceClassificationStates
    {
        public const string SAFE_TO_DISABLE = "SAFE_TO_DISABLE";
        public const string SAFE_TO_STOP_AND_DISABLE = "SAFE_TO_STOP_AND_DISABLE";
        public const string SAFE_TO_STOP_ONLY = "SAFE_TO_STOP_ONLY";
        public const string CONDITIONAL = "CONDITIONAL";
        public const string KEEP_ENABLED = "KEEP_ENABLED";
        public const string UNKNOWN = "UNKNOWN";
        public const string ALREADY_OPTIMIZED = "ALREADY_OPTIMIZED";
        public const string BLOCKED = "BLOCKED";
        public const string FAILED = "FAILED";
    }

    public sealed class ServiceEnvironmentContext
    {
        public int WindowsBuildNumber { get; set; }
        public bool IsDomainJoined { get; set; }
        public bool HasAudioDevice { get; set; } = true;
        public bool HasTouchScreen { get; set; }
        public bool HasBluetoothHardwareOrDevices { get; set; }
        public bool HasBiometricHardware { get; set; }
        public bool HasPrintersOrSpoolerActive { get; set; }
        public bool HasCameraHardware { get; set; }
        public bool HasWifiAdapterActive { get; set; }
        public bool HasVirtualizationActive { get; set; }
        public bool HasActiveRemoteSession { get; set; }
        public bool IsGamingActive { get; set; }
        public bool IsEditingActive { get; set; }
        public bool IsEmulatorActive { get; set; }
        public HashSet<string> ActiveUserAppProcessNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class ServiceIntelligenceItem
    {
        public string ServiceName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string StartType { get; set; } = string.Empty;
        public bool IsDelayedAutoStart { get; set; }
        public bool HasTriggerStart { get; set; }
        public string ServiceAccount { get; set; } = string.Empty;
        public string BinaryPath { get; set; } = string.Empty;
        public int HostingPid { get; set; }
        public string HostingProcessName { get; set; } = string.Empty;
        public List<string> DependsOn { get; set; } = new();
        public List<string> DependentServices { get; set; } = new();
        public List<string> RunningDependentServices { get; set; } = new();
        public string ServiceGroup { get; set; } = string.Empty;
        public uint ServiceType { get; set; } = 0x20;
        public uint ControlsAccepted { get; set; }
        public uint RawStartType { get; set; } = 0x03;
        public bool IsKernelOrDriverService { get; set; }
        public bool WindowsBuildCompatible { get; set; } = true;
        public string HardwareOrFeatureDependency { get; set; } = string.Empty;

        public string ClassificationState { get; set; } = ServiceClassificationStates.UNKNOWN;
        public string AiClassificationState { get; set; } = ServiceClassificationStates.UNKNOWN;
        public string TargetStartType { get; set; } = string.Empty;
        public bool SafeToStopRuntime { get; set; }
        public bool SafeToModifyStartup { get; set; }
        public double SafetyConfidence { get; set; } = 0.95;

        public bool IsProtected { get; set; }
        public bool IsReducible { get; set; }
        public bool IsAlreadyOptimal { get; set; }
        public string Category { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string ExclusionReason { get; set; } = string.Empty;
        public string ProposedAction { get; set; } = string.Empty;
    }

    /// <summary>
    /// Hardware-, workload-, and dependency-aware Windows Service Discovery & Classification Engine.
    /// Reuses SystemProcessServiceDiscovery's cached single-pass SCM dependency graph and SafetyKernel S01-S07 rules.
    /// Fails closed on unknown, kernel, protected, or hardware/workload-dependent services.
    /// </summary>
    public class ServiceDependencyEngine
    {
        private readonly SystemProcessServiceDiscovery _discoveryEngine;

        public Func<IReadOnlyList<DiscoveredServiceInfo>>? DiscoveryOverrideForTests { get; set; }
        public Func<ServiceEnvironmentContext>? EnvironmentOverrideForTests { get; set; }

        public ServiceDependencyEngine(SystemProcessServiceDiscovery? discoveryEngine = null)
        {
            _discoveryEngine = discoveryEngine ?? new SystemProcessServiceDiscovery();
        }

        private sealed record SafeServicePolicyRule(
            string Rationale,
            string TargetStartMode,
            bool AllowRuntimeStop,
            bool IsConditional,
            int MinBuild = 0,
            string? HardwareFeatureGate = null);

        // Positively verified safe-to-optimize background services (telemetry, consumer diagnostics, retail demo, standalone offline files, unused updaters)
        private static readonly Dictionary<string, SafeServicePolicyRule> VerifiedSafeServiceRules = new(StringComparer.OrdinalIgnoreCase)
        {
            // Core OS telemetry, feedback & legacy tracing (always safe on consumer PCs)
            ["DiagTrack"] = new("Connected User Experiences and Telemetry", "Disabled", true, false),
            ["dmwappushservice"] = new("Device Management WAP Push Routing Service", "Disabled", true, false),
            ["RetailDemo"] = new("Windows Retail Demo Service", "Disabled", true, false),
            ["MapsBroker"] = new("Downloaded Maps Manager Service", "Disabled", true, false),
            ["lfsvc"] = new("Geolocation Service", "Disabled", true, false),
            ["SensorService"] = new("Sensor Service", "Disabled", true, true, HardwareFeatureGate: "TouchOrTablet"),
            ["SensrSvc"] = new("Sensor Monitoring Service", "Disabled", true, true, HardwareFeatureGate: "TouchOrTablet"),
            ["SensorDataService"] = new("Sensor Data Service", "Disabled", true, true, HardwareFeatureGate: "TouchOrTablet"),
            ["wisvc"] = new("Windows Insider Service", "Disabled", true, false),
            ["RemoteRegistry"] = new("Remote Registry Service", "Disabled", true, false),
            ["WerSvc"] = new("Windows Error Reporting Service", "Disabled", true, false),
            ["RpcLocator"] = new("Legacy RPC Locator Service", "Disabled", true, false),
            ["WpcMonSvc"] = new("Parental Controls Monitoring Service", "Disabled", true, false),
            ["InventorySvc"] = new("Windows Compatibility Inventory Collector", "Disabled", true, false),
            ["whesvc"] = new("Windows Health Experience Service", "Disabled", true, false),
            ["PcaSvc"] = new("Program Compatibility Assistant Service", "Manual", false, false),
            ["OneSyncSvc"] = new("Windows Sync Host Background Service", "Disabled", false, false),
            ["WpnUserService"] = new("Windows Push Notifications User Service", "Manual", false, false),
            ["UdkUserSvc"] = new("User Data Access Background Service", "Manual", false, false),

            // Feature / Build / Hardware Conditional Services (require positive environment check)
            ["WSAIFabricSvc"] = new("Windows AI Fabric Service (Win11 24H2+)", "Manual", false, true, MinBuild: 26100),
            ["StorSvc"] = new("Storage Service (on-demand Manual startup; never force-stopped)", "Manual", false, true),
            ["CscService"] = new("Offline Files Service (standalone non-domain PCs only)", "Disabled", true, true, HardwareFeatureGate: "NonDomain"),
            ["TabletInputService"] = new("Touch Keyboard and Handwriting Panel Service (non-touch systems only)", "Disabled", true, true, HardwareFeatureGate: "NoTouchScreen"),
            ["WbioSrvc"] = new("Windows Biometric Service (on-demand Manual when biometrics absent)", "Manual", false, true, HardwareFeatureGate: "NoBiometrics"),
            ["XblAuthManager"] = new("Xbox Live Auth Manager (on-demand Manual outside active gaming)", "Manual", false, true, HardwareFeatureGate: "NotGamingActive"),
            ["XblGameSave"] = new("Xbox Live Game Save (on-demand Manual outside active gaming)", "Manual", false, true, HardwareFeatureGate: "NotGamingActive"),
            ["XboxNetApiSvc"] = new("Xbox Live Networking Service (on-demand Manual outside active gaming)", "Manual", false, true, HardwareFeatureGate: "NotGamingActive"),

            // Third-party background auto-updaters (Protected vendors excluded; host app checked before disabling)
            ["GoogleUpdate"] = new("Google Update Background Service", "Disabled", true, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["gupdate"] = new("Google Update Service (gupdate)", "Disabled", true, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["gupdatem"] = new("Google Update Service (gupdatem)", "Disabled", true, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["edgeupdate"] = new("Microsoft Edge Update Service", "Manual", false, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["edgeupdatem"] = new("Microsoft Edge Update Service (edgeupdatem)", "Manual", false, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["Opera Scheduled Autoupdate"] = new("Opera Scheduled Autoupdate Service", "Disabled", true, true, HardwareFeatureGate: "NoActiveAppHost"),
            ["DropboxUpdate"] = new("Dropbox Update Service", "Disabled", true, true, HardwareFeatureGate: "NoActiveAppHost")
        };

        // Dedicated Windows Update ownership exclusion (§9: controlled exclusively via debloat.wu.persistent_disable)
        public static readonly HashSet<string> WindowsUpdateOwnedServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "wuauserv", "UsoSvc", "BITS", "WaaSMedicSvc", "TrustedInstaller", "DoSvc"
        };

        public static bool IsWindowsUpdateOwnedService(string serviceName)
            => !string.IsNullOrWhiteSpace(serviceName) && WindowsUpdateOwnedServices.Contains(serviceName);

        // Fail-closed protection set covering critical Windows subsystems, security, update, networking, audio, input, display, print & virtualization
        private static readonly HashSet<string> CriticalKeepEnabledServices = new(StringComparer.OrdinalIgnoreCase)
        {
            // Security & Anti-cheat
            "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "wscsvc", "mpssvc", "BFE",
            "EasyAntiCheat", "BEService", "vgc", "vgk",
            // Windows Update & Servicing
            "wuauserv", "UsoSvc", "BITS", "WaaSMedicSvc", "TrustedInstaller", "DoSvc",
            // Core OS Infrastructure, RPC, DCOM, PnP, Power, WMI, Scheduler, Crypto, User Profiles, Storage
            "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay", "Power", "EventLog", "EventSystem",
            "Winmgmt", "Schedule", "CryptSvc", "ProfSvc", "gpsvc", "LSM", "SamSs", "KeyIso", "VaultSvc",
            "BrokerInfrastructure", "SystemEventsBroker", "TimeBrokerSvc", "StateRepository",
            "CoreMessagingRegistrar", "FontCache", "msiserver", "W32Time", "vds", "VSS", "swprv", "UserManager",
            // Networking, DNS, DHCP, NLA, Workstation, Wi-Fi
            "Dhcp", "Dnscache", "NlaSvc", "netprofm", "nsi", "LanmanWorkstation", "LanmanServer",
            "WlanSvc", "WwanSvc", "Netman", "WinHttpAutoProxySvc", "iphlpsvc",
            // Audio, HID Input, GPU & Display
            "AudioSrv", "AudioEndpointBuilder", "hidserv", "DispBrokerDesktopSvc", "FrameServer",
            "nvcontainer", "NVDisplay.ContainerLocalSystem", "AMDRSServ", "RtkAudioService64",
            // Hardware & Virtualization / Printing / Remote Access infrastructure protected by default
            "Spooler", "PrintNotify", "bthserv", "BTAGService", "HvHost", "vmcompute", "vmms",
            "LxssManager", "WSLService", "TermService", "SessionEnv", "UmRdpService"
        };

        public static bool IsServiceReducible(string serviceName, string? displayName = null)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return false;
            if (CriticalKeepEnabledServices.Contains(serviceName))
                return false;
            if (ProtectedApplicationPolicy.Instance.IsServiceProtected(serviceName, displayName))
                return false;
            return MatchRule(serviceName) != null;
        }

        public bool HasVerifiedSafeRule(string serviceName)
            => !string.IsNullOrWhiteSpace(serviceName) &&
               !CriticalKeepEnabledServices.Contains(serviceName) &&
               !IsWindowsUpdateOwnedService(serviceName) &&
               MatchRule(serviceName) != null;

        private static SafeServicePolicyRule? MatchRule(string serviceName)
        {
            if (VerifiedSafeServiceRules.TryGetValue(serviceName, out var exact))
                return exact;

            foreach (var kvp in VerifiedSafeServiceRules)
            {
                if (serviceName.StartsWith(kvp.Key + "_", StringComparison.OrdinalIgnoreCase))
                    return kvp.Value;
            }
            return null;
        }

        public ServiceEnvironmentContext CaptureEnvironmentContextFromSnapshot(SystemDiscoverySnapshot snapshot)
        {
            if (EnvironmentOverrideForTests != null)
                return EnvironmentOverrideForTests();

            var procIds = snapshot.Processes
                .Select(p => new ProcessIdentityDto
                {
                    ProcessId = p.Identity.ProcessId,
                    ProcessName = p.Identity.ProcessName,
                    ExecutablePath = p.Identity.ExecutablePath
                })
                .ToList();
            return CaptureEnvironmentContext(procIds);
        }

        public ServiceEnvironmentContext CaptureEnvironmentContext(IReadOnlyList<ProcessIdentityDto>? liveProcesses = null)
        {
            if (EnvironmentOverrideForTests != null)
                return EnvironmentOverrideForTests();

            var hw = HardwareDetectionService.Instance.GetSnapshot();
            WorkloadStatus workloads;
            if (liveProcesses != null)
            {
                workloads = new WorkloadDetectionEngine().DetectActiveWorkloads(
                    liveProcesses.Select(p => p.ProcessName).Where(n => !string.IsNullOrWhiteSpace(n)));
            }
            else
            {
                var procs = Process.GetProcesses();
                try
                {
                    workloads = new WorkloadDetectionEngine().DetectActiveWorkloads(procs);
                }
                finally
                {
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                }
            }

            var ctx = new ServiceEnvironmentContext
            {
                WindowsBuildNumber = ReadWindowsBuildNumber(),
                IsDomainJoined = IsDomainJoinedWorkstation(),
                HasAudioDevice = hw.HasAudioDevice,
                HasTouchScreen = hw.HasTouchScreen,
                HasBluetoothHardwareOrDevices = DetectBluetoothPresent(),
                HasBiometricHardware = DetectBiometricsPresent(),
                HasPrintersOrSpoolerActive = DetectConfiguredPrintersPresent(),
                HasCameraHardware = true, // Conservative fail-closed default for FrameServer unless camera absent
                HasWifiAdapterActive = DetectActiveWifiAdapter(),
                HasVirtualizationActive = workloads.IsEmulatorDetected || DetectVirtualizationActive(liveProcesses),
                HasActiveRemoteSession = DetectActiveRemoteSession(),
                IsGamingActive = workloads.IsGamingDetected,
                IsEditingActive = workloads.IsEditingDetected,
                IsEmulatorActive = workloads.IsEmulatorDetected
            };

            if (liveProcesses != null)
            {
                foreach (var p in liveProcesses)
                {
                    if (!string.IsNullOrWhiteSpace(p.ProcessName))
                        ctx.ActiveUserAppProcessNames.Add(p.ProcessName);
                }
            }

            return ctx;
        }

        public List<ServiceIntelligenceItem> ScanServices()
            => ScanServicesWithTelemetry(out _, out _);

        public List<ServiceIntelligenceItem> ScanServicesWithTelemetry(
            out long discoveryMs,
            out long eligibilityMs,
            IReadOnlyList<ProcessIdentityDto>? liveProcesses = null)
        {
            var swDisc = Stopwatch.StartNew();
            IReadOnlyList<DiscoveredServiceInfo> discovered = DiscoveryOverrideForTests != null
                ? DiscoveryOverrideForTests()
                : _discoveryEngine.DiscoverAllServices();
            swDisc.Stop();
            discoveryMs = swDisc.ElapsedMilliseconds;

            var swElig = Stopwatch.StartNew();
            var envCtx = CaptureEnvironmentContext(liveProcesses);
            var envInfo = EnvironmentDetector.Instance.CurrentInfo;
            var results = new List<ServiceIntelligenceItem>(discovered.Count);

            foreach (var svc in discovered)
            {
                results.Add(ClassifyDiscoveredService(svc, envCtx, envInfo));
            }
            ApplyDependencyProtection(discovered, results, liveProcesses);
            swElig.Stop();
            eligibilityMs = swElig.ElapsedMilliseconds;
            return results;
        }

        /// <summary>Test seam: loaded-module paths of a running protected process (default reads the live process).</summary>
        public Func<ProcessIdentityDto, IReadOnlyList<string>>? LoadedModulesProviderForTests { get; set; }

        /// <summary>
        /// Fail-closed dependency pass: services required by, hosted with, or living beside a protected application
        /// (service graph, shared host executables, running process tree, loaded plugin/helper modules) are BLOCKED
        /// even when no vendor profile names them directly. Never raises eligibility.
        /// </summary>
        private void ApplyDependencyProtection(
            IReadOnlyList<DiscoveredServiceInfo> discovered,
            List<ServiceIntelligenceItem> results,
            IReadOnlyList<ProcessIdentityDto>? liveProcesses)
        {
            try
            {
                var facts = discovered.Select(s => new ProtectedApplicationPolicy.ServiceDependencyFact(
                    s.ServiceName, s.DisplayName, s.BinaryPath, s.Publisher,
                    s.DependsOnServices ?? new List<string>())).ToList();

                var blocked = ProtectedApplicationPolicy.Instance.FindDependencyProtectedServices(
                    facts,
                    liveProcesses ?? Array.Empty<ProcessIdentityDto>(),
                    LoadedModulesProviderForTests ?? ReadLoadedModulePaths);

                if (blocked.Count == 0) return;
                foreach (var item in results)
                {
                    if (!blocked.TryGetValue(item.ServiceName, out var why)) continue;
                    item.IsProtected = true;
                    item.IsReducible = false;
                    item.IsAlreadyOptimal = false;
                    item.SafeToStopRuntime = false;
                    item.SafeToModifyStartup = false;
                    item.ClassificationState = ServiceClassificationStates.BLOCKED;
                    item.AiClassificationState = ServiceClassificationStates.BLOCKED;
                    item.Category = "PROTECTED_SERVICE";
                    item.Reason = why;
                    item.ExclusionReason = why;
                    item.ProposedAction = "Keep Protected (Application Dependency)";
                }
            }
            catch
            {
                // Dependency evidence is additive; an evaluation failure must not weaken existing protections.
            }
        }

        private static IReadOnlyList<string> ReadLoadedModulePaths(ProcessIdentityDto p)
        {
            var paths = new List<string>();
            try
            {
                using var proc = Process.GetProcessById(p.ProcessId);
                foreach (ProcessModule m in proc.Modules)
                {
                    try { if (!string.IsNullOrEmpty(m.FileName)) paths.Add(m.FileName); } catch { }
                }
            }
            catch { }
            return paths;
        }

        /// <summary>
        /// Authoritative shared evaluation for AI Process Killer, reusing Core Optimization's single discovery
        /// &amp; dependency rules while enforcing runtime-stop vs persistent-startup separation, trigger-start
        /// preservation, Windows Update ownership exclusion, and cross-engine applied state idempotency.
        /// </summary>
        public ServiceIntelligenceItem EvaluateServiceForAiProcessKiller(
            DiscoveredServiceInfo svc,
            ServiceEnvironmentContext envCtx,
            EnvironmentInfo envInfo,
            GlobalAppliedStateManager? appliedState = null)
        {
            var item = ClassifyDiscoveredService(svc, envCtx, envInfo);

            // Windows Update ownership exclusion (§9)
            if (IsWindowsUpdateOwnedService(svc.ServiceName))
            {
                item.IsProtected = true;
                item.IsReducible = false;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ClassificationState = ServiceClassificationStates.KEEP_ENABLED;
                item.AiClassificationState = ServiceClassificationStates.KEEP_ENABLED;
                item.Category = "PROTECTED_SERVICE";
                item.Reason = "Owned by Windows Update Control Coordinator (debloat.wu.persistent_disable); excluded from AI Process Killer.";
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "Keep Protected (Windows Update Owner)";
                return item;
            }

            // Fail closed on blocked / protected / unknown services
            if (item.ClassificationState == ServiceClassificationStates.BLOCKED)
            {
                item.AiClassificationState = ServiceClassificationStates.BLOCKED;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "Blocked (Safety / Policy / Dependency)";
                return item;
            }

            if (item.IsProtected || item.ClassificationState == ServiceClassificationStates.KEEP_ENABLED)
            {
                item.AiClassificationState = ServiceClassificationStates.KEEP_ENABLED;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "Keep Enabled (Protected)";
                return item;
            }

            if (item.ClassificationState == ServiceClassificationStates.UNKNOWN)
            {
                item.AiClassificationState = ServiceClassificationStates.UNKNOWN;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "Skip (Unknown Service — Fail Closed)";
                return item;
            }

            // Cross-engine state check (§4, §11): if Core Optimization (or prior run) already applied target, report ALREADY_OPTIMIZED
            var stateMgr = appliedState ?? GlobalAppliedStateManager.Instance;
            string canonicalTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", svc.ServiceName);
            stateMgr.TryGetRecord(canonicalTarget, out var existingRecord);

            if (item.ClassificationState == ServiceClassificationStates.ALREADY_OPTIMIZED || item.IsAlreadyOptimal)
            {
                item.AiClassificationState = ServiceClassificationStates.ALREADY_OPTIMIZED;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                if (existingRecord != null && !string.IsNullOrWhiteSpace(existingRecord.AppliedByModule))
                {
                    item.Reason = $"Already optimized by {existingRecord.AppliedByModule} ({item.Reason})";
                }
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "No Action (Already Optimized)";
                return item;
            }

            // Hardware / workload conditional gate unmet
            if (item.ClassificationState == ServiceClassificationStates.CONDITIONAL && !item.IsReducible)
            {
                item.AiClassificationState = ServiceClassificationStates.CONDITIONAL;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = item.Reason;
                item.ProposedAction = "Skip (Hardware / Workload Dependency Active)";
                return item;
            }

            bool isRunning = svc.RunningState == ServiceRunningState.Running;
            bool acceptsStop = !isRunning || svc.ControlsAccepted == 0 || (svc.ControlsAccepted & 0x00000001u) != 0;
            bool canStopRuntime = item.SafeToStopRuntime && acceptsStop && item.RunningDependentServices.Count == 0;

            // Trigger-start preservation (§3B): never force Disabled on trigger-start services unless documented Manual preserves triggers
            if (svc.IsTriggerStart)
            {
                bool documentedManual = item.TargetStartType.Equals("Manual", StringComparison.OrdinalIgnoreCase);
                if (documentedManual && svc.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart)
                {
                    item.AiClassificationState = ServiceClassificationStates.SAFE_TO_STOP_AND_DISABLE;
                    item.SafeToStopRuntime = canStopRuntime;
                    item.SafeToModifyStartup = true;
                    item.TargetStartType = "Manual";
                    item.ProposedAction = canStopRuntime && isRunning
                        ? "Stop & Set Manual (Preserve Trigger-Start)"
                        : "Set Manual (Preserve Trigger-Start)";
                    return item;
                }

                if (isRunning && canStopRuntime)
                {
                    item.AiClassificationState = ServiceClassificationStates.SAFE_TO_STOP_ONLY;
                    item.SafeToStopRuntime = true;
                    item.SafeToModifyStartup = false;
                    item.TargetStartType = svc.StartupType.ToString();
                    item.ExclusionReason = "Trigger-start configuration preserved; runtime stop only.";
                    item.ProposedAction = "Stop Only (Preserve Trigger-Start Startup)";
                    return item;
                }

                item.IsReducible = false;
                item.AiClassificationState = ServiceClassificationStates.CONDITIONAL;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = "Trigger-start service preserved; startup not forced to Disabled.";
                item.Reason = item.ExclusionReason;
                item.ProposedAction = "Skip (Trigger-Start Preserved)";
                return item;
            }

            // Running service whose policy prohibits runtime stop (e.g. WpnUserService shared user host) -> do not stop unsafely in AI Process Killer
            if (isRunning && !canStopRuntime)
            {
                item.IsReducible = false;
                item.AiClassificationState = ServiceClassificationStates.CONDITIONAL;
                item.SafeToStopRuntime = false;
                item.SafeToModifyStartup = false;
                item.ExclusionReason = $"Active running service '{svc.ServiceName}' requires user-session continuity or lacks stop capability; runtime cleanup skipped.";
                item.Reason = item.ExclusionReason;
                item.ProposedAction = "Skip (Runtime Continuity Required)";
                return item;
            }

            // Positively verified unnecessary non-trigger service -> safe to stop (if running) & disable startup (Disabled or documented Manual)
            if (item.IsReducible)
            {
                item.AiClassificationState = ServiceClassificationStates.SAFE_TO_STOP_AND_DISABLE;
                item.SafeToStopRuntime = canStopRuntime;
                item.SafeToModifyStartup = true;
                item.ProposedAction = isRunning && canStopRuntime
                    ? $"Stop Service & Set {item.TargetStartType}"
                    : $"Set Startup {item.TargetStartType}";
                return item;
            }

            item.AiClassificationState = ServiceClassificationStates.UNKNOWN;
            item.SafeToStopRuntime = false;
            item.SafeToModifyStartup = false;
            item.ExclusionReason = item.Reason;
            item.ProposedAction = "Skip (Fail Closed)";
            return item;
        }

        private static ServiceIntelligenceItem ClassifyDiscoveredService(
            DiscoveredServiceInfo svc,
            ServiceEnvironmentContext envCtx,
            EnvironmentInfo envInfo)
        {
            string sName = svc.ServiceName;
            string dName = string.IsNullOrWhiteSpace(svc.DisplayName) ? sName : svc.DisplayName;
            bool isKernelOrDriver = (svc.ServiceType & 0x00000003u) != 0 ||
                                    svc.RawStartType == 1 ||
                                    (svc.RawStartType == 0 && svc.StartupType == ServiceStartupType.Unknown);
            string startStr = svc.StartupType.ToString();

            var item = new ServiceIntelligenceItem
            {
                ServiceName = sName,
                DisplayName = dName,
                Description = svc.Description,
                Status = svc.RunningState.ToString(),
                StartType = startStr,
                IsDelayedAutoStart = svc.IsDelayedAutoStart,
                HasTriggerStart = svc.IsTriggerStart,
                ServiceAccount = svc.ServiceAccount,
                BinaryPath = svc.BinaryPath,
                HostingPid = svc.HostingProcessId,
                HostingProcessName = svc.HostingProcessName,
                DependsOn = svc.DependsOnServices ?? new List<string>(),
                DependentServices = svc.DependentServices ?? new List<string>(),
                RunningDependentServices = svc.RunningDependentServices ?? new List<string>(),
                ServiceGroup = svc.ServiceGroup,
                ServiceType = svc.ServiceType,
                ControlsAccepted = svc.ControlsAccepted,
                RawStartType = svc.RawStartType,
                IsKernelOrDriverService = isKernelOrDriver
            };

            // 1. Fail-closed protection checks: Kernel/Driver, Per-User Instance, Core OS, Protected Apps, HardProtectRegistry
            var appMatch = ProtectedApplicationPolicy.Instance.EvaluateService(sName, dName, svc.BinaryPath, svc.Publisher);
            bool hardProtected = HardProtectRegistry.Instance.IsServiceHardProtected(sName, envInfo.IsLaptop, envInfo.SystemManufacturer, out string hpCat);
            if ((svc.ServiceType & 0x00000080u) != 0)
            {
                item.ClassificationState = ServiceClassificationStates.CONDITIONAL;
                item.Category = "CONDITIONAL";
                item.HardwareOrFeatureDependency = "Per-User Session Service Instance";
                item.SafeToStopRuntime = false;
                item.Reason = "Per-user session service instance (_LUID) managed dynamically by Windows per logon session; skipped for safety and persistence.";
                return item;
            }
            if (isKernelOrDriver || CriticalKeepEnabledServices.Contains(sName))
            {
                item.IsProtected = true;
                item.ClassificationState = ServiceClassificationStates.KEEP_ENABLED;
                item.Category = "PROTECTED_SERVICE";
                item.Reason = isKernelOrDriver
                    ? "Kernel / file-system driver or boot/system-start service cannot be automatically disabled."
                    : "Critical Windows subsystem / Security / Network / Audio / Hardware / Virtualization service.";
                return item;
            }

            if (appMatch.IsProtected || hardProtected)
            {
                item.IsProtected = true;
                item.ClassificationState = ServiceClassificationStates.BLOCKED;
                item.Category = "PROTECTED_SERVICE";
                item.Reason = appMatch.IsProtected ? appMatch.Reason : $"Blocked by HardProtectRegistry [{hpCat}].";
                return item;
            }

            // 2. Match against positively verified safe service catalog
            var rule = MatchRule(sName);
            if (rule == null)
            {
                item.ClassificationState = ServiceClassificationStates.UNKNOWN;
                item.Category = "UNKNOWN";
                item.Reason = "Insufficient evidence to classify service as safe to disable; fail-closed protection active.";
                return item;
            }

            item.TargetStartType = rule.TargetStartMode;
            item.SafeToStopRuntime = rule.AllowRuntimeStop;

            // 3. Windows build compatibility check (fail closed when build requirement cannot be verified)
            if (rule.MinBuild > 0 && envCtx.WindowsBuildNumber <= 0)
            {
                item.WindowsBuildCompatible = false;
                item.ClassificationState = ServiceClassificationStates.BLOCKED;
                item.Category = "INELIGIBLE";
                item.Reason = $"Unable to verify Windows build >= {rule.MinBuild} (detected unknown build); fail-closed protection active.";
                return item;
            }
            if (rule.MinBuild > 0 && envCtx.WindowsBuildNumber < rule.MinBuild)
            {
                item.WindowsBuildCompatible = false;
                item.ClassificationState = ServiceClassificationStates.BLOCKED;
                item.Category = "INELIGIBLE";
                item.Reason = $"Requires Windows build >= {rule.MinBuild} (detected {envCtx.WindowsBuildNumber}).";
                return item;
            }

            // 4. Running dependent services check (cannot safely disable/stop while dependents run)
            if (item.RunningDependentServices.Count > 0)
            {
                item.IsProtected = true;
                item.ClassificationState = ServiceClassificationStates.BLOCKED;
                item.Category = "PROTECTED_SERVICE";
                item.Reason = $"Required by active running dependent service(s): {string.Join(", ", item.RunningDependentServices.Take(3))}.";
                return item;
            }

            // 5. Idempotency check BEFORE mutating (already optimized stays ALREADY_OPTIMIZED even on subsequent scans)
            bool targetManual = rule.TargetStartMode.Equals("Manual", StringComparison.OrdinalIgnoreCase);
            bool alreadyConfigured = targetManual
                ? (svc.RawStartType == 3 || svc.RawStartType == 4 || svc.StartupType is ServiceStartupType.Manual or ServiceStartupType.Disabled)
                : (svc.RawStartType == 4 || svc.StartupType == ServiceStartupType.Disabled) &&
                  (svc.RunningState is ServiceRunningState.Stopped or ServiceRunningState.StopPending || !rule.AllowRuntimeStop);

            if (alreadyConfigured)
            {
                item.IsReducible = true;
                item.IsAlreadyOptimal = true;
                item.ClassificationState = ServiceClassificationStates.ALREADY_OPTIMIZED;
                item.Category = "Background Workload";
                item.Reason = targetManual
                    ? $"Already configured for {svc.StartupType} startup (no modification needed)."
                    : $"Already Disabled ({svc.RunningState}).";
                return item;
            }

            // 6. Hardware, feature & active-workload conditional checks (§7)
            if (!EvaluateConditionalGate(sName, rule, envCtx, out string gateDep, out string gateReason))
            {
                item.HardwareOrFeatureDependency = gateDep;
                item.ClassificationState = ServiceClassificationStates.CONDITIONAL;
                item.Category = "CONDITIONAL";
                item.Reason = gateReason;
                return item;
            }

            // 7. Positively verified safe to optimize automatically
            item.IsReducible = true;
            item.ClassificationState = rule.IsConditional
                ? ServiceClassificationStates.CONDITIONAL
                : ServiceClassificationStates.SAFE_TO_DISABLE;
            item.Category = "Background Workload";
            item.Reason = rule.Rationale;
            return item;
        }

        private static bool EvaluateConditionalGate(
            string serviceName,
            SafeServicePolicyRule rule,
            ServiceEnvironmentContext envCtx,
            out string dependencyName,
            out string blockReason)
        {
            dependencyName = string.Empty;
            blockReason = string.Empty;

            switch (rule.HardwareFeatureGate)
            {
                case "NonDomain":
                    if (envCtx.IsDomainJoined)
                    {
                        dependencyName = "Active Directory Domain";
                        blockReason = "Domain-joined workstation — Offline Files protected for corporate network folder sync.";
                        return false;
                    }
                    break;

                case "NoTouchScreen":
                case "TouchOrTablet":
                    if (envCtx.HasTouchScreen)
                    {
                        dependencyName = "Touchscreen / Digitizer Hardware";
                        blockReason = "Touchscreen or digitizer input hardware detected; keeping touch/sensor service active.";
                        return false;
                    }
                    break;

                case "NoBiometrics":
                    if (envCtx.HasBiometricHardware)
                    {
                        dependencyName = "Biometric Sensor / WinBio Enrollment";
                        blockReason = "Biometric hardware or enrolled credentials detected; Windows Biometric Service preserved.";
                        return false;
                    }
                    break;

                case "NotGamingActive":
                    if (envCtx.IsGamingActive || envCtx.IsEmulatorActive)
                    {
                        dependencyName = "Active Gaming / Emulator Session";
                        blockReason = "Gaming or emulator workload currently active; Xbox Live services preserved.";
                        return false;
                    }
                    break;

                case "NoActiveAppHost":
                    if (serviceName.StartsWith("edgeupdate", StringComparison.OrdinalIgnoreCase) &&
                        envCtx.ActiveUserAppProcessNames.Contains("msedge"))
                    {
                        dependencyName = "Microsoft Edge";
                        blockReason = "Microsoft Edge is actively running in user session.";
                        return false;
                    }
                    if ((serviceName.Contains("google", StringComparison.OrdinalIgnoreCase) || serviceName.StartsWith("gupdate", StringComparison.OrdinalIgnoreCase)) &&
                        envCtx.ActiveUserAppProcessNames.Contains("chrome"))
                    {
                        dependencyName = "Google Chrome";
                        blockReason = "Google Chrome is actively running in user session.";
                        return false;
                    }
                    break;
            }

            if (envCtx.HasActiveRemoteSession &&
                (serviceName.Equals("TermService", StringComparison.OrdinalIgnoreCase) ||
                 serviceName.Equals("UmRdpService", StringComparison.OrdinalIgnoreCase) ||
                 serviceName.Equals("SessionEnv", StringComparison.OrdinalIgnoreCase)))
            {
                dependencyName = "Active Remote Desktop Session";
                blockReason = "Active RDP/remote session detected.";
                return false;
            }

            return true;
        }

        public List<OptimizationCandidateDto> GenerateCandidates(List<ServiceIntelligenceItem> services)
        {
            var candidates = new List<OptimizationCandidateDto>();

            foreach (var s in services)
            {
                bool isProtectedOrBlocked = s.IsProtected ||
                                            s.ClassificationState == ServiceClassificationStates.KEEP_ENABLED ||
                                            s.ClassificationState == ServiceClassificationStates.BLOCKED ||
                                            ProtectedApplicationPolicy.Instance.IsServiceProtected(s.ServiceName, s.DisplayName, s.BinaryPath);

                // Never emit protected or unknown services into Core Optimization plan.Candidates
                if (isProtectedOrBlocked)
                {
                    continue;
                }

                if (s.ClassificationState == ServiceClassificationStates.UNKNOWN && !s.IsReducible && !s.IsAlreadyOptimal)
                {
                    continue;
                }

                // Unverified CONDITIONAL services are emitted as INELIGIBLE (IsSelected=false) for transparent reporting without executing
                bool isUnmetConditional = s.ClassificationState == ServiceClassificationStates.CONDITIONAL && !s.IsReducible;

                bool targetManual = s.TargetStartType.Equals("Manual", StringComparison.OrdinalIgnoreCase) ||
                                    IsManualOnlyBackgroundService(s.ServiceName);
                string targetStartMode = string.IsNullOrWhiteSpace(s.TargetStartType)
                    ? (targetManual ? "Manual" : "Disabled")
                    : s.TargetStartType;

                if (s.IsAlreadyOptimal || s.ClassificationState == ServiceClassificationStates.ALREADY_OPTIMIZED)
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = $"SVC_{s.ServiceName}",
                        TargetType = "Service",
                        TargetIdentifier = s.ServiceName,
                        DisplayName = $"Service: {s.DisplayName}",
                        Category = "Background Workload",
                        RiskLevel = ProcessRisk.SAFE_TO_TERMINATE,
                        InitialState = s.StartType,
                        TargetState = targetStartMode,
                        Reason = s.Reason,
                        SafetyConfidence = 1.0,
                        IsSelected = false,
                        IsAlreadyOptimal = true,
                        IsPersistent = true,
                        Classification = "AlreadyOptimized",
                        EligibilityStatus = OptimizationEligibilityStatus.ALREADY_OPTIMAL,
                        EligibilityExplanation = s.Reason,
                        ServiceClassification = ServiceClassificationStates.ALREADY_OPTIMIZED,
                        CurrentRunningState = s.Status,
                        DelayedAutoStart = s.IsDelayedAutoStart,
                        TriggerStart = s.HasTriggerStart,
                        HostingProcessName = s.HostingProcessName,
                        Dependencies = s.RunningDependentServices.ToList(),
                        BackendHandler = "ServiceDependencyEngine / Win32 SCM",
                        VerificationMethod = $"Registry Start & SCM Readback ({targetStartMode})"
                    });
                    continue;
                }

                if (isUnmetConditional)
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = $"SVC_{s.ServiceName}",
                        TargetType = "Service",
                        TargetIdentifier = s.ServiceName,
                        DisplayName = $"Service: {s.DisplayName}",
                        Category = "Background Workload",
                        RiskLevel = ProcessRisk.WORKLOAD_DEPENDENCY,
                        InitialState = s.StartType,
                        TargetState = targetStartMode,
                        Reason = s.Reason,
                        SafetyConfidence = 0.0,
                        IsSelected = false,
                        IsProtectedFromOptimization = false,
                        IsPersistent = true,
                        Classification = "Conditional",
                        EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                        ExclusionExplanation = s.Reason,
                        ServiceClassification = s.ClassificationState,
                        CurrentRunningState = s.Status,
                        DelayedAutoStart = s.IsDelayedAutoStart,
                        TriggerStart = s.HasTriggerStart,
                        HostingProcessName = s.HostingProcessName,
                        Dependencies = s.RunningDependentServices.ToList(),
                        BackendHandler = "ServiceDependencyEngine / Win32 SCM",
                        VerificationMethod = $"Registry Start & SCM Readback ({targetStartMode})"
                    });
                    continue;
                }

                if (s.IsReducible)
                {
                    candidates.Add(new OptimizationCandidateDto
                    {
                        CandidateId = $"SVC_{s.ServiceName}",
                        TargetType = "Service",
                        TargetIdentifier = s.ServiceName,
                        DisplayName = $"Service: {s.DisplayName}",
                        Category = "Background Workload",
                        RiskLevel = ProcessRisk.SAFE_TO_TERMINATE,
                        InitialState = s.StartType,
                        TargetState = targetStartMode,
                        Reason = targetManual
                            ? $"Switch background service from {s.StartType} to Manual on-demand startup: {s.Reason}"
                            : $"Disable unnecessary background service: {s.Reason}",
                        SafetyConfidence = s.SafetyConfidence,
                        IsSelected = true,
                        IsPersistent = true,
                        ServiceClassification = s.ClassificationState,
                        CurrentRunningState = s.Status,
                        DelayedAutoStart = s.IsDelayedAutoStart,
                        TriggerStart = s.HasTriggerStart,
                        HostingProcessName = s.HostingProcessName,
                        SafeToStopRuntime = s.SafeToStopRuntime,
                        Dependencies = s.DependsOn.ToList()
                    });
                }
            }

            return candidates;
        }

        private static bool IsManualOnlyBackgroundService(string serviceName)
            => MatchRule(serviceName) is { } r &&
               r.TargetStartMode.Equals("Manual", StringComparison.OrdinalIgnoreCase);

        private static int ReadWindowsBuildNumber()
        {
            int build = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity().Build;
            return build > 0 ? build : Environment.OSVersion.Version.Build;
        }

        private static bool DetectBluetoothPresent()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices", false);
                if (k != null && k.SubKeyCount > 0) return true;
                using var r = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\BTH", false);
                return r != null && r.SubKeyCount > 0;
            }
            catch { return false; }
        }

        private static bool DetectBiometricsPresent()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WbioSrvc\Databases", false);
                return k != null && k.SubKeyCount > 0;
            }
            catch { return false; }
        }

        private static bool DetectConfiguredPrintersPresent()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Print\Printers", false);
                if (k == null) return false;
                foreach (string name in k.GetSubKeyNames())
                {
                    if (!name.Contains("Microsoft Print to PDF", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("Microsoft XPS", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("OneNote", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("Fax", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool DetectActiveWifiAdapter()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        ni.OperationalStatus == OperationalStatus.Up)
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool DetectVirtualizationActive(IReadOnlyList<ProcessIdentityDto>? liveProcesses)
        {
            if (liveProcesses != null)
            {
                foreach (var p in liveProcesses)
                {
                    if (p.ProcessName.Equals("vmmem", StringComparison.OrdinalIgnoreCase) ||
                        p.ProcessName.Equals("vmcompute", StringComparison.OrdinalIgnoreCase) ||
                        p.ProcessName.Equals("wsl", StringComparison.OrdinalIgnoreCase) ||
                        p.ProcessName.Equals("vmware-vmx", StringComparison.OrdinalIgnoreCase) ||
                        p.ProcessName.Equals("VBoxHeadless", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static bool DetectActiveRemoteSession()
        {
            try
            {
                string? sessName = Environment.GetEnvironmentVariable("SESSIONNAME");
                if (!string.IsNullOrWhiteSpace(sessName) && sessName.StartsWith("RDP-", StringComparison.OrdinalIgnoreCase))
                    return true;
                var rdpProcs = Process.GetProcessesByName("rdpclip");
                try
                {
                    return rdpProcs.Length > 0;
                }
                finally
                {
                    foreach (var p in rdpProcs) { try { p.Dispose(); } catch { } }
                }
            }
            catch { return false; }
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetGetJoinInformation(string? lpServer, out IntPtr lpNameBuffer, out int bufferType);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        private static bool IsDomainJoinedWorkstation()
        {
            IntPtr pBuffer = IntPtr.Zero;
            try
            {
                if (NetGetJoinInformation(null, out pBuffer, out int joinStatus) == 0)
                {
                    return joinStatus == 3; // NetSetupDomainName
                }
            }
            catch { }
            finally
            {
                if (pBuffer != IntPtr.Zero)
                {
                    try { NetApiBufferFree(pBuffer); } catch { }
                }
            }
            return false;
        }
    }
}
