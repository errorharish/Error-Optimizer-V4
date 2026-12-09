#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Environments;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Safety;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Clear 5-state classification required by the Background Process & Service Management architecture.
    /// Only UnwantedBackground is eligible for safe lifecycle management.
    /// </summary>
    public enum CandidateLifecycleClass
    {
        Protected = 0,
        Active = 1,
        UnwantedBackground = 2,
        Unknown = 3,
        Ineligible = 4
    }

    public sealed record ProcessClassificationResult(
        DiscoveredProcessInfo Process,
        CandidateLifecycleClass LifecycleClass,
        DeterministicProcessState DeterministicState,
        UniversalLifecycleClassification UniversalClass,
        LifecycleConditionClass ConditionClass,
        string OwningApplication,
        string StartupOrigin,
        string Reason,
        bool HasActiveSession,
        CanonicalLifecycleCategory CanonicalCategory = CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW)
    {
        public bool IsProtected => LifecycleClass != CandidateLifecycleClass.UnwantedBackground;

        public UniversalComponentClass UniversalComponentClass => CanonicalCategory switch
        {
            CanonicalLifecycleCategory.WINDOWS_CRITICAL or CanonicalLifecycleCategory.MICROSOFT_SYSTEM => UniversalComponentClass.WINDOWS_CRITICAL,
            CanonicalLifecycleCategory.INTEL_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.AMD_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.NVIDIA_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.HARDWARE_DRIVER => UniversalComponentClass.DRIVER_AND_HARDWARE,
            CanonicalLifecycleCategory.SECURITY_PROTECTED => UniversalComponentClass.SECURITY_PROTECTED,
            CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION or CanonicalLifecycleCategory.USER_MINIMIZED_APPLICATION or CanonicalLifecycleCategory.USER_TRAY_APPLICATION or CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK => UniversalComponentClass.USER_LAUNCHED_ACTIVE,
            CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE or CanonicalLifecycleCategory.THIRD_PARTY_AUTO_START => ConditionClass == LifecycleConditionClass.OptionalUpdater ? UniversalComponentClass.BACKGROUND_MAINTENANCE : UniversalComponentClass.THIRD_PARTY_AUTO_START,
            CanonicalLifecycleCategory.THIRD_PARTY_SERVICE => UniversalComponentClass.THIRD_PARTY_ON_DEMAND,
            _ => UniversalComponentClass.UNKNOWN
        };
    }

    public sealed record ServiceClassificationResult(
        DiscoveredServiceInfo Service,
        CandidateLifecycleClass LifecycleClass,
        UniversalLifecycleClassification UniversalClass,
        string OwningApplication,
        string Reason,
        bool IsEligibleToManage,
        CanonicalLifecycleCategory CanonicalCategory = CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW,
        ServiceAiLifecycleState AiServiceState = ServiceAiLifecycleState.UNKNOWN,
        ServiceStartupType TargetStartupType = ServiceStartupType.Unknown,
        bool SafeToStopRuntime = false,
        bool SafeToModifyStartup = false,
        string? HardwareOrWorkloadJustification = null,
        string? ExclusionReason = null)
    {
        public UniversalComponentClass UniversalComponentClass => CanonicalCategory switch
        {
            CanonicalLifecycleCategory.WINDOWS_CRITICAL or CanonicalLifecycleCategory.MICROSOFT_SYSTEM => UniversalComponentClass.WINDOWS_CRITICAL,
            CanonicalLifecycleCategory.INTEL_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.AMD_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.NVIDIA_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.HARDWARE_DRIVER => UniversalComponentClass.DRIVER_AND_HARDWARE,
            CanonicalLifecycleCategory.SECURITY_PROTECTED => UniversalComponentClass.SECURITY_PROTECTED,
            CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION or CanonicalLifecycleCategory.USER_MINIMIZED_APPLICATION or CanonicalLifecycleCategory.USER_TRAY_APPLICATION or CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK => Service.RunningDependentServices.Count > 0 ? UniversalComponentClass.THIRD_PARTY_SHARED_DEPENDENCY : UniversalComponentClass.USER_LAUNCHED_ACTIVE,
            CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE => TargetStartupType == ServiceStartupType.Manual ? UniversalComponentClass.THIRD_PARTY_ON_DEMAND : UniversalComponentClass.THIRD_PARTY_AUTO_START,
            CanonicalLifecycleCategory.THIRD_PARTY_SERVICE => Service.DependentServices.Count > 0 ? UniversalComponentClass.THIRD_PARTY_SHARED_DEPENDENCY : UniversalComponentClass.THIRD_PARTY_ON_DEMAND,
            _ => UniversalComponentClass.UNKNOWN
        };
    }

    public sealed record StartupClassificationResult(
        StartupSourceCandidate Candidate,
        CandidateLifecycleClass LifecycleClass,
        CanonicalLifecycleCategory CanonicalCategory,
        string OwningApplication,
        string StartupOrigin,
        string Reason,
        bool IsEligibleToManage)
    {
        public UniversalComponentClass UniversalComponentClass => CanonicalCategory switch
        {
            CanonicalLifecycleCategory.WINDOWS_CRITICAL or CanonicalLifecycleCategory.MICROSOFT_SYSTEM => UniversalComponentClass.WINDOWS_CRITICAL,
            CanonicalLifecycleCategory.INTEL_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.AMD_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.NVIDIA_DRIVER_OR_SERVICE or CanonicalLifecycleCategory.HARDWARE_DRIVER => UniversalComponentClass.DRIVER_AND_HARDWARE,
            CanonicalLifecycleCategory.SECURITY_PROTECTED => UniversalComponentClass.SECURITY_PROTECTED,
            CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION => UniversalComponentClass.USER_LAUNCHED_ACTIVE,
            CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE or CanonicalLifecycleCategory.THIRD_PARTY_AUTO_START => UniversalComponentClass.THIRD_PARTY_AUTO_START,
            _ => UniversalComponentClass.UNKNOWN
        };
    }

    /// <summary>
    /// Stage 3, Stage 4, Stage 5 & Stage 6 of the single execution pipeline:
    /// Combines non-bypassable Audio/Hardware/OS protection, 8-point Application Lifecycle Detection,
    /// Service Dependency Analysis, and Third-Party Startup/Background Classification.
    /// Fails closed whenever ownership, audio role, or dependency classification is uncertain.
    /// </summary>
    public sealed partial class BackgroundClassificationEngine
    {
        private static readonly Lazy<BackgroundClassificationEngine> _instance =
            new(() => new BackgroundClassificationEngine());
        public static BackgroundClassificationEngine Instance => _instance.Value;

        private readonly AudioAndHardwareProtectionEngine _protection;
        private readonly ApplicationSessionDetector _sessionDetector;
        private readonly ServiceDependencyEngine _serviceDependencyEngine;
        private readonly GlobalAppliedStateManager _appliedStateManager;
        private readonly object _envCacheLock = new();
        private DateTime _cachedEnvSnapshotUtc = DateTime.MinValue;
        private ServiceEnvironmentContext? _cachedEnvContext;

        // Verified third-party background updaters, telemetry agents, and non-essential background helpers.
        // Only eligible when their parent application has NO active, minimized, tray, installing, rendering, or user-launched session.
        // Note: Windows, Microsoft, Intel, AMD, NVIDIA, hardware drivers, security, and licensing services are NEVER listed here.
        private static readonly HashSet<string> VerifiedUnwantedBackgroundProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "googleupdate", "googlecrashhandler", "googlecrashhandler64",
            "braveupdate", "bravecrashhandler",
            "microsoftedgeupdate", "edgeupdate",
            "adobearm", "adobearmhelper", "adobeipcbroker", "adobeupdateservice", "ccxprocess", "coresync",
            "onedriveupdater", "dropboxupdate",
            "discordupdate", "spotifywebhelper", "steamwebhelper_idle_unused",
            // UltraViewer (remote access) is NEVER listed: its service must stay available for unattended connections.
            "eobackgroundtestworker" // disposable test harness marker when invoked out-of-proc if needed
        };

        // Verified non-essential third-party startup services safe to govern to Manual when parent app is inactive
        private static readonly HashSet<string> VerifiedUnwantedThirdPartyServiceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "gupdate", "gupdatem", "brave", "bravem",
            "edgeupdate", "edgeupdatem", "MicrosoftEdgeElevationService",
            "AdobeARMservice", "AdobeUpdateService",
            "DbxSvc", "DropboxUpdate",
            "Red Giant Service", "RedGiantService", "Maxon Install Helper", "RGContentService"
        };

        private static readonly string[] ProtectedVendorOrLicensingTokens =
        {
            "license", "licensing", "activation", "drm", "maxonappservice", "net.maxon.app.daemon",
            "redgiantlink", "red giant link", "agsservice", "agmservice", "flexnet", "sentinel", "rlm"
        };

        private static readonly string[] MaxonAndRedGiantHostProcessNames =
        {
            "cinema 4d", "cinema4d", "c4dpy", "afterfx", "adobe premiere pro", "premiere",
            "adobe media encoder", "photoshop", "resolve", "fusion", "maxon app", "maxonapp",
            "maxonappgui", "redshift", "zbrush", "forger", "cinebench", "rguninstaller", "msiexec"
        };

        private static readonly string[] ActiveWorkProcessNames =
        {
            "msiexec", "setup", "unins000", "winget",
            "ffmpeg", "handbrake", "blender", "afterfx", "premiere", "resolve",
            "cinema 4d", "cinema4d", "redshift", "topaz", "obs64", "obs32", "x264", "x265"
        };

        private static readonly string[] BackgroundRoleTokens =
        {
            "update", "updater", "autoupdate", "telemetry", "crashhandler", "crashreporter",
            "metrics", "analytics", "webhelper", "backgroundservice", "notificationhelper",
            "elevation", "maintenance", "assistant", "companion", "launcher", "helper", "sync"
        };

        private static readonly string[] ProtectedInfrastructureServiceTokens =
        {
            "mssql", "sqlserver", "postgres", "mysql", "mariadb", "mongodb", "mongod",
            "redis", "rabbitmq", "docker", "containerd", "vmware", "vmnet", "vmauthd",
            "vbox", "virtualbox", "hyper-v", "wsl", "nginx", "caddy", "apache", "httpd",
            "tomcat", "w3svc", "iisadmin", "openssh", "sshd", "openvpn", "wireguard",
            "tailscale", "zerotier", "cloudflare", "nordvpn", "protonvpn", "mullvad"
        };

        public BackgroundClassificationEngine(
            AudioAndHardwareProtectionEngine? protection = null,
            ApplicationSessionDetector? sessionDetector = null,
            ServiceDependencyEngine? serviceDependencyEngine = null,
            GlobalAppliedStateManager? appliedStateManager = null)
        {
            _protection = protection ?? AudioAndHardwareProtectionEngine.Instance;
            _sessionDetector = sessionDetector ?? ApplicationSessionDetector.Instance;
            _serviceDependencyEngine = serviceDependencyEngine ?? new ServiceDependencyEngine();
            _appliedStateManager = appliedStateManager ?? GlobalAppliedStateManager.Instance;
        }

        private ServiceEnvironmentContext GetOrCaptureEnvironmentContext(UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot)
        {
            lock (_envCacheLock)
            {
                if (_cachedEnvContext != null && _cachedEnvSnapshotUtc == snapshot.CapturedUtc)
                    return _cachedEnvContext;
            }

            var captured = _serviceDependencyEngine.CaptureEnvironmentContextFromSnapshot(snapshot);
            lock (_envCacheLock)
            {
                _cachedEnvSnapshotUtc = snapshot.CapturedUtc;
                _cachedEnvContext = captured;
            }
            return captured;
        }

        public ProcessClassificationResult ClassifyProcess(
            DiscoveredProcessInfo proc,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            AdaptiveProcessManagerConfig config,
            IReadOnlyList<DetectedApplicationSession>? activeSessions = null)
        {
            var result = ClassifyProcessCore(proc, snapshot, config, activeSessions);
            if (result.IsProtected) return result;

            var owned = FindOwnershipProtection(HostDependencySubject.From(proc), snapshot,
                activeSessions ?? _sessionDetector.GetActiveSessionsSnapshot());
            if (owned == null) return result;

            return result with
            {
                LifecycleClass = CandidateLifecycleClass.Protected,
                DeterministicState = owned.State,
                Reason = owned.Reason,
                CanonicalCategory = CanonicalLifecycleCategory.THIRD_PARTY_SERVICE
            };
        }

        private ProcessClassificationResult ClassifyProcessCore(
            DiscoveredProcessInfo proc,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            AdaptiveProcessManagerConfig config,
            IReadOnlyList<DetectedApplicationSession>? activeSessions)
        {
            var id = proc.Identity;
            string cleanName = NormalizeName(id.ProcessName);
            string owningApp = !string.IsNullOrWhiteSpace(proc.ProductName)
                ? proc.ProductName
                : (!string.IsNullOrWhiteSpace(proc.Publisher) ? proc.Publisher : cleanName);

            // Stage 3: Non-bypassable Audio, Hardware, Driver, Security & Windows Core Protection
            var hwVerdict = _protection.EvaluateProcess(
                id.ProcessId,
                id.ProcessName,
                id.ExecutablePath,
                proc.Publisher,
                proc.FileDescription,
                proc.CommandLine,
                proc.HostedServiceName,
                proc.HostedServiceType,
                proc.IsSignedOrHasPublisher);

            if (hwVerdict.IsProtected)
            {
                CanonicalLifecycleCategory canonicalCat = ResolveProtectionVendorCategory(
                    cleanName, id.ExecutablePath, proc.Publisher, proc.FileDescription, hwVerdict.Category);

                DeterministicProcessState detState = hwVerdict.Category switch
                {
                    ProtectionCategory.WindowsSecurity => DeterministicProcessState.SECURITY_PROTECTED,
                    ProtectionCategory.HardwareDriverOrKernel or ProtectionCategory.GpuDisplayInfrastructure or
                    ProtectionCategory.AudioVendorRealtek or ProtectionCategory.AudioVendorIntelSst or
                    ProtectionCategory.AudioVendorNahimic or ProtectionCategory.AudioVendorRazerOrUsbAudio or
                    ProtectionCategory.InputHidUsbHardware or ProtectionCategory.NetworkStorageDriver or
                    ProtectionCategory.OemHardwareMonitorOrController => DeterministicProcessState.DRIVER_PROTECTED,
                    _ => DeterministicProcessState.WINDOWS_SYSTEM_PROTECTED
                };

                UniversalLifecycleClassification uniClass = hwVerdict.Category switch
                {
                    ProtectionCategory.WindowsSecurity => UniversalLifecycleClassification.SecurityEssential,
                    ProtectionCategory.WindowsCore or ProtectionCategory.SelfOptimizer => UniversalLifecycleClassification.WindowsCore,
                    _ => UniversalLifecycleClassification.DriverEssential
                };

                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Protected,
                    detState,
                    uniClass,
                    LifecycleConditionClass.EssentialAlways,
                    owningApp,
                    "Protected System/Audio/Driver",
                    hwVerdict.Reason,
                    HasActiveSession: false,
                    CanonicalCategory: canonicalCat);
            }

            // Fail-closed on Session 0 processes for direct process termination (Session 0 services are managed only via SCM service pipeline)
            if (id.SessionId == 0)
            {
                CanonicalLifecycleCategory s0Cat = ResolveProtectionVendorCategory(
                    cleanName, id.ExecutablePath, proc.Publisher, proc.FileDescription, ProtectionCategory.WindowsCore);
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Ineligible,
                    DeterministicProcessState.REQUIRED_SHARED_SERVICE,
                    UniversalLifecycleClassification.WindowsCore,
                    LifecycleConditionClass.EssentialAlways,
                    owningApp,
                    "Session 0 Service Process",
                    "Session 0 processes cannot be killed directly; managed exclusively through dependency-checked service lifecycle.",
                    HasActiveSession: false,
                    CanonicalCategory: s0Cat);
            }

            // Fail-closed if identity / executable path is missing (cannot prove third-party ownership)
            if (string.IsNullOrWhiteSpace(id.ExecutablePath))
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Unknown,
                    DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                    UniversalLifecycleClassification.UnknownReviewRequired,
                    LifecycleConditionClass.EssentialAlways,
                    owningApp,
                    "Unresolved Path",
                    "Executable path is unresolved or access-restricted; fail-closed as UNKNOWN_NEEDS_REVIEW.",
                    HasActiveSession: false,
                    CanonicalCategory: CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
            }

            // Stage 4: Proven USER_INITIATED_LAUNCH protection (before window settles or via interactive shell)
            if (proc.LaunchProvenance == ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Active,
                    DeterministicProcessState.USER_LAUNCHED_PROTECTED,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    owningApp,
                    "User-Initiated Launch",
                    $"User-initiated application launch ({proc.LaunchProvenanceReason}); protected.",
                    HasActiveSession: true,
                    CanonicalCategory: CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION);
            }

            // Stage 4B: Application Lifecycle Detection (8-point active session & tree check)
            if (_sessionDetector.TryDetectActiveSession(id.ProcessId, id.ProcessName, id.ExecutablePath, out var session) &&
                session != null && session.IsUserActive)
            {
                bool isMin = session.Presence.HasFlag(ApplicationPresenceKind.MinimizedWindow);
                bool isTray = session.Presence.HasFlag(ApplicationPresenceKind.SystemTray) ||
                              session.Presence.HasFlag(ApplicationPresenceKind.HiddenAppWindow);
                bool isChild = session.Presence.HasFlag(ApplicationPresenceKind.ChildOrDependency);

                DeterministicProcessState activeState =
                    isMin ? DeterministicProcessState.USER_LAUNCHED_MINIMIZED :
                    isTray ? DeterministicProcessState.USER_LAUNCHED_TRAY :
                    isChild ? DeterministicProcessState.REQUIRED_CHILD_PROCESS :
                    DeterministicProcessState.USER_LAUNCHED_PROTECTED;

                CanonicalLifecycleCategory activeCanonical =
                    isMin ? CanonicalLifecycleCategory.USER_MINIMIZED_APPLICATION :
                    isTray ? CanonicalLifecycleCategory.USER_TRAY_APPLICATION :
                    isChild || IsActiveWorkBinaryOrCommand(cleanName, proc.FileDescription, proc.CommandLine)
                        ? CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK
                        : CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION;

                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Active,
                    activeState,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    session.ApplicationName,
                    "Active User Application Session",
                    $"Active user application session ({session.Presence}) for '{session.ApplicationName}'; protected.",
                    HasActiveSession: true,
                    CanonicalCategory: activeCanonical);
            }

            // Check whether parent PID is alive and active in snapshot
            if (id.ParentProcessId > 4 && snapshot.ProcessByPid.TryGetValue(id.ParentProcessId, out var parentProc))
            {
                if (_sessionDetector.TryDetectActiveSession(parentProc.Identity.ProcessId, parentProc.Identity.ProcessName, parentProc.Identity.ExecutablePath, out var parentSess) &&
                    parentSess != null && parentSess.IsUserActive)
                {
                    return new ProcessClassificationResult(
                        proc,
                        CandidateLifecycleClass.Active,
                        DeterministicProcessState.REQUIRED_CHILD_PROCESS,
                        UniversalLifecycleClassification.ActiveSessionDependency,
                        LifecycleConditionClass.RequiredWhenApplicationActive,
                        parentSess.ApplicationName,
                        "Child Process of Active App",
                        $"Child/helper/renderer process of active application '{parentSess.ApplicationName}' (Parent PID {id.ParentProcessId}); protected.",
                        HasActiveSession: true,
                        CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK);
                }
            }

            // Protect active rendering, encoding, updating, installing, or syncing work
            if (IsActiveWorkBinaryOrCommand(cleanName, proc.FileDescription, proc.CommandLine))
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Active,
                    DeterministicProcessState.REQUIRED_CHILD_PROCESS,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    owningApp,
                    "Active Installation / Rendering / Sync Task",
                    $"Process '{cleanName}' is performing active installation, encoding, rendering, or sync work; protected.",
                    HasActiveSession: true,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK);
            }

            // Check user-excluded or user-approved persistent apps
            if (IsAppExcludedOrPersistent(cleanName, owningApp, proc.InstallDirectory, config))
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Ineligible,
                    DeterministicProcessState.USER_LAUNCHED_BACKGROUND,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    owningApp,
                    "User Policy Excluded/Persistent",
                    $"Application '{owningApp}' is user-excluded or approved persistent.",
                    HasActiveSession: true,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE);
            }

            // Check startup origin linkage
            var startupMatch = snapshot.StartupCandidates.FirstOrDefault(s =>
                (!string.IsNullOrEmpty(s.ExecutablePath) && s.ExecutablePath.Equals(id.ExecutablePath, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(s.ValueOrTaskName) && s.ValueOrTaskName.Equals(cleanName, StringComparison.OrdinalIgnoreCase)));

            string startupOrigin = startupMatch != null
                ? $"Startup ({startupMatch.LocationPath}\\{startupMatch.ValueOrTaskName})"
                : "Background Process";

            // Protect licensing / DRM components (e.g. Maxon/Red Giant licensing daemon) before auto-start candidate checks
            if (IsProtectedLicensingOrAppManagerRole(cleanName, proc.FileDescription, proc.CommandLine))
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Protected,
                    DeterministicProcessState.USER_LAUNCHED_PROTECTED,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    LifecycleConditionClass.EssentialAlways,
                    owningApp,
                    startupOrigin,
                    $"Licensing or required application runtime component '{cleanName}'; protected to avoid breaking installed software.",
                    HasActiveSession: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE);
            }

            // Honor V4 ProtectedApplicationPolicy unconditionally (no idle/closed-session carve-outs for remote access).
            var appPolicyMatch = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(
                    cleanName, id.ExecutablePath, proc.Publisher, proc.IsSignedOrHasPublisher);
            if (appPolicyMatch.IsProtected)
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Protected,
                    DeterministicProcessState.USER_LAUNCHED_PROTECTED,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    LifecycleConditionClass.EssentialAlways,
                    owningApp,
                    startupOrigin,
                    appPolicyMatch.Reason,
                    HasActiveSession: false,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK);
            }

            // Plugin helpers, licensing agents and shared components required by an active host application
            string? hostDependency = FindActiveHostDependency(HostDependencySubject.From(proc), snapshot.Processes);
            if (hostDependency != null)
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Active,
                    DeterministicProcessState.REQUIRED_CHILD_PROCESS,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    owningApp,
                    "Active Host Application Dependency",
                    $"Required by active host application {hostDependency}; protected.",
                    HasActiveSession: true,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK);
            }

            // Stage 5 & 6: Strict positive classification of Unwanted Third-Party Background Process
            bool hasParentActiveSuite = IsAnyActiveSessionSameSuite(proc.InstallDirectory, proc.Publisher, owningApp, activeSessions ?? _sessionDetector.GetActiveSessionsSnapshot());
            if (hasParentActiveSuite && !IsStrictUpdaterOrTelemetryName(cleanName))
            {
                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.Active,
                    DeterministicProcessState.REQUIRED_CHILD_PROCESS,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    LifecycleConditionClass.RequiredWhenApplicationActive,
                    owningApp,
                    "Active Application Suite Component",
                    $"Shares active installation suite with running user application '{owningApp}'; protected.",
                    HasActiveSession: true,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK);
            }

            bool isRunningInSession0 = false;
            try { isRunningInSession0 = System.Diagnostics.Process.GetCurrentProcess().SessionId == 0; } catch { }
            bool hasInteractiveWindowVisibility = !isRunningInSession0 ||
                BiosOptimizer.Core.Implementations.InteractiveSessionBridge.GetActiveSessionState() != null;

            // Even in Session 0 without desktop window telemetry, check genuine suite peers running in interactive sessions
            // (never allow another AUTOMATIC_BACKGROUND_LAUNCH or updater/crashhandler sibling to block cleanup).
            bool hasSuitePeerInInteractiveSession = snapshot.Processes.Any(other =>
                other.Identity.ProcessId != id.ProcessId &&
                other.Identity.SessionId > 0 &&
                other.LaunchProvenance != ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH &&
                !IsStrictUpdaterOrTelemetryName(NormalizeName(other.Identity.ProcessName)) &&
                !IsVerifiedBackgroundProcessTerminationRole(NormalizeName(other.Identity.ProcessName), other.FileDescription) &&
                IsSuiteRelated(other.InstallDirectory, other.Publisher, NormalizeName(other.Identity.ProcessName),
                    proc.InstallDirectory, proc.Publisher, owningApp));

            // Never classify or terminate an unsigned/unverified process purely by filename or role string.
            bool hasVerifiedThirdPartyIdentity = proc.IsSignedOrHasPublisher || proc.IsSignatureValid;

            bool isProvenAutoBackgroundThirdParty =
                proc.LaunchProvenance == ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH &&
                hasVerifiedThirdPartyIdentity;

            bool isStrictBackgroundHelperOrUpdater =
                hasVerifiedThirdPartyIdentity &&
                (VerifiedUnwantedBackgroundProcessNames.Contains(cleanName) ||
                 IsStrictUpdaterOrTelemetryName(cleanName) ||
                 IsVerifiedBackgroundProcessTerminationRole(cleanName, proc.FileDescription) ||
                 isProvenAutoBackgroundThirdParty);

            if (isStrictBackgroundHelperOrUpdater && !hasParentActiveSuite && !hasSuitePeerInInteractiveSession)
            {
                // When Session 0 lacks interactive desktop window telemetry, only terminate strictly known
                // headless updaters/telemetry/crashhandlers or positively proven AUTOMATIC_BACKGROUND_LAUNCH launchers.
                bool isStrictlyHeadlessRole =
                    VerifiedUnwantedBackgroundProcessNames.Contains(cleanName) ||
                    IsStrictUpdaterOrTelemetryName(cleanName) ||
                    isProvenAutoBackgroundThirdParty;

                if (!hasInteractiveWindowVisibility && id.SessionId > 0 && !isStrictlyHeadlessRole)
                {
                    return new ProcessClassificationResult(
                        proc,
                        CandidateLifecycleClass.Unknown,
                        DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                        UniversalLifecycleClassification.UnknownReviewRequired,
                        LifecycleConditionClass.EssentialAlways,
                        owningApp,
                        startupOrigin,
                        $"Session 0 lacks active desktop window telemetry for interactive process '{cleanName}'; preserved fail-closed.",
                        HasActiveSession: false,
                        CanonicalCategory: CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
                }

                DeterministicProcessState candState = startupMatch != null
                    ? DeterministicProcessState.STARTUP_CANDIDATE
                    : DeterministicProcessState.UNOPENED_UNWANTED_CANDIDATE;

                return new ProcessClassificationResult(
                    proc,
                    CandidateLifecycleClass.UnwantedBackground,
                    candState,
                    UniversalLifecycleClassification.UnauthorizedBackground,
                    BackgroundRoleMatchesUpdater(cleanName, proc.FileDescription)
                        ? LifecycleConditionClass.OptionalUpdater
                        : LifecycleConditionClass.OptionalBackground,
                    owningApp,
                    startupOrigin,
                    $"Verified unwanted third-party background component ({cleanName}) with no active user session.",
                    HasActiveSession: false,
                    CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE);
            }

            // Fail-closed for all unknown or unverified third-party executables
            return new ProcessClassificationResult(
                proc,
                CandidateLifecycleClass.Unknown,
                DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                UniversalLifecycleClassification.UnknownReviewRequired,
                LifecycleConditionClass.EssentialAlways,
                owningApp,
                startupOrigin,
                $"Unclassified third-party process '{cleanName}'; fail-closed as UNKNOWN_NEEDS_REVIEW.",
                HasActiveSession: false,
                CanonicalCategory: CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
        }

        /// <param name="preservePluginStartup">
        /// False only for an explicit user request to disable startup; automatic passes never reconfigure plugin services.
        /// </param>
        public ServiceClassificationResult ClassifyService(
            DiscoveredServiceInfo svc,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            AdaptiveProcessManagerConfig config,
            IReadOnlyList<DetectedApplicationSession>? activeSessions = null,
            bool preservePluginStartup = true)
        {
            var result = ClassifyServiceCore(svc, snapshot, config, activeSessions);

            if (result.LifecycleClass == CandidateLifecycleClass.UnwantedBackground ||
                result.SafeToStopRuntime || result.SafeToModifyStartup)
            {
                var owned = FindOwnershipProtection(HostDependencySubject.From(svc), snapshot,
                    activeSessions ?? _sessionDetector.GetActiveSessionsSnapshot());
                if (owned != null)
                {
                    return result with
                    {
                        LifecycleClass = CandidateLifecycleClass.Protected,
                        IsEligibleToManage = false,
                        AiServiceState = ServiceAiLifecycleState.KEEP_ENABLED,
                        TargetStartupType = svc.StartupType,
                        SafeToStopRuntime = false,
                        SafeToModifyStartup = false,
                        Reason = owned.Reason,
                        ExclusionReason = owned.Reason
                    };
                }
            }

            if (!preservePluginStartup ||
                result.AiServiceState != ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE ||
                !IsPluginDependencyComponent(HostDependencySubject.From(svc)))
            {
                return result;
            }

            // No active host needs it right now: runtime cleanup stays eligible, startup configuration is preserved.
            bool running = svc.RunningState == ServiceRunningState.Running;
            string reason = $"Plugin dependency service '{svc.ServiceName}': startup type {svc.StartupType} preserved" +
                            (running ? "; no active host application, runtime stop only." : ".");
            return result with
            {
                LifecycleClass = running ? result.LifecycleClass : CandidateLifecycleClass.Ineligible,
                IsEligibleToManage = running,
                AiServiceState = running ? ServiceAiLifecycleState.SAFE_TO_STOP_ONLY : ServiceAiLifecycleState.KEEP_ENABLED,
                TargetStartupType = svc.StartupType,
                SafeToStopRuntime = running,
                SafeToModifyStartup = false,
                Reason = reason,
                ExclusionReason = reason
            };
        }

        private ServiceClassificationResult ClassifyServiceCore(
            DiscoveredServiceInfo svc,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            AdaptiveProcessManagerConfig config,
            IReadOnlyList<DetectedApplicationSession>? activeSessions)
        {
            string owningApp = !string.IsNullOrWhiteSpace(svc.Publisher) ? svc.Publisher : svc.DisplayName;

            // Dedicated Windows Update ownership exclusion (§9) — never automatically stopped or disabled here
            if (ServiceDependencyEngine.IsWindowsUpdateOwnedService(svc.ServiceName))
            {
                const string wuReason = "Owned by Windows Update Control Coordinator (debloat.wu.persistent_disable); excluded from AI Process Killer.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    UniversalLifecycleClassification.WindowsCore,
                    owningApp,
                    wuReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.WINDOWS_CRITICAL,
                    AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: wuReason);
            }

            // Stage 5B check helper: determine upfront if ServiceDependencyEngine has an explicit verified policy rule
            var envCtx = GetOrCaptureEnvironmentContext(snapshot);
            var envInfo = EnvironmentDetector.Instance.CurrentInfo;
            bool isDriverOrKernel = (svc.ServiceType & 0x0000000Bu) != 0;

            // Stage 3: Non-bypassable Audio, Hardware, Driver, Security & Windows Protection
            var hwVerdict = _protection.EvaluateService(
                svc.ServiceName,
                svc.DisplayName,
                svc.BinaryPath,
                svc.Description,
                svc.Publisher,
                svc.ServiceType,
                svc.ServiceGroup,
                svc.DependsOnServices,
                svc.DependentServices);

            // Defer generic System32/svchost.exe path guard (SystemAndDriverGuard on user-mode services)
            // when ServiceDependencyEngine has an explicit verified safe/conditional/optimized entry.
            bool genericSystemPathGuardOnly =
                hwVerdict.IsProtected &&
                !isDriverOrKernel &&
                string.Equals(hwVerdict.EvidenceSource, "SystemAndDriverGuard", StringComparison.OrdinalIgnoreCase) &&
                _serviceDependencyEngine.HasVerifiedSafeRule(svc.ServiceName);

            if (hwVerdict.IsProtected && !genericSystemPathGuardOnly)
            {
                CanonicalLifecycleCategory canonicalSvcCat = ResolveProtectionVendorCategory(
                    svc.ServiceName, svc.BinaryPath, svc.Publisher, $"{svc.DisplayName} {svc.Description}", hwVerdict.Category);

                bool isHardProtectRule =
                    !isDriverOrKernel &&
                    hwVerdict.EvidenceSource.StartsWith("HardProtect:", StringComparison.OrdinalIgnoreCase);

                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    canonicalSvcCat == CanonicalLifecycleCategory.SECURITY_PROTECTED
                        ? UniversalLifecycleClassification.SecurityEssential
                        : canonicalSvcCat is CanonicalLifecycleCategory.WINDOWS_CRITICAL or CanonicalLifecycleCategory.MICROSOFT_SYSTEM
                            ? UniversalLifecycleClassification.WindowsCore
                            : UniversalLifecycleClassification.DriverEssential,
                    owningApp,
                    hwVerdict.Reason,
                    IsEligibleToManage: false,
                    CanonicalCategory: canonicalSvcCat,
                    AiServiceState: isHardProtectRule ? ServiceAiLifecycleState.BLOCKED : ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: hwVerdict.Reason);
            }

            // Stage 3b: V4 ProtectedApplicationPolicy gate (name + display name + binary path + signer).
            // Remote access (UltraViewer), OEM/laptop utilities, peripheral and capture-hardware services are
            // never governed, whether or not their UI is open.
            var policyMatch = ProtectedApplicationPolicy.Instance.EvaluateService(
                svc.ServiceName, svc.DisplayName, svc.BinaryPath, svc.Publisher);
            if (policyMatch.IsProtected && ProtectedApplicationPolicy.IsNeverGovernableCategory(policyMatch.Category))
            {
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    owningApp,
                    policyMatch.Reason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: policyMatch.Reason);
            }

            // Stage 4: Is hosting PID or same-suite application active in user session?
            var sessions = activeSessions ?? _sessionDetector.GetActiveSessionsSnapshot();
            if (svc.HostingProcessId > 4 &&
                _sessionDetector.TryDetectActiveSession(svc.HostingProcessId, svc.ServiceName, svc.BinaryPath, out var activeSess) &&
                activeSess != null)
            {
                string sessReason = $"Service hosts process active in user session '{activeSess.ApplicationName}'; protected.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Active,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    activeSess.ApplicationName,
                    sessReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: sessReason);
            }

            if (IsAnyActiveSessionSameSuite(svc.InstallDirectory, svc.Publisher, svc.DisplayName, sessions) ||
                IsAssociatedApplicationOrHostOpenInSnapshot(svc, snapshot) ||
                sessions.Any(s => svc.ServiceName.Contains(s.ApplicationName, StringComparison.OrdinalIgnoreCase) && s.ApplicationName.Length >= 4))
            {
                string suiteReason = $"Service required by active user application suite or host editor '{owningApp}'; protected.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Active,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    owningApp,
                    suiteReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: suiteReason);
            }

            if (config.GracePeriodSeconds > 0 &&
                _sessionDetector.IsApplicationInGracePeriod(owningApp, svc.InstallDirectory, config.GracePeriodSeconds, out int graceRemaining))
            {
                string graceReason = $"Application '{owningApp}' exited recently ({graceRemaining}s remaining in grace period); deferring service cleanup.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Active,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    owningApp,
                    graceReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: graceReason);
            }

            // User-excluded or user-approved persistent
            if (IsAppExcludedOrPersistent(svc.ServiceName, owningApp, svc.InstallDirectory, config))
            {
                string userReason = $"Service '{svc.ServiceName}' is user-excluded or persistent-approved.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Ineligible,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    owningApp,
                    userReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: userReason);
            }

            // Protect licensing / DRM / activation daemons (Red Giant, Maxon, Adobe Genuine/Licensing, FlexNet)
            if (IsProtectedLicensingOrAppManagerRole(svc.ServiceName, $"{svc.DisplayName} {svc.Description}", svc.BinaryPath))
            {
                string licReason = $"Service '{svc.ServiceName}' provides application licensing or activation; protected to avoid breaking software.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    owningApp,
                    licReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: licReason);
            }

            string? hostDependency = FindActiveHostDependency(HostDependencySubject.From(svc), snapshot.Processes);
            if (hostDependency != null)
            {
                string hostReason = $"Service '{svc.ServiceName}' is required by active host application {hostDependency}; protected.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Active,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    owningApp,
                    hostReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.ACTIVE_BACKGROUND_TASK,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: hostReason);
            }

            // Stage 5: Service Dependency & SCM Control Check
            if (svc.RunningDependentServices.Count > 0)
            {
                string depReason = $"Service '{svc.ServiceName}' has running dependent services: {string.Join(", ", svc.RunningDependentServices)}.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Ineligible,
                    UniversalLifecycleClassification.ActiveSessionDependency,
                    owningApp,
                    depReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: depReason);
            }

            if (svc.RunningState == ServiceRunningState.Running &&
                svc.ControlsAccepted != 0 &&
                (svc.ControlsAccepted & 0x00000001 /* SERVICE_ACCEPT_STOP */) == 0)
            {
                string stopReason = $"Service '{svc.ServiceName}' does not accept SERVICE_CONTROL_STOP.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Ineligible,
                    UniversalLifecycleClassification.DriverEssential,
                    owningApp,
                    stopReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.BLOCKED,
                    ExclusionReason: stopReason);
            }

            // Stage 5B: Shared Authoritative Service Intelligence (Core Optimization + AI Process Killer single source of truth)
            var sharedIntel = _serviceDependencyEngine.EvaluateServiceForAiProcessKiller(svc, envCtx, envInfo, _appliedStateManager);
            bool isHardBlockedByPolicyOrDeps =
                sharedIntel.RunningDependentServices.Count > 0 ||
                !sharedIntel.WindowsBuildCompatible ||
                sharedIntel.Reason.Contains("HardProtectRegistry", StringComparison.OrdinalIgnoreCase);
            bool allowClosedVerifiedThirdParty =
                sharedIntel.AiClassificationState == ServiceClassificationStates.BLOCKED &&
                !isHardBlockedByPolicyOrDeps &&
                (VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName) ||
                 ((svc.ServiceType == 0 || (svc.ServiceType & 0x30) != 0) &&
                  svc.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart &&
                  IsThirdPartyDesktopAppLocation(svc.BinaryPath)));

            if (sharedIntel.AiClassificationState != ServiceClassificationStates.UNKNOWN && !allowClosedVerifiedThirdParty)
            {
                var targetMode = sharedIntel.TargetStartType.Equals("Disabled", StringComparison.OrdinalIgnoreCase)
                    ? ServiceStartupType.Disabled
                    : sharedIntel.TargetStartType.Equals("Manual", StringComparison.OrdinalIgnoreCase)
                        ? ServiceStartupType.Manual
                        : svc.StartupType;

                return sharedIntel.AiClassificationState switch
                {
                    ServiceClassificationStates.SAFE_TO_STOP_AND_DISABLE => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.UnwantedBackground,
                        UniversalLifecycleClassification.UnauthorizedBackground,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: true,
                        CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                        AiServiceState: ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE,
                        TargetStartupType: targetMode,
                        SafeToStopRuntime: sharedIntel.SafeToStopRuntime,
                        SafeToModifyStartup: sharedIntel.SafeToModifyStartup,
                        HardwareOrWorkloadJustification: sharedIntel.HardwareOrFeatureDependency),

                    ServiceClassificationStates.SAFE_TO_STOP_ONLY => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.UnwantedBackground,
                        UniversalLifecycleClassification.UnauthorizedBackground,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: true,
                        CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                        AiServiceState: ServiceAiLifecycleState.SAFE_TO_STOP_ONLY,
                        TargetStartupType: svc.StartupType,
                        SafeToStopRuntime: true,
                        SafeToModifyStartup: false,
                        HardwareOrWorkloadJustification: sharedIntel.HardwareOrFeatureDependency,
                        ExclusionReason: sharedIntel.ExclusionReason),

                    ServiceClassificationStates.ALREADY_OPTIMIZED => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Ineligible,
                        UniversalLifecycleClassification.UnauthorizedBackground,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                        AiServiceState: ServiceAiLifecycleState.ALREADY_OPTIMIZED,
                        TargetStartupType: targetMode,
                        ExclusionReason: sharedIntel.ExclusionReason),

                    ServiceClassificationStates.CONDITIONAL => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Ineligible,
                        UniversalLifecycleClassification.HardwareRetained,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                        AiServiceState: ServiceAiLifecycleState.CONDITIONAL,
                        HardwareOrWorkloadJustification: sharedIntel.HardwareOrFeatureDependency,
                        ExclusionReason: sharedIntel.ExclusionReason),

                    ServiceClassificationStates.BLOCKED => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Ineligible,
                        UniversalLifecycleClassification.UserApprovedPersistent,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                        AiServiceState: ServiceAiLifecycleState.BLOCKED,
                        ExclusionReason: sharedIntel.ExclusionReason),

                    _ => new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Protected,
                        UniversalLifecycleClassification.WindowsCore,
                        owningApp,
                        sharedIntel.Reason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.WINDOWS_CRITICAL,
                        AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                        ExclusionReason: sharedIntel.ExclusionReason)
                };
            }

            // Stage 6: Core Microsoft protection (excluding Edge updater)
            bool isMicrosoftCore = (svc.Publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                                    svc.SignerSubject.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) &&
                                   !VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName) &&
                                   !svc.ServiceName.StartsWith("edgeupdate", StringComparison.OrdinalIgnoreCase);

            if (isMicrosoftCore)
            {
                string msReason = $"Microsoft Windows service '{svc.ServiceName}' protected by default.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    UniversalLifecycleClassification.WindowsCore,
                    owningApp,
                    msReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.MICROSOFT_SYSTEM,
                    AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: msReason);
            }

            // Protect shared databases, virtualization, web servers, SSH, and connectivity infrastructure
            if (IsProtectedInfrastructureService(svc))
            {
                string infraReason = $"Infrastructure, database, virtualization, or connectivity service '{svc.ServiceName}' ({svc.Publisher}) is protected.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Protected,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    owningApp,
                    infraReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: infraReason);
            }

            // Fail-closed for unknown or unverified services (missing binary path or no publisher & no valid signature)
            if (string.IsNullOrWhiteSpace(svc.BinaryPath) ||
                (!svc.IsSignatureValid && string.IsNullOrWhiteSpace(svc.Publisher) && !VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName)))
            {
                string unkReason = $"Service '{svc.ServiceName}' ownership, binary path, or signer could not be verified; fail-closed as UNKNOWN_NEEDS_REVIEW.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Unknown,
                    UniversalLifecycleClassification.UnknownReviewRequired,
                    owningApp,
                    unkReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW,
                    AiServiceState: ServiceAiLifecycleState.UNKNOWN,
                    ExclusionReason: unkReason);
            }

            // Only govern services with automatic startup (or verified third-party unwanted candidates)
            bool isAutoStartService = svc.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart;
            bool isDesktopSuiteAutoService =
                isAutoStartService &&
                (svc.ServiceType == 0 || (svc.ServiceType & 0x30) != 0) && // WIN32_OWN_PROCESS (0x10), WIN32_SHARE_PROCESS (0x20), or omitted synthetic DTO
                svc.DependentServices.Count == 0 &&
                IsThirdPartyDesktopAppLocation(svc.BinaryPath);

            bool isVerifiedUnwantedService =
                VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName) ||
                (isAutoStartService && (IsVerifiedBackgroundServiceRole(svc) || isDesktopSuiteAutoService)) ||
                IsVerifiedBackgroundServiceRole(svc);

            if (isVerifiedUnwantedService)
            {
                // Already stopped & disabled/manual at target -> ALREADY_OPTIMIZED
                bool desktopManualAlready = !VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName) &&
                                            svc.StartupType == ServiceStartupType.Manual &&
                                            svc.RunningState != ServiceRunningState.Running;
                bool verifiedDisabledAlready = VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName) &&
                                               svc.StartupType == ServiceStartupType.Disabled &&
                                               svc.RunningState != ServiceRunningState.Running;

                if (desktopManualAlready || verifiedDisabledAlready)
                {
                    string optReason = $"Service '{svc.ServiceName}' is already {svc.StartupType} ({svc.RunningState}).";
                    return new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Ineligible,
                        UniversalLifecycleClassification.UnauthorizedBackground,
                        owningApp,
                        optReason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                        AiServiceState: ServiceAiLifecycleState.ALREADY_OPTIMIZED,
                        TargetStartupType: svc.StartupType,
                        ExclusionReason: optReason);
                }

                if (svc.IsTriggerStart)
                {
                    if (svc.RunningState == ServiceRunningState.Running)
                    {
                        string trigStopReason = $"Verified unnecessary third-party service '{svc.ServiceName}' has Trigger-Start configuration; stopping runtime only while preserving triggers.";
                        return new ServiceClassificationResult(
                            svc,
                            CandidateLifecycleClass.UnwantedBackground,
                            UniversalLifecycleClassification.UnauthorizedBackground,
                            owningApp,
                            trigStopReason,
                            IsEligibleToManage: true,
                            CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                            AiServiceState: ServiceAiLifecycleState.SAFE_TO_STOP_ONLY,
                            TargetStartupType: svc.StartupType,
                            SafeToStopRuntime: true,
                            SafeToModifyStartup: false,
                            ExclusionReason: "Trigger-start configuration preserved.");
                    }

                    string trigSkipReason = $"Trigger-start service '{svc.ServiceName}' is stopped and trigger configuration is preserved.";
                    return new ServiceClassificationResult(
                        svc,
                        CandidateLifecycleClass.Ineligible,
                        UniversalLifecycleClassification.UserApprovedPersistent,
                        owningApp,
                        trigSkipReason,
                        IsEligibleToManage: false,
                        CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                        AiServiceState: ServiceAiLifecycleState.CONDITIONAL,
                        ExclusionReason: trigSkipReason);
                }

                var desiredTarget = VerifiedUnwantedThirdPartyServiceNames.Contains(svc.ServiceName)
                    ? ServiceStartupType.Disabled
                    : ServiceStartupType.Manual;

                string sigLabel = svc.IsSignatureValid ? $"Signed ({svc.SignerSubject})" : $"Publisher={svc.Publisher}";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.UnwantedBackground,
                    UniversalLifecycleClassification.UnauthorizedBackground,
                    owningApp,
                    $"Verified unnecessary third-party service '{svc.ServiceName}' [{sigLabel}, Start={svc.StartupType}, Binary={svc.BinaryPath}]; no active app session — eligible to set {desiredTarget}.",
                    IsEligibleToManage: true,
                    CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                    AiServiceState: ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE,
                    TargetStartupType: desiredTarget,
                    SafeToStopRuntime: true,
                    SafeToModifyStartup: true);
            }

            if (!string.IsNullOrWhiteSpace(svc.Publisher) || svc.IsSignatureValid)
            {
                string thirdReason = $"Third-party service '{svc.ServiceName}' ({(!string.IsNullOrWhiteSpace(svc.Publisher) ? svc.Publisher : svc.SignerSubject)}) is {svc.StartupType} and not flagged as unnecessary background auto-start; retained.";
                return new ServiceClassificationResult(
                    svc,
                    CandidateLifecycleClass.Ineligible,
                    UniversalLifecycleClassification.UserApprovedPersistent,
                    owningApp,
                    thirdReason,
                    IsEligibleToManage: false,
                    CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                    AiServiceState: ServiceAiLifecycleState.KEEP_ENABLED,
                    ExclusionReason: thirdReason);
            }

            // Fail-closed for all remaining unverified services
            string fallbackUnknown = $"Service '{svc.ServiceName}' ownership/role uncertain; fail-closed as UNKNOWN_NEEDS_REVIEW.";
            return new ServiceClassificationResult(
                svc,
                CandidateLifecycleClass.Unknown,
                UniversalLifecycleClassification.UnknownReviewRequired,
                owningApp,
                fallbackUnknown,
                IsEligibleToManage: false,
                CanonicalCategory: CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW,
                AiServiceState: ServiceAiLifecycleState.UNKNOWN,
                ExclusionReason: fallbackUnknown);
        }

        public StartupClassificationResult ClassifyStartupCandidate(
            StartupSourceCandidate cand,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            AdaptiveProcessManagerConfig config,
            IReadOnlyList<DetectedApplicationSession>? activeSessions = null)
        {
            string cleanName = NormalizeName(cand.ValueOrTaskName);
            string exeName = NormalizeName(Path.GetFileName(cand.ExecutablePath));
            string owningApp = !string.IsNullOrWhiteSpace(cand.OwningAppId) ? cand.OwningAppId : cand.ValueOrTaskName;
            string origin = $"{cand.LocationPath} ({cand.SourceType})";

            var hwVerdict = _protection.EvaluateProcess(
                0,
                string.IsNullOrWhiteSpace(exeName) ? cleanName : exeName,
                cand.ExecutablePath,
                cand.Publisher,
                $"{cand.ValueOrTaskName} {cand.Description}",
                cand.OriginalConfiguration);

            if (hwVerdict.IsProtected)
            {
                CanonicalLifecycleCategory canonicalCat = ResolveProtectionVendorCategory(
                    string.IsNullOrWhiteSpace(exeName) ? cleanName : exeName,
                    cand.ExecutablePath,
                    cand.Publisher,
                    $"{cand.ValueOrTaskName} {cand.Description}",
                    hwVerdict.Category);

                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Protected,
                    canonicalCat,
                    owningApp,
                    origin,
                    hwVerdict.Reason,
                    IsEligibleToManage: false);
            }

            // Protect Microsoft system/inbox Store startup entries (allow EdgeUpdate / OneDrive optional updaters when inactive)
            bool isMicrosoftPub =
                cand.Publisher.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                cand.SignerSubject.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                cand.PackageFamilyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                cand.PackageFamilyName.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase);
            bool isOptionalMsUpdater =
                cleanName.Contains("EdgeUpdate", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("EdgeUpdate", StringComparison.OrdinalIgnoreCase) ||
                cleanName.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) ||
                exeName.Contains("OneDrive", StringComparison.OrdinalIgnoreCase);

            if (isMicrosoftPub && !isOptionalMsUpdater)
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Protected,
                    CanonicalLifecycleCategory.MICROSOFT_SYSTEM,
                    owningApp,
                    origin,
                    $"Microsoft system/inbox startup item '{cand.ValueOrTaskName}' protected.",
                    IsEligibleToManage: false);
            }

            // Unresolved executable path or missing binary fails closed to UNKNOWN_NEEDS_REVIEW
            bool isPackagedCandidate = cand.SourceType is StartupSourceType.MsixStartupTask or StartupSourceType.MsixBackgroundTask;
            if (string.IsNullOrWhiteSpace(cand.ExecutablePath) ||
                (!isPackagedCandidate && !File.Exists(cand.ExecutablePath)))
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Unknown,
                    CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW,
                    owningApp,
                    origin,
                    $"Startup entry '{cand.ValueOrTaskName}' target executable is unresolved or missing on disk; fail-closed as UNKNOWN_NEEDS_REVIEW.",
                    IsEligibleToManage: false);
            }

            // Active user session or active workload/installer protection (window / minimized / tray / encoding / installer / downloading)
            var sessions = activeSessions ?? _sessionDetector.GetActiveSessionsSnapshot();
            string exeDir = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(cand.ExecutablePath);
            string activeProcessReason = string.Empty;
            if (IsAnyActiveSessionSameSuite(exeDir, cand.Publisher, owningApp, sessions) ||
                IsStartupCandidateActiveInProcesses(cand, exeName, exeDir, owningApp, snapshot, out activeProcessReason) ||
                sessions.Any(s =>
                    (!string.IsNullOrEmpty(s.ExecutablePath) && s.ExecutablePath.Equals(cand.ExecutablePath, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(cand.PackageFamilyName) && cand.PackageFamilyName.Equals(s.PackageFamilyName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(s.ApplicationName) && s.ApplicationName.Length >= 4 &&
                     (cand.ValueOrTaskName.Contains(s.ApplicationName, StringComparison.OrdinalIgnoreCase) ||
                      exeName.Contains(s.ApplicationName, StringComparison.OrdinalIgnoreCase)))))
            {
                string whyActive = string.IsNullOrEmpty(activeProcessReason)
                    ? $"Startup entry '{cand.ValueOrTaskName}' belongs to an actively open, minimized, or tray application; governance deferred until inactive."
                    : activeProcessReason;
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Active,
                    CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION,
                    owningApp,
                    origin,
                    whyActive,
                    IsEligibleToManage: false);
            }

            string? hostDependency = FindActiveHostDependency(
                new HostDependencySubject(cand.ValueOrTaskName, cand.Description, cand.ExecutablePath, cand.Publisher,
                    string.Empty, cand.OriginalConfiguration),
                snapshot.Processes);
            if (hostDependency != null)
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Active,
                    CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION,
                    owningApp,
                    origin,
                    $"Startup entry '{cand.ValueOrTaskName}' is required by active host application {hostDependency}; protected.",
                    IsEligibleToManage: false);
            }

            if (IsAppExcludedOrPersistent(cleanName, owningApp, exeDir, config))
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Ineligible,
                    CanonicalLifecycleCategory.THIRD_PARTY_AUTO_START,
                    owningApp,
                    origin,
                    $"Startup entry '{cand.ValueOrTaskName}' is user-excluded or approved persistent.",
                    IsEligibleToManage: false);
            }

            if (IsProtectedLicensingOrAppManagerRole(cleanName, $"{cand.ValueOrTaskName} {cand.Description}", cand.ExecutablePath) ||
                IsProtectedLicensingOrAppManagerRole(exeName, $"{cand.ValueOrTaskName} {cand.Description}", cand.ExecutablePath))
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Protected,
                    CanonicalLifecycleCategory.THIRD_PARTY_AUTO_START,
                    owningApp,
                    origin,
                    $"Startup entry '{cand.ValueOrTaskName}' supports software licensing/activation; protected.",
                    IsEligibleToManage: false);
            }

            bool hasVerifiedPublisherOrSignature =
                cand.IsSignatureValid ||
                !string.IsNullOrWhiteSpace(cand.Publisher) ||
                !string.IsNullOrWhiteSpace(cand.SignerSubject);

            bool isExplicitUpdaterOrHelperRole =
                VerifiedUnwantedBackgroundProcessNames.Contains(cleanName) ||
                VerifiedUnwantedBackgroundProcessNames.Contains(exeName) ||
                IsVerifiedBackgroundRole(exeName, $"{cand.ValueOrTaskName} {cand.OriginalConfiguration}", hasStartupEntry: false) ||
                IsVerifiedBackgroundRole(cleanName, cand.OriginalConfiguration, hasStartupEntry: false);

            // Fail-closed whenever binary has neither valid signature, verified publisher, nor explicit verified updater role
            if (!hasVerifiedPublisherOrSignature && !isExplicitUpdaterOrHelperRole)
            {
                return new StartupClassificationResult(
                    cand,
                    CandidateLifecycleClass.Unknown,
                    CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW,
                    owningApp,
                    origin,
                    $"Startup entry '{cand.ValueOrTaskName}' lacks a verified Authenticode signature or publisher metadata; fail-closed as UNKNOWN_NEEDS_REVIEW.",
                    IsEligibleToManage: false);
            }

            // Universal Governance: Any verified, non-protected, inactive third-party auto-start registration is eligible!
            string sigSummary = cand.IsSignatureValid
                ? $"Authenticode Signed ({cand.SignerSubject})"
                : (!string.IsNullOrWhiteSpace(cand.Publisher) ? $"Publisher={cand.Publisher}" : "Verified role");

            return new StartupClassificationResult(
                cand,
                CandidateLifecycleClass.UnwantedBackground,
                CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                owningApp,
                origin,
                $"Verified non-protected third-party auto-start registration '{cand.ValueOrTaskName}' ({sigSummary}, Source={cand.SourceType}, AppState=Inactive); eligible for governance.",
                IsEligibleToManage: true);
        }

        internal static CanonicalLifecycleCategory ResolveProtectionVendorCategory(
            string name,
            string? path,
            string? publisher,
            string? description,
            ProtectionCategory hwCategory)
        {
            string n = name ?? string.Empty;
            string p = path ?? string.Empty;
            string pub = publisher ?? string.Empty;
            string desc = description ?? string.Empty;
            string combined = $"{n} {p} {pub} {desc}";

            if (hwCategory == ProtectionCategory.WindowsSecurity ||
                n.Equals("WinDefend", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("MsMpEng", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("SecurityHealthService", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("mpssvc", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("Sense", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("wscsvc", StringComparison.OrdinalIgnoreCase))
            {
                return CanonicalLifecycleCategory.SECURITY_PROTECTED;
            }

            if (pub.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                p.Contains(@"\NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("nvcontainer", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("nvdisplay.container", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("nvtelemetrycontainer", StringComparison.OrdinalIgnoreCase) ||
                n.Equals("nvcplui", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("NVDisplay", StringComparison.OrdinalIgnoreCase))
            {
                return CanonicalLifecycleCategory.NVIDIA_DRIVER_OR_SERVICE;
            }

            if (pub.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                p.Contains(@"\Intel\", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("igfx", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("ipf_", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("dptf", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("esif_", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("RstMwService", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("jhi_service", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("LMS", StringComparison.OrdinalIgnoreCase))
            {
                return CanonicalLifecycleCategory.INTEL_DRIVER_OR_SERVICE;
            }

            if (pub.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) ||
                pub.Equals("AMD", StringComparison.OrdinalIgnoreCase) ||
                p.Contains(@"\AMD\", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("AMDRSServ", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("atieclxx", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("atiesrxx", StringComparison.OrdinalIgnoreCase) ||
                n.StartsWith("amd", StringComparison.OrdinalIgnoreCase))
            {
                return CanonicalLifecycleCategory.AMD_DRIVER_OR_SERVICE;
            }

            if (hwCategory is ProtectionCategory.GpuDisplayInfrastructure
                or ProtectionCategory.AudioVendorRealtek or ProtectionCategory.AudioVendorIntelSst
                or ProtectionCategory.AudioVendorNahimic or ProtectionCategory.AudioVendorRazerOrUsbAudio
                or ProtectionCategory.InputHidUsbHardware or ProtectionCategory.NetworkStorageDriver
                or ProtectionCategory.OemHardwareMonitorOrController or ProtectionCategory.AudioInfrastructure
                or ProtectionCategory.AudioAmbiguousFailClosed)
            {
                return CanonicalLifecycleCategory.HARDWARE_DRIVER;
            }

            if (hwCategory == ProtectionCategory.HardwareDriverOrKernel)
            {
                bool isWindowsCoreBinary =
                    (p.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
                     p.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase)) &&
                    !p.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) &&
                    !p.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);

                if (isWindowsCoreBinary ||
                    n.Equals("EventLog", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("RpcSs", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("DcomLaunch", StringComparison.OrdinalIgnoreCase) ||
                    n.Equals("PlugPlay", StringComparison.OrdinalIgnoreCase))
                {
                    return CanonicalLifecycleCategory.WINDOWS_CRITICAL;
                }

                return CanonicalLifecycleCategory.HARDWARE_DRIVER;
            }

            if (p.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
                p.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("Windows Core", StringComparison.OrdinalIgnoreCase) ||
                hwCategory == ProtectionCategory.SelfOptimizer)
            {
                return CanonicalLifecycleCategory.WINDOWS_CRITICAL;
            }

            return hwCategory == ProtectionCategory.WindowsCore
                ? CanonicalLifecycleCategory.WINDOWS_CRITICAL
                : CanonicalLifecycleCategory.MICROSOFT_SYSTEM;
        }

        private static bool IsProtectedLicensingOrAppManagerRole(string cleanName, string desc, string pathOrCmd)
        {
            string combined = $"{cleanName} {desc} {pathOrCmd}";
            foreach (string token in ProtectedVendorOrLicensingTokens)
            {
                if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsActiveWorkBinaryOrCommand(string cleanName, string desc, string cmd)
        {
            foreach (string procName in ActiveWorkProcessNames)
            {
                if (cleanName.Equals(procName, StringComparison.OrdinalIgnoreCase) ||
                    cleanName.Contains(procName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string combined = $"{cleanName} {desc} {cmd}";
            return combined.Contains("encoding", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("rendering", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("installing", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsStrictUpdaterOrTelemetryName(string cleanName) =>
            VerifiedUnwantedBackgroundProcessNames.Contains(cleanName) ||
            BackgroundRoleMatchesUpdater(cleanName, string.Empty) ||
            cleanName.Contains("telemetry", StringComparison.OrdinalIgnoreCase);

        private static bool BackgroundRoleMatchesUpdater(string cleanName, string desc)
        {
            string combined = $"{cleanName} {desc}";
            return combined.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("updater", StringComparison.OrdinalIgnoreCase);
        }

        private static readonly string[] StrictProcessTerminationTokens =
        {
            "update", "updater", "autoupdate", "telemetry", "crashhandler", "crashreporter",
            "crashpad", "crashpad_handler", "crash_handler", "crash_reporter",
            "metrics", "analytics", "webhelper", "backgroundservice", "notificationhelper"
        };

        private static bool IsVerifiedBackgroundProcessTerminationRole(string cleanName, string desc)
        {
            if (cleanName.Equals("eobackgroundtestworker", StringComparison.OrdinalIgnoreCase))
                return true;

            string combined = $"{cleanName} {desc}";
            foreach (string token in StrictProcessTerminationTokens)
            {
                if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool IsVerifiedBackgroundRole(string cleanName, string desc, bool hasStartupEntry)
        {
            if (cleanName.Equals("eobackgroundtestworker", StringComparison.OrdinalIgnoreCase))
                return true;

            string combined = $"{cleanName} {desc}";
            foreach (string token in BackgroundRoleTokens)
            {
                if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // Standalone third-party startup entry with NO active window/session & verified third-party publisher
            // is only marked unwanted if its name/description matches background agent/helper/launcher patterns, not blind user tools
            if (hasStartupEntry &&
                (combined.Contains("launcher", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("helper", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("agent", StringComparison.OrdinalIgnoreCase) ||
                 combined.Contains("sync", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static bool IsVerifiedBackgroundServiceRole(DiscoveredServiceInfo svc)
        {
            string binDir = svc.BinaryPath ?? string.Empty;
            if (binDir.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) ||
                binDir.Contains(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
                binDir.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) ||
                binDir.Contains(@"\NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                binDir.Contains(@"\Intel\", StringComparison.OrdinalIgnoreCase) ||
                binDir.Contains(@"\AMD\", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IsProtectedLicensingOrAppManagerRole(svc.ServiceName, $"{svc.DisplayName} {svc.Description}", binDir))
            {
                return false;
            }

            string combined = $"{svc.ServiceName} {svc.DisplayName} {svc.Description}";
            foreach (string token in BackgroundRoleTokens)
            {
                if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool IsSharedSystemOrRootDirectory(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            string trimmed = dir.TrimEnd('\\');
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            return trimmed.EndsWith(@"\Program Files", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.EndsWith(@"\Program Files (x86)", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.EndsWith(@"\Temp", StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrEmpty(winDir) && trimmed.Equals(winDir, StringComparison.OrdinalIgnoreCase)) ||
                   trimmed.EndsWith(@"\Windows", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.EndsWith(@"\Windows\System32", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.EndsWith(@"\Windows\SysWOW64", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.EndsWith(@"\Windows\WinSxS", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAnyActiveSessionSameSuite(
            string installDir,
            string publisher,
            string owningApp,
            IReadOnlyList<DetectedApplicationSession> sessions)
        {
            bool skipDirMatch = IsSharedSystemOrRootDirectory(installDir);
            foreach (var s in sessions)
            {
                if (!s.IsUserActive) continue;

                if (!skipDirMatch &&
                    !string.IsNullOrEmpty(installDir) &&
                    !string.IsNullOrEmpty(s.InstallDirectory) &&
                    !IsSharedSystemOrRootDirectory(s.InstallDirectory) &&
                    installDir.StartsWith(s.InstallDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(s.ApplicationName) &&
                    s.ApplicationName.Length >= 4 &&
                    owningApp.Contains(s.ApplicationName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsProtectedInfrastructureService(DiscoveredServiceInfo svc)
        {
            string combined = $"{svc.ServiceName} {svc.DisplayName} {svc.Description} {svc.BinaryPath}";
            foreach (string token in ProtectedInfrastructureServiceTokens)
            {
                if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsThirdPartyDesktopAppLocation(string? binaryPath)
        {
            if (string.IsNullOrWhiteSpace(binaryPath)) return false;
            return binaryPath.Contains(@"\Program Files\", StringComparison.OrdinalIgnoreCase) ||
                   binaryPath.Contains(@"\Program Files (x86)\", StringComparison.OrdinalIgnoreCase) ||
                   binaryPath.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) ||
                   binaryPath.Contains(@"\ProgramData\", StringComparison.OrdinalIgnoreCase) ||
                   binaryPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsStartupCandidateActiveInProcesses(
            StartupSourceCandidate cand,
            string exeName,
            string exeDir,
            string owningApp,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot,
            out string activeReason)
        {
            activeReason = string.Empty;
            if (snapshot?.Processes == null || snapshot.Processes.Count == 0)
                return false;

            string svcOwnNorm = Path.GetFileNameWithoutExtension(cand.ExecutablePath);
            bool hasInstallerActive = false;

            foreach (var proc in snapshot.Processes)
            {
                string procClean = NormalizeName(proc.Identity.ProcessName);
                if (string.IsNullOrEmpty(procClean)) continue;

                // Protect while installer/setup is actively modifying this suite or msiexec is active
                if (procClean.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                    procClean.Equals("winget", StringComparison.OrdinalIgnoreCase) ||
                    ((procClean.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                      procClean.Contains("install", StringComparison.OrdinalIgnoreCase) ||
                      procClean.Contains("unins", StringComparison.OrdinalIgnoreCase)) &&
                     proc.Identity.SessionId > 0 &&
                     (IsSuiteRelated(proc.InstallDirectory, proc.Publisher, procClean, exeDir, cand.Publisher, owningApp) ||
                      (!string.IsNullOrEmpty(exeName) && procClean.Contains(exeName, StringComparison.OrdinalIgnoreCase)))))
                {
                    hasInstallerActive = true;
                }

                if (proc.Identity.SessionId <= 0) continue;

                // An AUTOMATIC_BACKGROUND_LAUNCH spawned by startup/session-connected task without an active window
                // must NOT trigger circular deferral of its own startup registration.
                if (proc.LaunchProvenance == ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH &&
                    !IsActiveWorkBinaryOrCommand(procClean, proc.FileDescription, proc.CommandLine))
                    continue;

                bool sameBinary = (!string.IsNullOrEmpty(cand.ExecutablePath) &&
                                   !string.IsNullOrEmpty(proc.Identity.ExecutablePath) &&
                                   cand.ExecutablePath.Equals(proc.Identity.ExecutablePath, StringComparison.OrdinalIgnoreCase)) ||
                                  (!string.IsNullOrEmpty(exeName) &&
                                   procClean.Equals(exeName, StringComparison.OrdinalIgnoreCase));

                bool sameSuite = IsSuiteRelated(proc.InstallDirectory, proc.Publisher, procClean, exeDir, cand.Publisher, owningApp);

                if ((sameBinary || sameSuite) &&
                    !procClean.EndsWith("update", StringComparison.OrdinalIgnoreCase) &&
                    !procClean.EndsWith("updater", StringComparison.OrdinalIgnoreCase) &&
                    !IsStrictUpdaterOrTelemetryName(procClean) &&
                    !IsVerifiedBackgroundProcessTerminationRole(procClean, proc.FileDescription))
                {
                    activeReason = $"Deferred: associated application process '{proc.Identity.ProcessName}' (PID {proc.Identity.ProcessId}) is running in active user session {proc.Identity.SessionId}.";
                    return true;
                }

                if (sameBinary && IsActiveWorkBinaryOrCommand(procClean, proc.FileDescription, proc.CommandLine))
                {
                    activeReason = $"Deferred: process '{proc.Identity.ProcessName}' (PID {proc.Identity.ProcessId}) is performing active work.";
                    return true;
                }
            }

            if (hasInstallerActive && IsAnySuiteInstallerMatch(cand, exeDir, snapshot))
            {
                activeReason = $"Deferred: installer or updater transaction is active for '{owningApp}'.";
                return true;
            }

            return false;
        }

        private static bool IsAnySuiteInstallerMatch(
            StartupSourceCandidate cand,
            string exeDir,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot)
        {
            foreach (var p in snapshot.Processes)
            {
                string n = NormalizeName(p.Identity.ProcessName);
                if (n.Equals("msiexec", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.CommandLine))
                {
                    if (!string.IsNullOrEmpty(cand.OwningAppId) &&
                        p.CommandLine.Contains(cand.OwningAppId, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                if (!string.IsNullOrEmpty(exeDir) && !string.IsNullOrEmpty(p.InstallDirectory) &&
                    p.InstallDirectory.StartsWith(exeDir, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsSuiteRelated(
            string procInstallDir,
            string procPublisher,
            string procCleanName,
            string targetInstallDir,
            string targetPublisher,
            string targetOwningApp)
        {
            if (!string.IsNullOrEmpty(procInstallDir) && !string.IsNullOrEmpty(targetInstallDir) &&
                !IsSharedSystemOrRootDirectory(targetInstallDir) &&
                !IsSharedSystemOrRootDirectory(procInstallDir) &&
                (procInstallDir.Equals(targetInstallDir, StringComparison.OrdinalIgnoreCase) ||
                 procInstallDir.StartsWith(targetInstallDir + "\\", StringComparison.OrdinalIgnoreCase) ||
                 targetInstallDir.StartsWith(procInstallDir + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(targetOwningApp) && targetOwningApp.Length >= 4 &&
                procCleanName.Contains(targetOwningApp, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsAssociatedApplicationOrHostOpenInSnapshot(
            DiscoveredServiceInfo svc,
            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot snapshot)
        {
            if (snapshot?.Processes == null || snapshot.Processes.Count == 0)
                return false;

            bool isUltraViewer =
                svc.ServiceName.Contains("UltraView", StringComparison.OrdinalIgnoreCase) ||
                svc.DisplayName.Contains("UltraViewer", StringComparison.OrdinalIgnoreCase) ||
                (svc.InstallDirectory ?? string.Empty).Contains("UltraViewer", StringComparison.OrdinalIgnoreCase);

            bool isMaxonOrRedGiant =
                svc.ServiceName.Contains("Maxon", StringComparison.OrdinalIgnoreCase) ||
                svc.ServiceName.Contains("Red Giant", StringComparison.OrdinalIgnoreCase) ||
                svc.ServiceName.Contains("RGContent", StringComparison.OrdinalIgnoreCase) ||
                svc.Publisher.Contains("Maxon", StringComparison.OrdinalIgnoreCase) ||
                svc.Publisher.Contains("Red Giant", StringComparison.OrdinalIgnoreCase) ||
                (svc.InstallDirectory ?? string.Empty).Contains(@"\Maxon", StringComparison.OrdinalIgnoreCase) ||
                (svc.InstallDirectory ?? string.Empty).Contains(@"\Red Giant", StringComparison.OrdinalIgnoreCase);

            string svcBinName = NormalizeName(Path.GetFileName(svc.BinaryPath));

            foreach (var proc in snapshot.Processes)
            {
                string procClean = NormalizeName(proc.Identity.ProcessName);
                if (string.IsNullOrEmpty(procClean)) continue;

                // Protect service whenever any interactive desktop process in the same suite (e.g. UltraViewer_Desktop.exe) is open/minimized/tray
                if (isUltraViewer &&
                    proc.Identity.SessionId > 0 &&
                    (procClean.Contains("UltraViewer_Desktop", StringComparison.OrdinalIgnoreCase) ||
                     procClean.Equals("UltraViewer", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                // Protect Red Giant Service / Maxon Install Helper whenever ANY Maxon, Red Giant, NLE/3D host app, or installer is running
                if (isMaxonOrRedGiant)
                {
                    if (MaxonAndRedGiantHostProcessNames.Any(h =>
                            procClean.Equals(h, StringComparison.OrdinalIgnoreCase) ||
                            procClean.Contains(h, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }

                    if (proc.Identity.SessionId > 0 &&
                        (!string.IsNullOrEmpty(proc.InstallDirectory) &&
                         (proc.InstallDirectory.Contains(@"\Maxon", StringComparison.OrdinalIgnoreCase) ||
                          proc.InstallDirectory.Contains(@"\Red Giant", StringComparison.OrdinalIgnoreCase))) &&
                        !procClean.Equals(svcBinName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                // Universal active-application suite match for ANY installed desktop application!
                if (proc.Identity.SessionId > 0 &&
                    !procClean.Equals(svcBinName, StringComparison.OrdinalIgnoreCase) &&
                    !procClean.EndsWith("update", StringComparison.OrdinalIgnoreCase) &&
                    !procClean.EndsWith("updater", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsSuiteRelated(proc.InstallDirectory, proc.Publisher, procClean, svc.InstallDirectory ?? string.Empty, svc.Publisher, svc.ProductName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsAppExcludedOrPersistent(
            string targetName,
            string owningApp,
            string installDir,
            AdaptiveProcessManagerConfig config)
        {
            foreach (string id in config.ExcludedAppIds.Concat(config.UserApprovedPersistentAppIds))
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (id.Equals(targetName, StringComparison.OrdinalIgnoreCase) ||
                    id.Equals(owningApp, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(installDir) && installDir.Contains(id, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        private static string NormalizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string t = name.Trim();
            return t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
        }
    }
}
