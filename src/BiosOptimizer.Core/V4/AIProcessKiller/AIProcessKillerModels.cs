#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.Core.V4.Persistent;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public enum ComponentKind
    {
        Process = 0,
        Service = 1
    }

    public enum ProtectionCategory
    {
        WindowsSystem = 0,
        MicrosoftSystem = 1,
        AudioVoice = 2,
        HardwareDriver = 3,
        GpuInfrastructure = 4,
        OemDeviceManagement = 5,
        SecurityInfrastructure = 6,
        CriticalInfrastructure = 7,
        SelfHost = 8,
        ActiveApplication = 9,
        PluginOrExtension = 10,
        LicensingService = 11,
        ParentChildDependency = 12,
        SharedDependency = 13,
        ActiveServiceClient = 14,
        UnknownOrUncertain = 15
    }

    public enum ComponentDisposition
    {
        Protected = 0,
        CleanupCandidate = 1,
        Cleaned = 2,
        PreflightBlocked = 3,
        Failed = 4,
        SkippedDrift = 5
    }

    public sealed class AIProcessConfig
    {
        public bool Enabled { get; set; } = true;
        public bool StartMonitoringOnLogin { get; set; } = true;
        public int ScanIntervalMinutes { get; set; } = 1;
        public bool ExecuteCleanupOnScheduledScan { get; set; } = true;
        public DateTime LastModifiedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class DeviceHardwareFacts
    {
        public string SystemManufacturer { get; init; } = string.Empty;
        public string SystemProductName { get; init; } = string.Empty;
        public string CpuVendor { get; init; } = string.Empty;
        public List<string> GpuVendors { get; init; } = new();
        public List<string> GpuNames { get; init; } = new();
        public bool IsLaptop { get; init; }
    }

    public sealed class DiscoveredComponentRecord
    {
        public string ComponentKey { get; init; } = string.Empty;
        public ComponentKind Kind { get; init; }
        public int ProcessId { get; init; }
        public DateTime StartTimeUtc { get; init; }
        public int SessionId { get; init; }
        public int ParentProcessId { get; init; }
        public string ParentProcessName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ServiceName { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public string ProductName { get; init; } = string.Empty;
        public string SignerSubject { get; init; } = string.Empty;
        public bool IsSignatureValid { get; init; }
        public string ExecutablePath { get; init; } = string.Empty;
        public string? IconBase64 { get; init; }
        public string InstallDirectory { get; init; } = string.Empty;
        public string CommandLine { get; init; } = string.Empty;
        public double WorkingSetMb { get; init; }
        public bool HasVisibleWindow { get; init; }
        public string? HostedServiceName { get; init; }
        public uint ServiceType { get; init; }
        public ServiceStartupType StartupType { get; init; }
        public ServiceRunningState RunningState { get; init; }
        public bool IsTriggerStart { get; init; }
        public int HostingProcessId { get; init; }
        public string HostingProcessName { get; init; } = string.Empty;
        public List<string> DependsOnServices { get; init; } = new();
        public List<string> DependentServices { get; init; } = new();
        public List<string> RunningDependentServices { get; init; } = new();
    }

    public sealed class OwnershipAnalysisResult
    {
        public string ComponentKey { get; init; } = string.Empty;
        public string ApplicationId { get; init; } = string.Empty;
        public string ApplicationName { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public bool HasCertainOwnership { get; init; }
        public bool IsUserActive { get; init; }
        public string ActivityEvidence { get; init; } = string.Empty;
    }

    public sealed class DependencyAnalysisResult
    {
        public bool HasDependencyOrUncertainty { get; init; }
        public ProtectionCategory Category { get; init; } = ProtectionCategory.UnknownOrUncertain;
        public string Reason { get; init; } = string.Empty;
        public List<string> RelatedTargets { get; init; } = new();
    }

    public sealed class ProtectedComponentRecord
    {
        public string ComponentKey { get; init; } = string.Empty;
        public ComponentKind Kind { get; init; }
        public string Name { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public int ProcessId { get; init; }
        public string ServiceName { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string? IconBase64 { get; init; }
        public string OwningApplication { get; init; } = string.Empty;
        public ProtectionCategory Category { get; init; }
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class CleanupCandidateRecord
    {
        public string ComponentKey { get; init; } = string.Empty;
        public ComponentKind Kind { get; init; }
        public string Name { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public int ProcessId { get; init; }
        public DateTime StartTimeUtc { get; init; }
        public string ServiceName { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string? IconBase64 { get; init; }
        public string Publisher { get; init; } = string.Empty;
        public string OwningApplication { get; init; } = string.Empty;
        public double WorkingSetMb { get; init; }
        public string Reason { get; init; } = string.Empty;
        public string SafetyNotes { get; init; } = string.Empty;
        public DiscoveredComponentRecord SourceComponent { get; init; } = null!;
    }

    public sealed class PreflightValidationDecision
    {
        public string ComponentKey { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool Allowed { get; init; }
        public string BlockingGate { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class CleanupExecutionOutcome
    {
        public string ComponentKey { get; init; } = string.Empty;
        public ComponentKind Kind { get; init; }
        public string Name { get; init; } = string.Empty;
        public int ProcessId { get; init; }
        public string Action { get; init; } = string.Empty;
        public ComponentDisposition Disposition { get; init; }
        public bool Executed { get; init; }
        public bool Verified { get; init; }
        public string BeforeState { get; init; } = string.Empty;
        public string AfterState { get; init; } = string.Empty;
        public string NativeStatus { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    }

    public sealed class AIProcessOptimizationLogEntry
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string EventType { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Outcome { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    public sealed class ActiveApplicationSessionRecord
    {
        public string SessionId { get; init; } = string.Empty;
        public string AppId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string State { get; init; } = "Active";
        public DateTime StartTimeUtc { get; init; } = DateTime.UtcNow;
        public List<int> ProcessIds { get; init; } = new();
        public List<string> RequiredProcesses { get; init; } = new();
        public List<string> RequiredServices { get; init; } = new();
    }

    public sealed class AIProcessScanPlan
    {
        public string ScanId { get; init; } = Guid.NewGuid().ToString("N");
        public DateTime ScannedAtUtc { get; init; } = DateTime.UtcNow;
        public long DurationMs { get; init; }
        public DeviceHardwareFacts HardwareFacts { get; init; } = new();
        public int TotalScannedCount { get; init; }
        public List<DiscoveredComponentRecord> DiscoveredThirdPartyComponents { get; init; } = new();
        public List<ProtectedComponentRecord> ProtectedComponents { get; init; } = new();
        public List<CleanupCandidateRecord> CleanupCandidates { get; init; } = new();
        public List<ActiveApplicationSessionRecord> ActiveSessions { get; init; } = new();
        public Dictionary<string, OwnershipAnalysisResult> OwnershipByKey { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class AIProcessCycleResult
    {
        public bool Success { get; init; }
        public string RunId { get; init; } = Guid.NewGuid().ToString("N");
        public string TriggeredBy { get; init; } = string.Empty;
        public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime CompletedAtUtc { get; init; } = DateTime.UtcNow;
        public AIProcessScanPlan Plan { get; init; } = new();
        public List<PreflightValidationDecision> PreflightDecisions { get; init; } = new();
        public List<CleanupExecutionOutcome> Outcomes { get; init; } = new();
        public int CleanedCount { get; init; }
        public int VerifiedCount { get; init; }
        public int BlockedCount { get; init; }
        public int FailedCount { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed class AIProcessKillerStatusSnapshot
    {
        public bool Enabled { get; init; }
        public bool MasterAiEnabled { get; init; }
        public bool FeatureEnabled { get; init; }
        public bool StartMonitoringOnLogin { get; init; }
        public int ScanIntervalMinutes { get; init; } = 1;
        public string MonitoringState { get; init; } = "Stopped";
        public bool IsMonitoring { get; init; }
        public bool IsPausedByMaster { get; init; }
        public DateTime? LastScanUtc { get; init; }
        public DateTime? NextScanUtc { get; init; }
        public long LastScanDurationMs { get; init; }
        public string LastMessage { get; init; } = string.Empty;
        public DeviceHardwareFacts HardwareFacts { get; init; } = new();
        public int TotalScannedCount { get; init; }
        public int DiscoveredThirdPartyCount { get; init; }
        public int ProtectedCount { get; init; }
        public int CandidateCount { get; init; }
        public int ActiveAppsCount { get; init; }
        public int ActiveSessionsCount { get; init; }
        public int DiscoveredLaunchSourcesCount { get; init; }
        public int NeutralizedLaunchSourcesCount { get; init; }
        public int RollbackAvailableCount { get; init; }
        public int TotalCleanedCount { get; init; }
        public int LastVerifiedCleanupCount { get; init; }
        public List<ActiveApplicationSessionRecord> ActiveSessions { get; init; } = new();
        public List<DiscoveredComponentRecord> DiscoveredComponents { get; init; } = new();
        public List<ProtectedComponentRecord> ProtectedComponents { get; init; } = new();
        public List<CleanupCandidateRecord> CleanupCandidates { get; init; } = new();
        public List<CleanupExecutionOutcome> LastCleanupResults { get; init; } = new();
        public List<AIProcessOptimizationLogEntry> Logs { get; init; } = new();
    }
}
