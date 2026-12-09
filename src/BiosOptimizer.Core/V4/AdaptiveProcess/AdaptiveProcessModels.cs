#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public enum AppComponentType
    {
        WindowsService,
        BackgroundProcess,
        HelperProcess,
        ScheduledTask,
        StartupEntry
    }

    public enum ComponentRole
    {
        RequiredRuntime,
        OptionalBackground,
        Updater,
        Maintenance,
        SharedDependency,
        HardwareDependency,
        HardwareAgent,
        DeviceControlService,
        ProfileService,
        DpiService,
        LightingService,
        Telemetry,
        CrashReporter,
        Unknown
    }

    /// <summary>
    /// Three independent application lifecycle policies:
    /// A. ActiveSessionOnly: ordinary applications running only while user is actively using the app.
    /// B. UserApprovedPersistent: user-approved peripheral applications whose hardware agents remain active in background.
    /// C. PermanentlyProtected: core Windows, Lenovo, Intel, NVIDIA, AMD, and Error Optimizer components.
    /// </summary>
    public enum ApplicationLifecyclePolicy
    {
        ActiveSessionOnly = 0,
        UserApprovedPersistent = 1,
        PermanentlyProtected = 2
    }

    public enum AppComponentClassification
    {
        Protected,
        Active,
        OnDemand,
        Inactive,
        Shared,
        HardwareDependency,
        Unknown,
        BlockedBySafetyPolicy
    }

    /// <summary>
    /// Authoritative 8-state service lifecycle classification for AI Process Killer (§5).
    /// Separates runtime stop eligibility from persistent startup optimization safety.
    /// </summary>
    public enum ServiceAiLifecycleState
    {
        SAFE_TO_STOP_AND_DISABLE = 0,
        SAFE_TO_STOP_ONLY = 1,
        CONDITIONAL = 2,
        KEEP_ENABLED = 3,
        UNKNOWN = 4,
        ALREADY_OPTIMIZED = 5,
        BLOCKED = 6,
        FAILED = 7
    }

    /// <summary>
    /// Canonical 15-category backend classification taxonomy shared across processes, services, and startup items.
    /// </summary>
    public enum CanonicalLifecycleCategory
    {
        WINDOWS_CRITICAL,
        MICROSOFT_SYSTEM,
        INTEL_DRIVER_OR_SERVICE,
        AMD_DRIVER_OR_SERVICE,
        NVIDIA_DRIVER_OR_SERVICE,
        HARDWARE_DRIVER,
        SECURITY_PROTECTED,
        USER_ACTIVE_APPLICATION,
        USER_MINIMIZED_APPLICATION,
        USER_TRAY_APPLICATION,
        ACTIVE_BACKGROUND_TASK,
        THIRD_PARTY_AUTO_START,
        THIRD_PARTY_SERVICE,
        UNWANTED_AUTO_START_CANDIDATE,
        UNKNOWN_NEEDS_REVIEW
    }

    /// <summary>
    /// Deterministic 11-category process execution policy taxonomy (Section 6).
    /// Enforces the strict rule: only Protected (System/Hardware/Optimizer) and
    /// Active Application components/dependencies may run.
    /// </summary>
    public enum ExecutionPolicyCategory
    {
        ProtectedSystem,
        ProtectedHardware,
        ProtectedErrorOptimizer,
        ActiveApplication,
        RequiredApplicationDependency,
        UserApprovedPersistent,
        OptionalBackground,
        Updater,
        Maintenance,
        SharedDependency,
        Unknown,
        Blocked
    }

    /// <summary>
    /// Types of persistent launch mechanisms used by third-party applications (Section 4).
    /// </summary>
    public enum LaunchSourceType
    {
        RegistryRun,
        RegistryRunOnce,
        StartupFolder,
        ScheduledTask,
        WindowsService,
        BackgroundLauncher,
        ServiceRecovery,
        Unknown
    }

    public enum ServiceRunningState
    {
        Running,
        Stopped,
        StartPending,
        StopPending,
        Paused,
        Unavailable,
        Unknown
    }

    public enum ServiceStartupType
    {
        Automatic,
        AutomaticDelayedStart,
        Manual,
        Disabled,
        Unknown
    }

    /// <summary>
    /// Provenance classification distinguishing manual user application launches
    /// from automatic logon/task/service/background launches.
    /// </summary>
    public enum ProcessLaunchProvenance
    {
        Unknown = 0,
        USER_INITIATED_LAUNCH = 1,
        AUTOMATIC_BACKGROUND_LAUNCH = 2
    }

    /// <summary>
    /// Universal 10-class component taxonomy covering OS, hardware, UX, on-demand, shared, and unknown components.
    /// </summary>
    public enum UniversalComponentClass
    {
        WINDOWS_CRITICAL = 0,
        DRIVER_AND_HARDWARE = 1,
        SECURITY_PROTECTED = 2,
        USER_EXPERIENCE_CRITICAL = 3,
        THIRD_PARTY_AUTO_START = 4,
        THIRD_PARTY_ON_DEMAND = 5,
        THIRD_PARTY_SHARED_DEPENDENCY = 6,
        USER_LAUNCHED_ACTIVE = 7,
        BACKGROUND_MAINTENANCE = 8,
        UNKNOWN = 9
    }

    public enum OwnershipConfidence
    {
        High,
        Medium,
        Low,
        Unknown
    }

    public enum AppLifecycleState
    {
        Stopped,
        Running,
        GracePeriod
    }

    /// <summary>
    /// Five condition-aware lifecycle classes:
    /// A. EssentialAlways: Permanently protected kernel, security, drivers, hardware thermal/power controllers.
    /// B. RequiredWhenApplicationActive: Companion processes permitted only while their application is active.
    /// C. RequiredWhenFeatureActive: Companion processes permitted only while a specific feature is actively invoked.
    /// D. OptionalBackground: Unnecessary telemetry, promotions, and optional background renderers kept dormant.
    /// E. OptionalUpdater: Background updater workers and maintenance tasks kept dormant during standard user sessions.
    /// </summary>
    public enum LifecycleConditionClass
    {
        EssentialAlways = 0,
        RequiredWhenApplicationActive = 1,
        RequiredWhenFeatureActive = 2,
        OptionalBackground = 3,
        OptionalUpdater = 4
    }

    /// <summary>
    /// Decision A: Termination Safety Evaluation.
    /// Independent, non-bypassable barrier determining whether a process is categorically prohibited from termination.
    /// A lifecycle classification can NEVER override a termination safety barrier.
    /// </summary>
    public class TerminationSafetyVerdict
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public bool IsCategoricallyProtected { get; set; }
        public bool IsIdentityVerified { get; set; }
        public bool IsPublisherAndPathTrusted { get; set; }
        public bool IsSharedHostOrInfrastructure { get; set; }
        public bool IsPartOfErrorOptimizer { get; set; }
        public bool IsTerminationExplicitlyProhibited { get; set; }
        public string BarrierReason { get; set; } = string.Empty;
        public string Reason { get => BarrierReason; set => BarrierReason = value; }

        /// <summary>
        /// A process is safe to terminate ONLY IF it passes ALL termination safety barriers:
        /// it must NOT be categorically protected, NOT be a shared host, NOT be Error Optimizer,
        /// NOT be explicitly prohibited, and its binary identity MUST be verified.
        /// </summary>
        public bool IsTerminationSafe =>
            !IsCategoricallyProtected &&
            !IsSharedHostOrInfrastructure &&
            !IsPartOfErrorOptimizer &&
            !IsTerminationExplicitlyProhibited &&
            IsIdentityVerified;
    }

    /// <summary>
    /// Decision B: Runtime Necessity Evaluation.
    /// Evaluates whether a process is currently required based on application state, active features, and workloads.
    /// Evaluated independently from Termination Safety.
    /// </summary>
    public class RuntimeNecessityVerdict
    {
        public LifecycleConditionClass ConditionClass { get; set; } = LifecycleConditionClass.EssentialAlways;
        public bool IsAssociatedAppRunning { get; set; }
        public bool IsAssociatedFeatureActive { get; set; }
        public bool IsPerformingWork { get; set; }
        public bool IsDependencyRequired { get; set; }
        public bool IsApprovedPersistent { get; set; }
        public string NecessityReason { get; set; } = string.Empty;
        public string Reason { get => NecessityReason; set => NecessityReason = value; }
        public string? AssociatedFeature { get; set; }
        public string? OwningAppId { get; set; }

        private bool? _isCurrentlyNeeded;

        /// <summary>
        /// Indicates whether the process is currently needed by the user, an active application, or an active feature.
        /// </summary>
        public bool IsCurrentlyNeeded
        {
            get => _isCurrentlyNeeded ?? (
                ConditionClass == LifecycleConditionClass.EssentialAlways ||
                (ConditionClass == LifecycleConditionClass.RequiredWhenApplicationActive && IsAssociatedAppRunning) ||
                (ConditionClass == LifecycleConditionClass.RequiredWhenFeatureActive && IsAssociatedFeatureActive) ||
                IsPerformingWork ||
                IsDependencyRequired ||
                IsApprovedPersistent);
            set => _isCurrentlyNeeded = value;
        }
    }

    public class ManagedComponent
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public AppComponentType Type { get; set; } = AppComponentType.WindowsService;
        public ComponentRole Role { get; set; } = ComponentRole.Unknown;
        public string AppId { get; set; } = string.Empty;
        public string? Publisher { get; set; }
        public string? ExecutablePath { get; set; }
        public AppComponentClassification Classification { get; set; } = AppComponentClassification.Unknown;
        public ServiceRunningState CurrentRunningState { get; set; } = ServiceRunningState.Unknown;
        public ServiceStartupType CurrentStartupType { get; set; } = ServiceStartupType.Unknown;
        public ServiceStartupType OriginalStartupType { get; set; } = ServiceStartupType.Unknown;
        public ServiceRunningState OriginalRunningState { get; set; } = ServiceRunningState.Unknown;
        public bool IsShared { get; set; }
        public List<string> SharedWithAppIds { get; set; } = new();
        public List<string> DependentServices { get; set; } = new();
        public List<string> ServicesDependedOn { get; set; } = new();
        public OwnershipConfidence Confidence { get; set; } = OwnershipConfidence.Unknown;
        public bool IsRequiredForApp { get; set; }
        public string? ClassificationReason { get; set; }
        public string? ProtectionReason { get; set; }
        public string? RecommendedAction { get; set; }
        public LifecycleConditionClass ConditionClass { get; set; } = LifecycleConditionClass.EssentialAlways;
        public string? AssociatedFeature { get; set; }
        public string CanonicalCategory { get; set; } = nameof(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
        public string StartupOrigin { get; set; } = string.Empty;
        public bool IsProtected { get; set; } = true;
        public bool RequiresAdmin { get; set; }
        public bool CanRestore { get; set; }
        public string? ActionOutcome { get; set; }
        public bool IsNewlyDiscovered { get; set; }
        public DateTime? FirstDiscoveredUtc { get; set; }
        public string GovernanceState { get; set; } = string.Empty;
        public bool IsSignatureValid { get; set; }
        public string SignerSubject { get; set; } = string.Empty;
        public string AiServiceClassification { get; set; } = string.Empty;
        public string TargetStartupType { get; set; } = string.Empty;
        public bool DelayedAutoStart { get; set; }
        public bool TriggerStart { get; set; }
        public string HostingProcessName { get; set; } = string.Empty;

        public bool IsHardwareRequiredComponent =>
            Role == ComponentRole.HardwareAgent ||
            Role == ComponentRole.DeviceControlService ||
            Role == ComponentRole.ProfileService ||
            Role == ComponentRole.DpiService ||
            Role == ComponentRole.LightingService ||
            Role == ComponentRole.HardwareDependency ||
            Role == ComponentRole.RequiredRuntime;

        public bool IsDormantComponent =>
            Role == ComponentRole.Updater ||
            Role == ComponentRole.Telemetry ||
            Role == ComponentRole.CrashReporter ||
            Role == ComponentRole.Maintenance;
    }

    public class ManagedApplication
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string InstallPath { get; set; } = string.Empty;
        public string MainExecutablePath { get; set; } = string.Empty;
        public List<string> MainProcessNames { get; set; } = new();
        public bool IsRunning { get; set; }
        public int ActiveProcessCount { get; set; }
        public List<int> ActiveProcessIds { get; set; } = new();
        public double TotalCpuPercent { get; set; }
        public double TotalWorkingSetMb { get; set; }
        public bool IsExcluded { get; set; }
        public ApplicationLifecyclePolicy LifecyclePolicy { get; set; } = ApplicationLifecyclePolicy.ActiveSessionOnly;
        public bool IsUserApprovedPersistent => LifecyclePolicy == ApplicationLifecyclePolicy.UserApprovedPersistent;
        public DateTime? PersistentApprovalGrantedAt { get; set; }
        public AppLifecycleState State { get; set; } = AppLifecycleState.Stopped;
        public int GracePeriodRemainingSeconds { get; set; }
        public List<ManagedComponent> Components { get; set; } = new();
        public List<ManagedLaunchSource> LaunchSources { get; set; } = new();
        public bool HasActiveWindow { get; set; }
        public bool IsMinimized { get; set; }
        public bool RespectBackgroundAppsSetting { get; set; } = true;
        public bool HasOnboardMemory { get; set; }
        public bool KeepHardwareProfileActive { get; set; } = true;
        public DateTime? LastLaunchedAt { get; set; }
        public DateTime? LastExitedAt { get; set; }
    }

    /// <summary>
    /// Represents a persistent launch mechanism discovered on the system (Run key, Startup folder, Scheduled Task).
    /// </summary>
    public class ManagedLaunchSource
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string ApplicationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public LaunchSourceType SourceType { get; set; } = LaunchSourceType.Unknown;
        public string Location { get; set; } = string.Empty; // Registry path or folder path
        public string ValueName { get; set; } = string.Empty; // Registry value name or file/task name
        public string Command { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public bool IsNeutralized { get; set; }
        public string? OriginalCommand { get; set; }
        public bool UserAuthorized { get; set; } = false;
        public string? TargetOperation { get; set; }
        public string? AuthorizationToken { get; set; }
    }

    /// <summary>
    /// Deterministic runtime evaluation verdict for a process against the allowlist execution policy.
    /// </summary>
    public class ProcessExecutionVerdict
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public ExecutionPolicyCategory Category { get; set; } = ExecutionPolicyCategory.Unknown;
        public bool AllowedToRun { get; set; }
        public string Reason { get; set; } = string.Empty;
        public LifecycleConditionClass ConditionClass { get; set; } = LifecycleConditionClass.EssentialAlways;
        public string? AssociatedFeature { get; set; }
        public string CanonicalCategory { get; set; } = nameof(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW);
        public string StartupOrigin { get; set; } = string.Empty;
        public bool IsProtected { get; set; } = true;
        public bool RequiresAdmin { get; set; }
        public bool CanRestore { get; set; }
        public string? ActionOutcome { get; set; }
        public bool IsNewlyDiscovered { get; set; }
        public DateTime? FirstDiscoveredUtc { get; set; }
        public string GovernanceState { get; set; } = string.Empty;
        public bool IsSignatureValid { get; set; }
        public string SignerSubject { get; set; } = string.Empty;
        public string AiServiceClassification { get; set; } = string.Empty;
        public string TargetStartupType { get; set; } = string.Empty;
        public bool DelayedAutoStart { get; set; }
        public bool TriggerStart { get; set; }
        public string HostingProcessName { get; set; } = string.Empty;
        public string? OwningAppId { get; set; }
        public string? IdentifiedLaunchSource { get; set; }
        public bool IsUnknown { get; set; }

        /// <summary>
        /// Decision A: Termination Safety evaluation.
        /// </summary>
        public TerminationSafetyVerdict SafetyEvaluation { get; set; } = new();

        /// <summary>
        /// Decision B: Runtime Necessity evaluation.
        /// </summary>
        public RuntimeNecessityVerdict NecessityEvaluation { get; set; } = new();

        /// <summary>
        /// Flag indicating that termination was blocked specifically by the Termination Safety Barrier.
        /// </summary>
        public bool TerminationBlockedBySafety { get; set; }
    }

    public class StateJournalEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string TransactionId { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public string ComponentId { get; set; } = string.Empty;
        public string ComponentName { get; set; } = string.Empty;
        private string? _componentKey;
        public string ComponentKey { get => !string.IsNullOrEmpty(_componentKey) ? _componentKey : ComponentId; set => _componentKey = value; }
        public AppComponentType ComponentType { get; set; }
        public ComponentRole ComponentRole { get; set; } = ComponentRole.Unknown;
        public string AppId { get; set; } = string.Empty;
        public ServiceStartupType OriginalStartupType { get; set; } = ServiceStartupType.Unknown;
        public ServiceRunningState OriginalRunningState { get; set; } = ServiceRunningState.Unknown;
        public ServiceStartupType RequestedStartupType { get; set; } = ServiceStartupType.Unknown;
        public ServiceRunningState RequestedRunningState { get; set; } = ServiceRunningState.Unknown;
        public string Action { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public OwnershipConfidence OwnershipConfidence { get; set; } = OwnershipConfidence.Unknown;
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public bool IsReverted { get; set; }
        public DateTime? RevertedAt { get; set; }
        public string OwnerUserSid { get; set; } = string.Empty;
        public string OriginalLocationPath { get; set; } = string.Empty;
        public string OriginalValueName { get; set; } = string.Empty;
        public string OriginalRawValue { get; set; } = string.Empty;
        public bool OriginalDelayedAutoStart { get; set; }
        public bool OriginalTriggerStart { get; set; }
        public string BatchId { get; set; } = string.Empty;
        public DateTime? LastVerifiedUtc { get; set; }
    }

    public class StateJournalFile
    {
        public int Version { get; set; } = 1;
        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<StateJournalEntry> Entries { get; set; } = new();
    }

    public class ActivityLogEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string AppName { get; set; } = string.Empty;
        public string ComponentName { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Result { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool IsSuccess { get; set; } = true;
    }

    public class AdaptiveProcessManagerConfig
    {
        public bool IsEnabled { get; set; } = true;
        public AutonomousOperationMode AutonomousMode { get; set; } = AutonomousOperationMode.OBSERVE;
        public bool AutoActivationEnabled { get; set; } = true;
        public bool AutoCleanupEnabled { get; set; } = false; // Disabled by default for user application safety
        public bool StrictAllowlistOnlyMode { get; set; } = true;
        public bool ConditionAwareLifecycleEnabled { get; set; } = true;
        public bool KeepHardwareProfilesActive { get; set; } = true;
        public bool ModifyPermanentStartupConfig { get; set; } = false; // Never mutate permanent startup entries during routine cleanup unless explicitly authorized
        public int GracePeriodSeconds { get; set; } = 10;
        public bool AutoScanEnabled { get; set; } = true;
        public int ScanIntervalMinutes { get; set; } = 5;
        public DateTime? LastScanUtc { get; set; }
        public List<string> ExcludedAppIds { get; set; } = new();
        public List<string> UserApprovedPersistentAppIds { get; set; } = new();
    }

    public class AdaptiveProcessManagerStatus
    {
        public bool IsEnabled { get; set; }
        public AutonomousOperationMode AutonomousMode { get; set; } = AutonomousOperationMode.OBSERVE;
        public bool IsBackgroundEngineRunning { get; set; }
        public bool StartupPolicyEnabled { get; set; } = true;
        public bool MasterAiEnabled { get; set; } = true;
        public bool FeatureEnabled { get; set; } = true;
        public bool InitialDiscoveryCompleted { get; set; }
        public string WorkerState { get; set; } = "Disabled"; // StartupEnabled | Starting | Running | Disabled | StartupFailed
        public string StartupStatusLabel { get; set; } = "Disabled";
        public DateTime? LastStartupInitUtc { get; set; }
        public string? LastStartupTrigger { get; set; }
        public string HostMode { get; set; } = "Background Service";
        public DateTime? LastHeartbeatUtc { get; set; }
        public string LastRecoveryStatus { get; set; } = "Verified Clean (0 orphaned operations)";
        public string? LastError { get; set; }
        public string CurrentOperation { get; set; } = "Idle / Monitoring";
        public bool AutoActivationEnabled { get; set; }
        public bool AutoCleanupEnabled { get; set; }
        public bool StrictAllowlistOnlyMode { get; set; }
        public bool ConditionAwareLifecycleEnabled { get; set; } = true;
        public bool KeepHardwareProfilesActive { get; set; } = true;
        public int GracePeriodSeconds { get; set; }
        public int TotalManagedApps { get; set; }
        public int ActiveAppsCount { get; set; }
        public int UserApprovedPersistentAppsCount { get; set; }
        public int OnDemandComponentsCount { get; set; }
        public int ProtectedComponentsCount { get; set; }
        public int OptimizedBackgroundComponentsCount { get; set; }
        public int TerminatedProcessesCount { get; set; }
        public int ServicesStoppedCount { get; set; }
        public int ServicesStartupDisabledCount { get; set; }
        public int ServicesAlreadyOptimizedCount { get; set; }
        public int ServicesConditionalSkippedCount { get; set; }
        public int ServicesProtectedSkippedCount { get; set; }
        public int ServicesUnknownSkippedCount { get; set; }
        public int ServicesBlockedCount { get; set; }
        public int ServicesFailedCount { get; set; }
        public long ServiceDiscoveryMs { get; set; }
        public long ServiceEligibilityMs { get; set; }
        public long ServiceRuntimeCleanupMs { get; set; }
        public long ServiceStartupOptimizationMs { get; set; }
        public long ServiceVerificationMs { get; set; }
        public long LastPipelineDurationMs { get; set; }
        public string LastBatchId { get; set; } = string.Empty;
        public int DiscoveredLaunchSourcesCount { get; set; }
        public int NeutralizedLaunchSourcesCount { get; set; }

        // Live Windows Process Snapshot Metrics (Section 5)
        public int TotalProcessInstances { get; set; }
        public int ProtectedProcessesCount { get; set; }
        public int ActiveAppProcessesCount { get; set; }
        public int PersistentHardwareProcessesCount { get; set; }
        public int UnnecessaryOptionalProcessesCount { get; set; }
        public int UnknownProcessesCount { get; set; }
        public int TotalBackgroundProcessesCount { get; set; }

        // Condition-Aware 5-Class Breakdown Metrics
        public int EssentialAlwaysProcessesCount { get; set; }
        public int RequiredWhenAppActiveProcessesCount { get; set; }
        public int RequiredWhenFeatureActiveProcessesCount { get; set; }
        public int OptionalBackgroundProcessesCount { get; set; }
        public int OptionalUpdaterProcessesCount { get; set; }

        public int ActiveSessionsCount { get; set; }
        public int HardwareRetainedCount { get; set; }
        public int UnauthorizedBackgroundCount { get; set; }
        public int StartupCandidatesCount { get; set; }
        public int ManagedStartupEntriesCount { get; set; }
        public int DisabledStartupEntriesCount { get; set; }

        // Global Third-Party Startup Governance Telemetry
        public int TotalStartupEntriesDiscovered { get; set; }
        public int ThirdPartyStartupEntriesCount { get; set; }
        public int EligibleGovernanceCandidatesCount { get; set; }
        public int ProtectedStartupEntriesCount { get; set; }
        public int UnknownStartupEntriesCount { get; set; }
        public int NewlyDiscoveredStartupCount { get; set; }
        public int DeferredActiveAppsCount { get; set; }
        public int GovernedStartupSuccessCount { get; set; }
        public int GovernedStartupFailureCount { get; set; }
        public DateTime? LastReconciliationUtc { get; set; }
        public DateTime? NextReconciliationDueUtc { get; set; }
        public string NextReconciliationStatus { get; set; } = "Standing by";
        public bool AutoScanEnabled { get; set; } = true;
        public int ScanIntervalMinutes { get; set; } = 5;
        public DateTime? LastScanUtc { get; set; }
        public DateTime? NextScanUtc { get; set; }
        public List<string> ProtectedAppIds { get; set; } = new();
        public bool EventWatcherActive { get; set; }
        public string WatcherStatus { get; set; } = "Not started";

        public bool IsInstallationInProgress { get; set; }
        public string ActiveInstallerDetails { get; set; } = string.Empty;

        public List<ApplicationSessionRecord> ActiveSessions { get; set; } = new();
        public List<ManagedApplication> ManagedApplications { get; set; } = new();
        public List<ManagedComponent> ProtectedComponents { get; set; } = new();
        public List<ActivityLogEntry> RecentActivity { get; set; } = new();
    }

    public class PersistentModeExplanation
    {
        public string ApplicationId { get; set; } = string.Empty;
        public string ApplicationDisplayName { get; set; } = string.Empty;
        public bool IsAlreadyApproved { get; set; }
        public List<ManagedComponent> PersistentComponents { get; set; } = new();
        public List<ManagedComponent> DormantComponents { get; set; } = new();
        public string ExplanationText { get; set; } = string.Empty;
    }

    public class AppLaunchResult
    {
        public bool Success { get; set; }
        public int? LaunchedProcessId { get; set; }
        public List<string> ActivatedServices { get; set; } = new();
        public string Message { get; set; } = string.Empty;
    }
}
