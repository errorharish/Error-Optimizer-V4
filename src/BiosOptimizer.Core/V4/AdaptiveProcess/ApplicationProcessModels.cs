#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Deterministic workload confidence tiers to eliminate false-positive heuristic terminations.
    /// Actions are strictly bounded by confidence: low confidence or unknown never triggers termination.
    /// </summary>
    public enum WorkloadConfidenceLevel
    {
        Unknown = 0,
        LowConfidence = 1,
        HighConfidence = 2,
        Verified = 3
    }

    /// <summary>
    /// A. Binary Identity Confidence: Verified digital signature, publisher authenticity, driver store provenance.
    /// A valid digital signature does NOT prove application ownership or active workload.
    /// </summary>
    public enum BinaryIdentityConfidence
    {
        Unknown = 0,
        LowConfidence = 1,
        HighConfidence = 2,
        Verified = 3
    }

    /// <summary>
    /// B. Application Ownership Confidence: Verification that process belongs to owning application
    /// (installation path containment, package identity, verified parent-child tree).
    /// A known executable name does NOT prove application ownership.
    /// </summary>
    public enum ApplicationOwnershipConfidence
    {
        Unknown = 0,
        LowConfidence = 1,
        HighConfidence = 2,
        Verified = 3
    }

    /// <summary>
    /// C. Workload Activity Confidence: Evidence-backed runtime workload confirmation
    /// (active audio/video pipe, open network sockets, active CPU/GPU utilization, active compilation/subagents).
    /// An executable path does NOT prove an AI agent or workload is actively executing.
    /// </summary>
    public enum WorkloadActivityConfidence
    {
        Unknown = 0,
        LowConfidence = 1,
        HighConfidence = 2,
        Verified = 3
    }

    /// <summary>
    /// D. Lifecycle Safety Decision: Final operational safety verdict.
    /// When workload activity or ownership cannot be confirmed, preserves the process.
    /// </summary>
    public enum LifecycleSafetyDecision
    {
        PreserveActive = 0,
        ExitNaturally = 1,
        GracefulStopViaApp = 2,
        NoActionEssential = 3,
        InvestigateUnknown = 4,
        NeutralizeOrphan = 5
    }

    /// <summary>
    /// Explicit workload activity flags covering active tasks that must be unconditionally protected.
    /// </summary>
    [Flags]
    public enum WorkloadActivityType
    {
        None = 0,
        AiAgentExecution = 1 << 0,
        TerminalSession = 1 << 1,
        CompilationBuild = 1 << 2,
        FileWatcherIndexing = 1 << 3,
        MediaPlayback = 1 << 4,
        AudioStreaming = 1 << 5,
        GpuInference = 1 << 6,
        VideoRenderingExport = 1 << 7,
        HardwareProfileActive = 1 << 8
    }

    /// <summary>
    /// Types of persistent startup sources.
    /// Cleanly segregated from running process termination actions.
    /// </summary>
    public enum StartupSourceType
    {
        RegistryRun = 0,
        StartupFolder = 1,
        ScheduledTask = 2,
        WindowsService = 3,
        RegistryRunOnce = 4,
        PoliciesRun = 5,
        MsixStartupTask = 6,
        MsixBackgroundTask = 7
    }

    /// <summary>
    /// Discovered persistent startup candidate.
    /// Represents boot/logon launch configuration rather than running process state.
    /// Modification requires explicit user authorization and dependency verification.
    /// </summary>
    public class StartupSourceCandidate
    {
        public StartupSourceType SourceType { get; set; } = StartupSourceType.RegistryRun;
        public string LocationPath { get; set; } = string.Empty;
        public string ValueOrTaskName { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public bool OriginalEnabledState { get; set; } = true;
        public string OriginalConfiguration { get; set; } = string.Empty;
        public string UserScope { get; set; } = "CurrentOrAllUsers";
        public string OwningAppId { get; set; } = string.Empty;
        public string OwnerUserSid { get; set; } = string.Empty;
        public string ApprovedRegistryPath { get; set; } = string.Empty;
        public string PackageFamilyName { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        public bool IsSignatureValid { get; set; }
        public string SignerSubject { get; set; } = string.Empty;
        public string RawOriginalBytesHex { get; set; } = string.Empty;
        public int? RawOriginalDword { get; set; }
        public List<string> Dependencies { get; set; } = new();
        public string RecommendationReason { get; set; } = string.Empty;
        public bool UserAuthorized { get; set; } = false;
    }

    /// <summary>
    /// Six deterministic process classifications required by Error Optimizer V4 Application Process Intelligence (Section 4):
    /// - ESSENTIAL: Unconditionally protected OS kernel, display pipeline, real-time audio, driver infrastructure.
    /// - REQUIRED_WHILE_APPLICATION_ACTIVE: Required only while parent application is actively running.
    /// - REQUIRED_WHILE_FEATURE_ACTIVE: Required only while specific capability (overlay, hardware profile, DRM) is active.
    /// - OPTIONAL_BACKGROUND: Telemetry, promotional messaging, dormant updaters eligible for safe lifecycle deactivation.
    /// - ORPHANED: Lingering child/worker process whose parent application has closed or crashed.
    /// - UNKNOWN: Unclassified third-party process. Under non-negotiable safety invariant, NEVER terminated automatically.
    /// </summary>
    public enum ApplicationProcessClassification
    {
        Essential = 0,
        RequiredWhileApplicationActive = 1,
        RequiredWhileFeatureActive = 2,
        OptionalBackground = 3,
        Orphaned = 4,
        Unknown = 5
    }

    /// <summary>
    /// Supported safe lifecycle reduction actions (Section 5):
    /// Never use arbitrary PID targets. Find the real reason each process exists.
    /// </summary>
    public enum ProcessLifecycleAction
    {
        /// <summary>Process is actively serving user interaction, tab rendering, AI workload, or hardware feature.</summary>
        PreserveActive,

        /// <summary>Process can be prevented from launching at boot via launch source / run key neutralization.</summary>
        PreventStartOnBoot,

        /// <summary>Process is performing a finite operation (download, build, indexing) and should be allowed to exit naturally.</summary>
        ExitNaturally,

        /// <summary>Process can be safely stopped through supported Windows Service Control Manager or WM_CLOSE.</summary>
        GracefulStopViaApp,

        /// <summary>Process launcher can be neutralized to prevent auto-restart loops.</summary>
        NeutralizeLaunchSource,

        /// <summary>Essential Windows / driver process; no reduction action permitted.</summary>
        NoActionEssential,

        /// <summary>Unknown process; preserved safely under non-termination invariant.</summary>
        InvestigateUnknown
    }

    /// <summary>
    /// Granular process role taxonomy across Chrome, Antigravity, and desktop applications.
    /// </summary>
    public enum DetailedProcessRole
    {
        // Chrome & Chromium Roles
        BrowserMain,
        TabRenderer,
        GpuProcess,
        NetworkService,
        AudioService,
        StorageService,
        UtilityService,
        ExtensionHost,
        CrashHandler,
        DedicatedWorker,
        ServiceWorker,

        // Antigravity & IDE Roles
        MainUiHost,
        WebContentsRenderer,
        LanguageServer,
        AiAgentWorker,
        TerminalHost,
        ActiveBuildSession,
        FileWatcher,
        NodeSidecarEngine,
        IndexerWorker,

        // Peripheral Software Roles
        HardwareAgent,
        DeviceControlService,
        ProfileSyncService,
        DpiManager,
        RgbLightingService,

        // Generic & Media Roles
        MediaPlaybackHost,
        GpuInferenceWorker,
        VirtualMachineWorker,
        UpdaterService,
        TelemetryCollector,
        OptionalBackground,
        OrphanedWorker,
        UnclassifiedProcess
    }

    /// <summary>
    /// Detailed node representing a discovered process instance within an application's process tree.
    /// </summary>
    public class ApplicationProcessNode
    {
        public int Pid { get; set; }
        public int ParentPid { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string? ExecutablePath { get; set; }
        public string? CommandLine { get; set; }
        public string ApplicationId { get; set; } = string.Empty;
        public string ApplicationDisplayName { get; set; } = string.Empty;
        public DetailedProcessRole ProcessRole { get; set; } = DetailedProcessRole.UnclassifiedProcess;
        public string ProcessRoleDescription { get; set; } = string.Empty;
        public ApplicationProcessClassification Classification { get; set; } = ApplicationProcessClassification.Unknown;
        public ProcessLifecycleAction RecommendedAction { get; set; } = ProcessLifecycleAction.PreserveActive;
        public string RealReasonForExistence { get; set; } = string.Empty;
        public string ActionReason { get; set; } = string.Empty;

        // Resource Metrics (Section 6)
        public long WorkingSetBytes { get; set; }
        public long PrivateBytes { get; set; }
        public double CpuPercent { get; set; }
        public DateTime? StartTimeUtc { get; set; }
        public TimeSpan Lifetime => StartTimeUtc.HasValue ? DateTime.UtcNow - StartTimeUtc.Value : TimeSpan.Zero;

        // Active Workload & Confidence Indicators
        public WorkloadConfidenceLevel ConfidenceLevel
        {
            get => (WorkloadConfidenceLevel)WorkloadConfidence;
            set => WorkloadConfidence = (WorkloadActivityConfidence)value;
        }

        // Separated Confidence & Lifecycle Decision (Section 3)
        public BinaryIdentityConfidence BinaryIdentityConfidence { get; set; } = BinaryIdentityConfidence.Unknown;
        public ApplicationOwnershipConfidence OwnershipConfidence { get; set; } = ApplicationOwnershipConfidence.Unknown;
        public WorkloadActivityConfidence WorkloadConfidence { get; set; } = WorkloadActivityConfidence.Unknown;
        public LifecycleSafetyDecision SafetyDecision { get; set; } = LifecycleSafetyDecision.PreserveActive;

        public WorkloadActivityType ActiveWorkloadFlags { get; set; } = WorkloadActivityType.None;
        public bool HasActiveWorkload { get; set; }
        public string WorkloadType { get; set; } = string.Empty;
        public bool IsOrphaned { get; set; }

        // Process Ancestry & Provenance (Section 2)
        public bool UnresolvedAncestry { get; set; }
        public bool ProcessHandleVerified { get; set; }
        public string ProcessIdentityHash { get; set; } = string.Empty;
        public string VerifiedProcessPath { get; set; } = string.Empty;
        public DateTime? ProcessCreationTimeUtc { get; set; }
        public DateTime? ParentCreationTimeUtc { get; set; }
        public string DigitalSignatureStatus { get; set; } = "Unknown";

        // Clean separation of persistent startup candidate from live process termination
        public StartupSourceCandidate? AssociatedStartupSource { get; set; }

        public List<ApplicationProcessNode> Children { get; set; } = new();

        public double WorkingSetMb => Math.Round(WorkingSetBytes / (1024.0 * 1024.0), 2);
        public double PrivateBytesMb => Math.Round(PrivateBytes / (1024.0 * 1024.0), 2);
    }

    /// <summary>
    /// Represents the full process tree and resource footprint of a managed application.
    /// </summary>
    public class ApplicationProcessTree
    {
        public string ApplicationId { get; set; } = string.Empty;
        public string ApplicationDisplayName { get; set; } = string.Empty;
        public string Publisher { get; set; } = string.Empty;
        public string? InstallPath { get; set; }
        public bool IsApplicationRunning { get; set; }
        public int RootPid { get; set; }
        public List<ApplicationProcessNode> AllProcesses { get; set; } = new();
        public List<ApplicationProcessNode> RootNodes { get; set; } = new();

        public int TotalPidCount => AllProcesses.Count;
        public long TotalWorkingSetBytes => AllProcesses.Sum(p => p.WorkingSetBytes);
        public long TotalPrivateBytes => AllProcesses.Sum(p => p.PrivateBytes);
        public double TotalCpuPercent => Math.Round(AllProcesses.Sum(p => p.CpuPercent), 2);

        public double TotalWorkingSetMb => Math.Round(TotalWorkingSetBytes / (1024.0 * 1024.0), 2);
        public double TotalPrivateBytesMb => Math.Round(TotalPrivateBytes / (1024.0 * 1024.0), 2);

        // Reduction Potential (Section 5)
        public int ReduciblePidCount => AllProcesses.Count(p =>
            p.RecommendedAction != ProcessLifecycleAction.PreserveActive &&
            p.RecommendedAction != ProcessLifecycleAction.NoActionEssential);

        public long PotentialMemorySavingsBytes => AllProcesses
            .Where(p => p.RecommendedAction != ProcessLifecycleAction.PreserveActive && p.RecommendedAction != ProcessLifecycleAction.NoActionEssential)
            .Sum(p => p.WorkingSetBytes);

        public double PotentialMemorySavingsMb => Math.Round(PotentialMemorySavingsBytes / (1024.0 * 1024.0), 2);
    }

    /// <summary>
    /// System-wide application process intelligence snapshot.
    /// </summary>
    public class ProcessIntelligenceSnapshot
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public int TotalSystemProcesses { get; set; }
        public int TotalDiscoveredAppProcesses { get; set; }
        public List<ApplicationProcessTree> ApplicationTrees { get; set; } = new();
        public List<ApplicationProcessNode> UnassociatedOrphanedProcesses { get; set; } = new();
        public List<ApplicationProcessNode> UnknownProcesses { get; set; } = new();
        public List<StartupSourceCandidate> DiscoveredStartupSources { get; set; } = new();

        // Workload Confidence Breakdown
        public int VerifiedConfidenceCount { get; set; }
        public int HighConfidenceCount { get; set; }
        public int LowConfidenceCount { get; set; }
        public int UnknownConfidenceCount { get; set; }

        // 6-Classification Breakdown
        public int EssentialCount { get; set; }
        public int RequiredWhileAppActiveCount { get; set; }
        public int RequiredWhileFeatureActiveCount { get; set; }
        public int OptionalBackgroundCount { get; set; }
        public int OrphanedCount { get; set; }
        public int UnknownCount { get; set; }

        // Memory Footprint & Savings
        public long TotalAppWorkingSetBytes { get; set; }
        public long TotalAppPrivateBytes { get; set; }
        public long PotentialReclaimableWorkingSetBytes { get; set; }
        public long PotentialReclaimablePrivateBytes { get; set; }

        public double TotalAppWorkingSetMb => Math.Round(TotalAppWorkingSetBytes / (1024.0 * 1024.0), 2);
        public double PotentialReclaimableWorkingSetMb => Math.Round(PotentialReclaimableWorkingSetBytes / (1024.0 * 1024.0), 2);
    }

    /// <summary>
    /// Verification and performance benchmark record for an application (Section 6).
    /// </summary>
    public class ApplicationPerformanceRecord
    {
        public string ApplicationId { get; set; } = string.Empty;
        public string ApplicationDisplayName { get; set; } = string.Empty;
        public int ProcessCountBefore { get; set; }
        public int ProcessCountAfter { get; set; }
        public long PrivateBytesBefore { get; set; }
        public long PrivateBytesAfter { get; set; }
        public long WorkingSetBefore { get; set; }
        public long WorkingSetAfter { get; set; }
        public double CpuUsagePercentBefore { get; set; }
        public double CpuUsagePercentAfter { get; set; }
        public double LaunchTimeMsBefore { get; set; }
        public double LaunchTimeMsAfter { get; set; }
        public bool FunctionalityVerified { get; set; }
        public bool BackgroundTaskCompleted { get; set; }
        public bool RestartTested { get; set; }
        public bool RebootPersistent { get; set; }
        public string VerificationNotes { get; set; } = string.Empty;

        public int PidReduction => ProcessCountBefore - ProcessCountAfter;
        public double WorkingSetReclaimedMb => Math.Round((WorkingSetBefore - WorkingSetAfter) / (1024.0 * 1024.0), 2);
        public double PrivateBytesReclaimedMb => Math.Round((PrivateBytesBefore - PrivateBytesAfter) / (1024.0 * 1024.0), 2);
    }
}
