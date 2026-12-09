#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.V4.Apex
{
    public enum ApexCategory
    {
        CpuScheduling,
        GpuDisplay,
        MemoryCache,
        StorageIo,
        NetworkLatency,
        PowerPolicy,
        BackgroundConvergence,
        InputLatency,
        SystemIntegrity
    }

    public static class ApexEligibilityStates
    {
        public const string Eligible = "ELIGIBLE";
        public const string AlreadyOptimized = "ALREADY_OPTIMIZED";
        public const string Ineligible = "INELIGIBLE";
        public const string Unsupported = "UNSUPPORTED";
        public const string BlockedBySafety = "BLOCKED_BY_SAFETY";
        public const string RequiresAdmin = "REQUIRES_ADMIN";
        public const string RequiresRestart = "REQUIRES_RESTART";
    }

    public class ApexHardwareProfileDto
    {
        public string CpuName { get; set; } = string.Empty;
        public int PhysicalCores { get; set; }
        public int LogicalProcessors { get; set; }
        public bool IsHybridCpu { get; set; }
        public int PCoreCount { get; set; }
        public int ECoreCount { get; set; }
        public bool IsAmdX3D { get; set; }
        public bool IsDualCcdAmd3DVcache { get; set; }

        public string GpuName { get; set; } = string.Empty;
        public double VramGb { get; set; }
        public bool SupportsHags { get; set; }
        public bool IsDiscreteGpu { get; set; }

        public double TotalRamGb { get; set; }
        public double AvailableRamGb { get; set; }
        public double RamLoadPercent { get; set; }
        public string MemoryPressureSeverity { get; set; } = "OptimalBaseline";

        public bool HasNvmeStorage { get; set; }
        public bool SupportsBypassIo { get; set; }
        public string PrimaryDriveType { get; set; } = "SSD";

        public bool IsOnAcPower { get; set; }
        public string ActivePowerPlan { get; set; } = string.Empty;

        public string OsName { get; set; } = string.Empty;
        public string OsBuild { get; set; } = string.Empty;
        public bool IsWindows11 { get; set; }
        public bool IsAdministrator { get; set; }

        public int CurrentProcessCount { get; set; }
        public int CurrentBackgroundProcessCount { get; set; }
        public string ActiveWorkload { get; set; } = "Universal";
    }

    public class ApexCandidateDto
    {
        public string CandidateId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public ApexCategory Category { get; set; }
        public string CategoryName => Category.ToString();
        public string OriginProfile { get; set; } = "Normal";
        public List<string> MergedFromProfiles { get; set; } = new();
        public List<string> SourceIds { get; set; } = new();
        public List<string> SupportedOs { get; set; } = new();
        public List<BiosOptimizer.Core.Models.ConditionDef> Conditions { get; set; } = new();

        public string CanonicalKey { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string ActionType { get; set; } = string.Empty;
        public object? TargetValue { get; set; }
        public string ValueType { get; set; } = string.Empty;
        public string CurrentValue { get; set; } = string.Empty;
        public string TargetValueDisplay { get; set; } = string.Empty;

        public string Risk { get; set; } = "Safe";
        public string Warning { get; set; } = string.Empty;
        public bool RequiresRestart { get; set; }
        public bool RequiresAdmin { get; set; }

        public bool IsSelected { get; set; }
        public bool IsEligible { get; set; }
        public bool IsAlreadyOptimal { get; set; }
        public bool IsProtected { get; set; }
        public string EligibilityStatus { get; set; } = ApexEligibilityStates.Ineligible;
        public string ExclusionExplanation { get; set; } = string.Empty;

        public bool VerificationRequired { get; set; } = true;
        public string VerificationMode { get; set; } = "ReadBack";
        public bool SupportsBackup { get; set; } = true;
        public string RollbackStrategy { get; set; } = "Snapshot";
    }

    public class ApexExecutionOptions
    {
        public string? Profile { get; set; }
        public string WorkloadFocus { get; set; } = "Universal";
        public int MaxPasses { get; set; } = 1;
        public bool CreateRestorePoint { get; set; } = false;
        public bool IsCustomSelection { get; set; }
        public List<string>? SelectedCandidateIds { get; set; }
        public bool FailIfBackupUnavailable { get; set; } = true;
        public bool WindowsUpdateConfirmed { get; set; } = false;
    }

    public class ApexPlanDto
    {
        public string PlanId { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
        public string SelectedProfile { get; set; } = "MaximumPerformance";
        public string WorkloadFocus { get; set; } = "Universal";
        public ApexHardwareProfileDto HardwareProfile { get; set; } = new();

        public List<ApexCandidateDto> Candidates { get; set; } = new();
        public int TotalCandidates => Candidates.Count;
        public int EligibleCount { get; set; }
        public int AlreadyOptimalCount { get; set; }
        public int ProtectedCount { get; set; }
        public int BlockedBySafetyCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int IneligibleCount { get; set; }
        public int RequiresAdminCount { get; set; }
        public int RequiresRestartCount { get; set; }
        public int DeduplicatedCount { get; set; }
        public int BackupSupportedCount { get; set; }

        public Dictionary<string, int> MergedProfileCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> CategoryCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class ApexStepLogDto
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public int Stage { get; set; }
        public string StageName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Level { get; set; } = "Info";
    }

    public class ApexOperationOutcomeDto
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string OriginProfile { get; set; } = string.Empty;
        public string ActionType { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Status { get; set; } = "skipped"; // applied, requires_reboot, already_optimized, protected, blocked, unverified, skipped, unsupported, failed
        public string CanonicalStatus { get; set; } = "SKIPPED"; // VERIFIED, ALREADY_OPTIMIZED, PROTECTED, UNSUPPORTED, UNVERIFIED, SKIPPED, FAILED
        public string Outcome { get; set; } = "Skipped";
        public bool Succeeded { get; set; }
        public bool Verified { get; set; }
        public bool AlreadyOptimized { get; set; }
        public bool RequiresReboot { get; set; }
        public string BeforeValue { get; set; } = string.Empty;
        public string AfterValue { get; set; } = string.Empty;
        public string Verification { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string SkippedReason { get; set; } = string.Empty;
    }

    public class ApexExecutionResultDto
    {
        public string ExecutionId { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime CompletedAtUtc { get; set; } = DateTime.UtcNow;
        public string SelectedProfile { get; set; } = "MaximumPerformance";
        public bool Success { get; set; }
        public string Status { get; set; } = "COMPLETED"; // COMPLETED, PARTIALLY_COMPLETED, PARTIALLY_VERIFIED, ALREADY_OPTIMAL, FAILED, CANCELLED, BACKUP_FAILED
        public string VerificationStatus { get; set; } = string.Empty;
        public string? ErrorMessage { get; set; }

        public int ActionsPlanned { get; set; }
        public int ActionsExecuted { get; set; }
        public int ActionsVerified { get; set; }
        public int ActionsAlreadyOptimal { get; set; }
        public int ActionsUnverified { get; set; }
        public int ActionsSkipped { get; set; }
        public int ActionsProtected { get; set; }
        public int ActionsFailed { get; set; }
        public bool RequiresReboot { get; set; }

        public string? BackupBatchId { get; set; }
        public bool RollbackAvailable { get; set; }
        public string? RestorePointId { get; set; }

        public Dictionary<string, string> ActionResults { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<ApexOperationOutcomeDto> Operations { get; set; } = new();
        public List<ApexStepLogDto> ExecutionLogs { get; set; } = new();
    }

    public class ApexProgressDto
    {
        public int Percent { get; set; }
        public string StageName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string CurrentOperation { get; set; } = string.Empty;
        public int CompletedCount { get; set; }
        public int RemainingCount { get; set; }
        public int TotalCount { get; set; }
        public int SucceededCount { get; set; }
        public int FailedCount { get; set; }
        public int SkippedCount { get; set; }
        public int AlreadyOptimalCount { get; set; }
        public int ProtectedCount { get; set; }
        public int UnverifiedCount { get; set; }
    }

    public class ApexStatusDto
    {
        public bool IsOptimized { get; set; }
        public DateTime? LastOptimizedAtUtc { get; set; }
        public string? LastBatchId { get; set; }
        public string LastOptimizationProfile { get; set; } = "MaximumPerformance";
        public string LastOptimizationFocus { get; set; } = "Universal";
        public int CurrentProcessCount { get; set; }
        public int BackgroundProcessCount { get; set; }
        public double RamUsagePercent { get; set; }
        public bool IsOnAcPower { get; set; }
        public string ActivePowerPlan { get; set; } = string.Empty;
        public string HardwareSummary { get; set; } = string.Empty;
        public int ActiveSafetyRulesEnforced { get; set; } = 35;
        public string EngineVersion { get; set; } = "V4.Apex-Rebuilt";
    }
}
