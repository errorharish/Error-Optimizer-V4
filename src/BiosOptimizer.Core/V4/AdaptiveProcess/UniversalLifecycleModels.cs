#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Explicit lifecycle state of an application session.
    /// </summary>
    public enum ApplicationSessionState
    {
        Active = 0,
        GracePeriod = 1,
        Ended = 2,
        UserStopped = 3
    }

    /// <summary>
    /// Universal 7-category lifecycle classification for all processes and services.
    /// Non-negotiable rule: Windows and drivers run freely; third-party software runs on demand.
    /// </summary>
    public enum UniversalLifecycleClassification
    {
        /// <summary>
        /// Verified Windows operating system core component (System32, SysWOW64, WinSxS).
        /// </summary>
        WindowsCore = 0,

        /// <summary>
        /// Verified hardware driver or DriverStore component.
        /// </summary>
        DriverEssential = 1,

        /// <summary>
        /// Verified security infrastructure (Windows Defender, Antivirus).
        /// </summary>
        SecurityEssential = 2,

        /// <summary>
        /// Dependent component of an active, user-initiated application session.
        /// </summary>
        ActiveSessionDependency = 3,

        /// <summary>
        /// Peripheral hardware backend retained after GUI exit (DPI, RGB, macros, profiles).
        /// </summary>
        HardwareRetained = 4,

        /// <summary>
        /// Active installer or updater protected during installation transaction.
        /// </summary>
        InstallationProtected = 5,

        /// <summary>
        /// User-approved persistent background component.
        /// </summary>
        UserApprovedPersistent = 6,

        /// <summary>
        /// Third-party background process or service running without active session or user approval.
        /// </summary>
        UnauthorizedBackground = 7,

        /// <summary>
        /// Identity or provenance could not be verified with high confidence. Fail closed: never auto-kill.
        /// </summary>
        UnknownReviewRequired = 8,

        /// <summary>
        /// Explicitly terminated or stopped by user. Latch prevents auto-revival.
        /// </summary>
        UserStopped = 9
    }

    /// <summary>
    /// Explicit confidence level of an identity evaluation.
    /// </summary>
    public enum IdentityConfidenceLevel
    {
        Inconclusive = 0,
        Low = 1,
        Medium = 2,
        High = 3
    }

    /// <summary>
    /// Explicit 12-state process classification model for AI Process Killer.
    /// Strictly protects user-launched applications and their dependencies.
    /// Only THIRD_PARTY_STARTUP and UNOPENED_UNWANTED_APPLICATION are candidates for termination.
    /// All other classifications are strictly protected.
    /// </summary>
    public enum StrictProcessClassification
    {
        UNKNOWN_IDENTITY = 0,               // Inconclusive identity, missing executable path, or unverified binary -> PROTECTED (Fail-Closed)
        DEPENDENCY_UNCERTAIN = 1,           // Ambiguous process tree or unclear service dependency -> PROTECTED (Fail-Closed)
        USER_LAUNCHED_ACTIVE = 2,           // Manually opened by user and currently active/foreground
        USER_LAUNCHED_BACKGROUND = 3,       // Manually opened by user, running in background, tray, or switched away
        USER_LAUNCHED_MINIMIZED = 4,        // Manually opened by user and currently minimized
        REQUIRED_CHILD_PROCESS = 5,         // Helper, renderer, worker, or subprocess of a user-launched application
        REQUIRED_SHARED_SERVICE = 6,        // Windows service or shared host required by an active application
        WINDOWS_SYSTEM = 7,                 // Windows core kernel, subsystem, or session manager
        SECURITY_PROTECTED = 8,             // Antivirus, EDR, Windows Defender, or anti-cheat engine
        DRIVER_PROTECTED = 9,               // Hardware vendor driver component (NVIDIA, Intel, Realtek, AMD)
        THIRD_PARTY_STARTUP = 10,           // Third-party startup entry with NO user launch and NO active application need
        UNOPENED_UNWANTED_APPLICATION = 11  // Third-party application never launched by user in current session
    }

    /// <summary>
    /// Extension helpers for StrictProcessClassification.
    /// </summary>
    public static class StrictProcessClassificationExtensions
    {
        /// <summary>
        /// Only THIRD_PARTY_STARTUP and UNOPENED_UNWANTED_APPLICATION are candidates for termination.
        /// </summary>
        public static bool IsEligibleForTermination(this StrictProcessClassification classification) =>
            classification == StrictProcessClassification.THIRD_PARTY_STARTUP ||
            classification == StrictProcessClassification.UNOPENED_UNWANTED_APPLICATION;

        /// <summary>
        /// All classifications except THIRD_PARTY_STARTUP and UNOPENED_UNWANTED_APPLICATION are strictly protected.
        /// </summary>
        public static bool IsProtected(this StrictProcessClassification classification) =>
            !classification.IsEligibleForTermination();

        /// <summary>
        /// Maps the strict classification to the 6 mandatory UI audit categories.
        /// </summary>
        public static string ToUiAuditCategory(this StrictProcessClassification classification) => classification switch
        {
            StrictProcessClassification.USER_LAUNCHED_ACTIVE => "Protected — User Launched",
            StrictProcessClassification.USER_LAUNCHED_BACKGROUND => "Protected — User Launched",
            StrictProcessClassification.USER_LAUNCHED_MINIMIZED => "Protected — User Launched",
            StrictProcessClassification.REQUIRED_CHILD_PROCESS => "Protected — Required Dependency",
            StrictProcessClassification.REQUIRED_SHARED_SERVICE => "Protected — Required Dependency",
            StrictProcessClassification.WINDOWS_SYSTEM => "Protected — System/Security",
            StrictProcessClassification.SECURITY_PROTECTED => "Protected — System/Security",
            StrictProcessClassification.DRIVER_PROTECTED => "Protected — System/Security",
            StrictProcessClassification.THIRD_PARTY_STARTUP => "Eligible — Startup Background",
            StrictProcessClassification.UNOPENED_UNWANTED_APPLICATION => "Eligible — Unopened Unwanted Application",
            StrictProcessClassification.UNKNOWN_IDENTITY => "Skipped — Identity Uncertain",
            StrictProcessClassification.DEPENDENCY_UNCERTAIN => "Skipped — Identity Uncertain",
            _ => "Skipped — Identity Uncertain"
        };

        /// <summary>
        /// Maps StrictProcessClassification to legacy ProcessProtectionState for backward compatibility.
        /// </summary>
        public static ProcessProtectionState ToProtectionState(this StrictProcessClassification classification) => classification switch
        {
            StrictProcessClassification.USER_LAUNCHED_ACTIVE => ProcessProtectionState.PROTECTED_ACTIVE_APP,
            StrictProcessClassification.USER_LAUNCHED_BACKGROUND => ProcessProtectionState.PROTECTED_USER_APP,
            StrictProcessClassification.USER_LAUNCHED_MINIMIZED => ProcessProtectionState.PROTECTED_USER_APP,
            StrictProcessClassification.REQUIRED_CHILD_PROCESS => ProcessProtectionState.PROTECTED_CHILD_PROCESS,
            StrictProcessClassification.REQUIRED_SHARED_SERVICE => ProcessProtectionState.PROTECTED_SERVICE,
            StrictProcessClassification.WINDOWS_SYSTEM => ProcessProtectionState.PROTECTED_SYSTEM,
            StrictProcessClassification.SECURITY_PROTECTED => ProcessProtectionState.PROTECTED_SECURITY,
            StrictProcessClassification.DRIVER_PROTECTED => ProcessProtectionState.PROTECTED_DRIVER,
            StrictProcessClassification.THIRD_PARTY_STARTUP => ProcessProtectionState.ELIGIBLE_BACKGROUND,
            StrictProcessClassification.UNOPENED_UNWANTED_APPLICATION => ProcessProtectionState.ELIGIBLE_BACKGROUND,
            StrictProcessClassification.UNKNOWN_IDENTITY => ProcessProtectionState.UNKNOWN,
            StrictProcessClassification.DEPENDENCY_UNCERTAIN => ProcessProtectionState.UNKNOWN,
            _ => ProcessProtectionState.UNKNOWN
        };
    }

    /// <summary>
    /// Explicit 13-state protection model for AI Process Killer.
    /// Non-negotiable rule: Only ELIGIBLE_BACKGROUND may proceed to termination workflow.
    /// All other states block termination. UNKNOWN must always be protected by default.
    /// </summary>
    public enum ProcessProtectionState
    {
        UNKNOWN = 0,
        ANALYSING = 1,
        PROTECTED_ACTIVE_APP = 2,
        PROTECTED_USER_APP = 3,
        PROTECTED_CHILD_PROCESS = 4,
        PROTECTED_DEPENDENCY = 5,
        PROTECTED_SERVICE = 6,
        PROTECTED_SYSTEM = 7,
        PROTECTED_SECURITY = 8,
        PROTECTED_DRIVER = 9,
        ELIGIBLE_BACKGROUND = 10,
        TERMINATION_PENDING = 11,
        TERMINATED_VERIFIED = 12,
        TERMINATION_FAILED = 13
    }

    /// <summary>
    /// Extension helpers for ProcessProtectionState.
    /// </summary>
    public static class ProcessProtectionStateExtensions
    {
        public static bool IsProtected(this ProcessProtectionState state) =>
            state != ProcessProtectionState.ELIGIBLE_BACKGROUND &&
            state != ProcessProtectionState.TERMINATED_VERIFIED;
    }

    /// <summary>
    /// Stable process identity record used to prevent PID reuse race conditions
    /// and track application protection attributes.
    /// </summary>
    public class StableProcessIdentity
    {
        public int ProcessId { get; set; }
        public DateTime? StartTimeUtc { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public int SessionId { get; set; }
        public int ParentProcessId { get; set; }
        public string ParentProcessName { get; set; } = string.Empty;
        public DateTime? ParentStartTimeUtc { get; set; }
        public string? CommandLine { get; set; }
        public string? Publisher { get; set; }
        public bool IsDigitalSignatureValid { get; set; }
        public ProcessProtectionState ProtectionState { get; set; } = ProcessProtectionState.UNKNOWN;
        public StrictProcessClassification StrictClassification { get; set; } = StrictProcessClassification.UNKNOWN_IDENTITY;
        public string UiAuditCategory => StrictClassification != StrictProcessClassification.UNKNOWN_IDENTITY 
            ? StrictClassification.ToUiAuditCategory() 
            : ProtectionState switch
            {
                ProcessProtectionState.PROTECTED_ACTIVE_APP => "Protected — User Launched",
                ProcessProtectionState.PROTECTED_USER_APP => "Protected — User Launched",
                ProcessProtectionState.PROTECTED_CHILD_PROCESS => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_DEPENDENCY => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_SERVICE => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_SYSTEM => "Protected — System/Security",
                ProcessProtectionState.PROTECTED_SECURITY => "Protected — System/Security",
                ProcessProtectionState.PROTECTED_DRIVER => "Protected — System/Security",
                ProcessProtectionState.ELIGIBLE_BACKGROUND => "Eligible — Unopened Unwanted Application",
                _ => "Skipped — Identity Uncertain"
            };
        public string ProtectionReason { get; set; } = string.Empty;
        public string? OwningApplication { get; set; }
        public string? AssociatedService { get; set; }
        public string? DependencyAnalysis { get; set; }
        public bool HasVisibleWindow { get; set; }
        public bool IsForegroundApp { get; set; }
        public bool IsMinimized { get; set; }
        public bool IsTrayApp { get; set; }
        public List<IntPtr> WindowHandles { get; set; } = new();
        public List<string> WindowTitles { get; set; } = new();
        public DateTime SnapshotTimeUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Result of evaluating a process against the 10-condition Strict Termination Eligibility Engine.
    /// </summary>
    public class ProcessTerminationEligibilityVerdict
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public ProcessProtectionState ProtectionState { get; set; } = ProcessProtectionState.UNKNOWN;
        public StrictProcessClassification StrictClassification { get; set; } = StrictProcessClassification.UNKNOWN_IDENTITY;
        public string UiAuditCategory => StrictClassification != StrictProcessClassification.UNKNOWN_IDENTITY 
            ? StrictClassification.ToUiAuditCategory() 
            : ProtectionState switch
            {
                ProcessProtectionState.PROTECTED_ACTIVE_APP => "Protected — User Launched",
                ProcessProtectionState.PROTECTED_USER_APP => "Protected — User Launched",
                ProcessProtectionState.PROTECTED_CHILD_PROCESS => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_DEPENDENCY => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_SERVICE => "Protected — Required Dependency",
                ProcessProtectionState.PROTECTED_SYSTEM => "Protected — System/Security",
                ProcessProtectionState.PROTECTED_SECURITY => "Protected — System/Security",
                ProcessProtectionState.PROTECTED_DRIVER => "Protected — System/Security",
                ProcessProtectionState.ELIGIBLE_BACKGROUND => "Eligible — Unopened Unwanted Application",
                _ => "Skipped — Identity Uncertain"
            };
        public bool IsEligibleForTermination { get; set; }
        public string FailureReason { get; set; } = string.Empty;
        public string? OwningApplication { get; set; }
        public string? AssociatedService { get; set; }
        public string? DependencyAnalysis { get; set; }
        public List<string> SatisfiedConditions { get; set; } = new();
        public List<string> FailedConditions { get; set; } = new();
        public DateTime EvaluatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Record of a user-initiated application session.
    /// </summary>
    public class ApplicationSessionRecord
    {
        public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
        public string AppId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public DateTime StartTimeUtc { get; set; } = DateTime.UtcNow;
        public DateTime? EndTimeUtc { get; set; }
        public ApplicationSessionState State { get; set; } = ApplicationSessionState.Active;
        public bool UserInitiated { get; set; } = true;
        public HashSet<int> MainPids { get; set; } = new();
        public HashSet<int> DependentPids { get; set; } = new();
        public HashSet<string> RequiredServices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RequiredProcesses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool KeepHardwareProfilesActive { get; set; }
        public int GracePeriodRemainingSeconds { get; set; }
    }

    /// <summary>
    /// Node in the deterministic application dependency graph.
    /// </summary>
    public class ComponentDependencyNode
    {
        public string ComponentName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public AppComponentType Type { get; set; } = AppComponentType.BackgroundProcess;
        public ComponentRole Role { get; set; } = ComponentRole.Unknown;
        public bool IsRequired { get; set; }
        public string? ExecutablePath { get; set; }
        public List<string> DependsOnServices { get; set; } = new();
        public List<string> DependsOnProcesses { get; set; } = new();
    }

    /// <summary>
    /// Snapshot of a discovered running process with verified provenance signals.
    /// </summary>
    public class ProcessDiscoveredEntity
    {
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public DateTime? StartTimeUtc { get; set; }
        public int ParentProcessId { get; set; }
        public string? CommandLine { get; set; }
        public int SessionId { get; set; }
        public UniversalLifecycleClassification Classification { get; set; } = UniversalLifecycleClassification.UnknownReviewRequired;
        public string ClassificationReason { get; set; } = string.Empty;
        public string? OwningAppId { get; set; }
        public string? AssociatedSessionId { get; set; }
        public bool IsDigitalSignatureValid { get; set; }
        public string? Publisher { get; set; }
        public string? Sha256Hash { get; set; }
        public bool IsMasqueradingSuspect { get; set; }
    }

    /// <summary>
    /// Snapshot of a discovered Windows service with configuration and runtime state.
    /// </summary>
    public class ServiceDiscoveredEntity
    {
        public string ServiceName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string? BinaryPath { get; set; }
        public ServiceStartupType StartupType { get; set; } = ServiceStartupType.Unknown;
        public ServiceRunningState RunningState { get; set; } = ServiceRunningState.Unknown;
        public string ServiceAccount { get; set; } = string.Empty;
        public List<string> Dependencies { get; set; } = new();
        public UniversalLifecycleClassification Classification { get; set; } = UniversalLifecycleClassification.UnknownReviewRequired;
        public string ClassificationReason { get; set; } = string.Empty;
        public string? OwningAppId { get; set; }
        public string? AssociatedSessionId { get; set; }
        public bool IsProtected { get; set; }
    }

    /// <summary>
    /// Verification result for a process identity check.
    /// </summary>
    public class ProcessIdentityVerificationResult
    {
        public bool IsVerified { get; set; }
        public bool IsMasqueradingSuspect { get; set; }
        public string CanonicalPath { get; set; } = string.Empty;
        public bool IsDigitalSignatureValid { get; set; }
        public bool IsChainTrusted { get; set; }
        public bool IsReparsePoint { get; set; }
        public bool IsMetadataConsistent { get; set; }
        public IdentityConfidenceLevel ConfidenceLevel { get; set; } = IdentityConfidenceLevel.Inconclusive;
        public string? Publisher { get; set; }
        public string? SubjectName { get; set; }
        public string? Sha256Hash { get; set; }
        public string? ProductName { get; set; }
        public string? CompanyName { get; set; }
        public string? Arguments { get; set; }
        public string FailureReason { get; set; } = string.Empty;
    }

    /// <summary>
    /// Outcome of a post-action execution verification check.
    /// </summary>
    public class ExecutionVerificationResult
    {
        public bool Success { get; set; }
        public string TargetName { get; set; } = string.Empty;
        public int? ProcessId { get; set; }
        public bool StillRunning { get; set; }
        public bool RestartDetected { get; set; }
        public string VerificationMessage { get; set; } = string.Empty;
        public DateTime VerifiedAtUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Structured audit event for every lifecycle action.
    /// </summary>
    public class LifecycleAuditEvent
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string TargetType { get; set; } = "Process"; // Process, Service, Startup, ScheduledTask
        public string TargetName { get; set; } = string.Empty;
        public int? ProcessId { get; set; }
        public string Action { get; set; } = string.Empty; // Terminate, StopService, DemandStartConfigured, NeutralizeAutostart, etc.
        public UniversalLifecycleClassification Classification { get; set; }
        public string Reason { get; set; } = string.Empty;
        public bool Success { get; set; }
        public string? OwningAppId { get; set; }
        public string? AssociatedSessionId { get; set; }
        public string Details { get; set; } = string.Empty;
    }
}
