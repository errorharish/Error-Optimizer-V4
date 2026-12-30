#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations
{
    // =========================================================================
    // SECTION 3: UNIVERSAL OPERATION STATES (MANDATORY 4-TIER CONTRACT)
    // =========================================================================

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum EligibilityState
    {
        ELIGIBLE,
        INELIGIBLE,
        UNSUPPORTED_HARDWARE,
        UNSUPPORTED_OS,
        DRIVER_REQUIREMENT_NOT_MET,
        PERMISSION_REQUIRED,
        DEPENDENCY_NOT_MET,
        CONFLICT_DETECTED,
        PROTECTED_BY_POLICY,
        ALREADY_OPTIMAL,
        ALREADY_OPTIMIZED,
        RECOMMENDATION_ONLY,
        DEFERRED,
        FAILED_VALIDATION,
        REQUIRES_ELEVATION,
        REQUIRES_ADMIN,
        PENDING_REBOOT,
        FAILED,
        OPTIMIZED,
        UNSUPPORTED,
        TEMPORARILY_UNAVAILABLE,
        UNKNOWN,
        READ_ONLY_AUDIT,
        NOT_APPLICABLE
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SelectionState
    {
        SELECTED,
        NOT_SELECTED,
        USER_EXCLUDED
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExecutionState
    {
        NOT_STARTED,
        RUNNING,
        APPLIED,
        FAILED,
        VERIFIED,
        UNVERIFIED,
        ABORTED
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FinalResultState
    {
        NOT_EXECUTED,
        APPLIED_AND_VERIFIED,
        ALREADY_OPTIMIZED,
        FAILED,
        PROTECTED,
        BLOCKED,
        SKIPPED_BY_USER,
        DEFERRED,
        INELIGIBLE,
        UNSUPPORTED,
        REQUIRES_ELEVATION,
        REQUIRES_ADMIN,
        PENDING_REBOOT,
        UNVERIFIED,
        ABORTED,
        READ_ONLY_AUDIT
    }

    // =========================================================================
    // DATA TRANSFER OBJECTS FOR UNIVERSAL OPTIMIZATION
    // =========================================================================

    public class UniversalOptimizationItemDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("risk")]
        public string Risk { get; set; } = "Low"; // Safe, Low, Medium, High, Critical

        [JsonPropertyName("eligibilityState")]
        public EligibilityState EligibilityState { get; set; } = EligibilityState.UNKNOWN;

        [JsonPropertyName("selectionState")]
        public SelectionState SelectionState { get; set; } = SelectionState.NOT_SELECTED;

        [JsonPropertyName("executionState")]
        public ExecutionState ExecutionState { get; set; } = ExecutionState.NOT_STARTED;

        [JsonPropertyName("finalResult")]
        public FinalResultState FinalResult { get; set; } = FinalResultState.NOT_EXECUTED;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;

        [JsonPropertyName("currentValue")]
        public string CurrentValue { get; set; } = string.Empty;

        [JsonPropertyName("targetValue")]
        public string TargetValue { get; set; } = string.Empty;

        [JsonPropertyName("target")]
        public string Target { get; set; } = string.Empty;

        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("valueType")]
        public string ValueType { get; set; } = string.Empty;

        [JsonPropertyName("isApplied")]
        public bool IsApplied { get; set; }

        [JsonPropertyName("requiresAdmin")]
        public bool RequiresAdmin { get; set; }

        [JsonPropertyName("requiresRestart")]
        public bool RequiresRestart { get; set; }

        [JsonPropertyName("isReversible")]
        public bool IsReversible { get; set; } = true;

        [JsonPropertyName("scope")]
        public string Scope { get; set; } = "WINDOWS"; // WINDOWS, UEFI, HARDWARE, APP

        [JsonPropertyName("executionType")]
        public string ExecutionType { get; set; } = "WINDOWS_AUTOMATIC";

        [JsonPropertyName("isInherited")]
        public bool IsInherited { get; set; }

        [JsonPropertyName("title")]
        public string Title => Name;

        [JsonPropertyName("executed")]
        public bool Executed => ExecutionState == ExecutionState.VERIFIED || ExecutionState == ExecutionState.APPLIED || ExecutionState == ExecutionState.FAILED || ExecutionState == ExecutionState.UNVERIFIED;

        [JsonPropertyName("ok")]
        public bool Ok => ExecutionState == ExecutionState.VERIFIED || ExecutionState == ExecutionState.APPLIED || FinalResult == FinalResultState.APPLIED_AND_VERIFIED || FinalResult == FinalResultState.ALREADY_OPTIMIZED;

        [JsonPropertyName("verified")]
        public bool Verified => (ExecutionState == ExecutionState.VERIFIED || FinalResult == FinalResultState.APPLIED_AND_VERIFIED) && FinalResult != FinalResultState.ALREADY_OPTIMIZED;

        [JsonPropertyName("alreadyOptimized")]
        public bool AlreadyOptimized => FinalResult == FinalResultState.ALREADY_OPTIMIZED || EligibilityState == EligibilityState.ALREADY_OPTIMIZED || EligibilityState == EligibilityState.ALREADY_OPTIMAL;

        [JsonPropertyName("canonicalStatus")]
        public string CanonicalStatus =>
            FinalResult == FinalResultState.ALREADY_OPTIMIZED || EligibilityState == EligibilityState.ALREADY_OPTIMIZED || EligibilityState == EligibilityState.ALREADY_OPTIMAL
                ? "ALREADY_OPTIMIZED"
                : (ExecutionState == ExecutionState.VERIFIED && FinalResult == FinalResultState.APPLIED_AND_VERIFIED)
                    ? "VERIFIED"
                    : (ExecutionState == ExecutionState.FAILED || FinalResult == FinalResultState.FAILED)
                        ? "FAILED"
                        : (ExecutionState == ExecutionState.UNVERIFIED || FinalResult == FinalResultState.UNVERIFIED)
                            ? "UNVERIFIED"
                            : (FinalResult == FinalResultState.REQUIRES_ELEVATION || FinalResult == FinalResultState.REQUIRES_ADMIN || EligibilityState == EligibilityState.REQUIRES_ELEVATION || EligibilityState == EligibilityState.REQUIRES_ADMIN)
                                ? "REQUIRES_ADMIN"
                                : (FinalResult == FinalResultState.PENDING_REBOOT || EligibilityState == EligibilityState.PENDING_REBOOT)
                                    ? "PENDING_REBOOT"
                                    : (FinalResult == FinalResultState.UNSUPPORTED || EligibilityState == EligibilityState.UNSUPPORTED || EligibilityState == EligibilityState.UNSUPPORTED_HARDWARE || EligibilityState == EligibilityState.UNSUPPORTED_OS || EligibilityState == EligibilityState.NOT_APPLICABLE || EligibilityState == EligibilityState.DRIVER_REQUIREMENT_NOT_MET)
                                        ? "UNSUPPORTED"
                                        : (FinalResult == FinalResultState.PROTECTED || EligibilityState == EligibilityState.PROTECTED_BY_POLICY)
                                            ? "PROTECTED"
                                            : (FinalResult == FinalResultState.READ_ONLY_AUDIT || EligibilityState == EligibilityState.READ_ONLY_AUDIT)
                                                ? "READ_ONLY_AUDIT"
                                                : (FinalResult == FinalResultState.DEFERRED || EligibilityState == EligibilityState.DEFERRED || EligibilityState == EligibilityState.TEMPORARILY_UNAVAILABLE)
                                                    ? "DEFERRED"
                                                    : FinalResult == FinalResultState.SKIPPED_BY_USER
                                                        ? "SKIPPED"
                                                        : (ExecutionState == ExecutionState.NOT_STARTED && EligibilityState == EligibilityState.ELIGIBLE)
                                                            ? "ELIGIBLE"
                                                            : (FinalResult == FinalResultState.INELIGIBLE || EligibilityState is EligibilityState.INELIGIBLE or EligibilityState.DEPENDENCY_NOT_MET or EligibilityState.CONFLICT_DETECTED or EligibilityState.RECOMMENDATION_ONLY or EligibilityState.FAILED_VALIDATION)
                                                                ? "INELIGIBLE"
                                                                : "NOT_EXECUTED";

        [JsonPropertyName("error")]
        public string? Error => (ExecutionState == ExecutionState.FAILED || FinalResult == FinalResultState.FAILED) ? (string.IsNullOrWhiteSpace(Reason) ? "Execution failed" : Reason) : null;

        [JsonPropertyName("executionMethod")]
        public string ExecutionMethod { get; set; } = string.Empty;

        [JsonPropertyName("nativeErrorCode")]
        public string? NativeErrorCode { get; set; }

        [JsonPropertyName("prerequisiteChecks")]
        public List<string> PrerequisiteChecks { get; set; } = new();

        [JsonPropertyName("verificationTimestamp")]
        public string VerificationTimestamp { get; set; } = DateTime.UtcNow.ToString("o");

        [JsonPropertyName("isActionable")]
        public bool IsActionable => EligibilityState == EligibilityState.ELIGIBLE;

        [JsonPropertyName("subcategory")]
        public string Subcategory { get; set; } = string.Empty;

        [JsonPropertyName("dependencies")]
        public List<string> Dependencies { get; set; } = new();

        [JsonPropertyName("conflicts")]
        public List<string> Conflicts { get; set; } = new();

        [JsonPropertyName("supportedOs")]
        public string SupportedOs { get; set; } = "Windows 10 / 11";

        [JsonPropertyName("cpuRequirements")]
        public string CpuRequirements { get; set; } = "Universal";

        [JsonPropertyName("gpuRequirements")]
        public string GpuRequirements { get; set; } = "Universal";

        [JsonPropertyName("memoryRequirements")]
        public string MemoryRequirements { get; set; } = "Universal";

        [JsonPropertyName("storageRequirements")]
        public string StorageRequirements { get; set; } = "Universal";

        [JsonPropertyName("powerConditions")]
        public string PowerConditions { get; set; } = "Universal";

        [JsonPropertyName("workloadConditions")]
        public string WorkloadConditions { get; set; } = "Universal";

        [JsonPropertyName("scanFreshness")]
        public string ScanFreshness { get; set; } = "LIVE";

        [JsonPropertyName("verifyDetail")]
        public string? VerifyDetail => (ExecutionState == ExecutionState.VERIFIED && FinalResult == FinalResultState.APPLIED_AND_VERIFIED) ? Reason : null;

        [JsonPropertyName("retryable")]
        public bool Retryable =>
            ExecutionState == ExecutionState.FAILED &&
            !string.IsNullOrWhiteSpace(Reason) &&
            !Reason.Contains("Access Denied", StringComparison.OrdinalIgnoreCase) &&
            !Reason.Contains("Administrator", StringComparison.OrdinalIgnoreCase) &&
            !Reason.Contains("privilege", StringComparison.OrdinalIgnoreCase) &&
            !Reason.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
            !Reason.Contains("Unsupported", StringComparison.OrdinalIgnoreCase) &&
            !Reason.Contains("policy", StringComparison.OrdinalIgnoreCase);

        [JsonPropertyName("skippedReason")]
        public string? SkippedReason =>
            (FinalResult != FinalResultState.ALREADY_OPTIMIZED &&
             EligibilityState != EligibilityState.ALREADY_OPTIMIZED &&
             EligibilityState != EligibilityState.ALREADY_OPTIMAL &&
             !(EligibilityState == EligibilityState.ELIGIBLE && ExecutionState == ExecutionState.NOT_STARTED && FinalResult == FinalResultState.NOT_EXECUTED) &&
             (ExecutionState == ExecutionState.NOT_STARTED ||
              FinalResult == FinalResultState.SKIPPED_BY_USER ||
              FinalResult == FinalResultState.INELIGIBLE ||
              FinalResult == FinalResultState.UNSUPPORTED ||
              FinalResult == FinalResultState.PROTECTED ||
              FinalResult == FinalResultState.REQUIRES_ELEVATION ||
              FinalResult == FinalResultState.REQUIRES_ADMIN ||
              FinalResult == FinalResultState.READ_ONLY_AUDIT))
                ? Reason
                : null;
    }

    public class UniversalOptimizationPlanDto
    {
        [JsonPropertyName("scanId")]
        public string ScanId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonPropertyName("catalogVersion")]
        public string CatalogVersion { get; set; } = "4.0.0";

        [JsonPropertyName("startedAt")]
        public string StartedAt { get; set; } = DateTime.UtcNow.ToString("o");

        [JsonPropertyName("completedAt")]
        public string CompletedAt { get; set; } = DateTime.UtcNow.ToString("o");

        [JsonPropertyName("systemFingerprint")]
        public string SystemFingerprint { get; set; } = string.Empty;

        [JsonPropertyName("moduleId")]
        public string ModuleId { get; set; } = string.Empty;

        [JsonPropertyName("moduleTitle")]
        public string ModuleTitle { get; set; } = string.Empty;

        [JsonPropertyName("totalCatalogCount")]
        public int TotalCatalogCount { get; set; }

        [JsonPropertyName("eligibleCount")]
        public int EligibleCount { get; set; }

        [JsonPropertyName("needsOptimizationCount")]
        public int NeedsOptimizationCount => EligibleCount;

        [JsonPropertyName("ineligibleCount")]
        public int IneligibleCount { get; set; }

        [JsonPropertyName("alreadyOptimizedCount")]
        public int AlreadyOptimizedCount { get; set; }

        [JsonPropertyName("optimizedCount")]
        public int OptimizedCount => Items.Concat(ExcludedItems).Count(i => i.IsApplied);

        [JsonPropertyName("deferredCount")]
        public int DeferredCount { get; set; }

        [JsonPropertyName("requiresAdminCount")]
        public int RequiresAdminCount { get; set; }

        [JsonPropertyName("pendingRebootCount")]
        public int PendingRebootCount { get; set; }

        [JsonPropertyName("unsupportedCount")]
        public int UnsupportedCount { get; set; }

        [JsonPropertyName("supportedEligibleCount")]
        public int SupportedEligibleCount => EligibleCount + AlreadyOptimizedCount;

        [JsonPropertyName("selectedCount")]
        public int SelectedCount { get; set; }

        [JsonPropertyName("userExcludedCount")]
        public int UserExcludedCount { get; set; }

        [JsonPropertyName("items")]
        public List<UniversalOptimizationItemDto> Items { get; set; } = new();

        [JsonPropertyName("deferredItems")]
        public List<UniversalOptimizationItemDto> DeferredItems { get; set; } = new();

        [JsonPropertyName("excludedItems")]
        public List<UniversalOptimizationItemDto> ExcludedItems { get; set; } = new();

        [JsonPropertyName("hardwareSummary")]
        public string HardwareSummary { get; set; } = string.Empty;

        [JsonPropertyName("canApply")]
        public bool CanApply => EligibleCount > 0 && SelectedCount > 0;
    }

    public class RollbackInfoDto
    {
        [JsonPropertyName("available")]
        public bool Available { get; set; }

        [JsonPropertyName("restorePoint")]
        public string RestorePoint { get; set; } = string.Empty;

        [JsonPropertyName("transactionId")]
        public string? TransactionId { get; set; }
    }

    public class UniversalExecutionResultDto
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "optimize:result";

        [JsonPropertyName("moduleId")]
        public string ModuleId { get; set; } = string.Empty;

        [JsonPropertyName("moduleTitle")]
        public string ModuleTitle { get; set; } = string.Empty;

        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "SUCCESS"; // SUCCESS, PARTIAL, FAILED, NO_ELIGIBLE_OPERATIONS, ABORTED

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("error")]
        public string? Error { get; set; }

        [JsonPropertyName("totalCatalogCount")]
        public int TotalCatalogCount { get; set; }

        [JsonPropertyName("eligibleCount")]
        public int EligibleCount { get; set; }

        [JsonPropertyName("ineligibleCount")]
        public int IneligibleCount { get; set; }

        [JsonPropertyName("selectedCount")]
        public int SelectedCount { get; set; }

        [JsonPropertyName("excludedCount")]
        public int ExcludedCount { get; set; }

        [JsonPropertyName("attemptedCount")]
        public int AttemptedCount { get; set; }

        [JsonPropertyName("executionAttempts")]
        public int ExecutionAttempts { get; set; }

        [JsonPropertyName("appliedCount")]
        public int AppliedCount { get; set; }

        [JsonPropertyName("newlyAppliedCount")]
        public int NewlyAppliedCount => Math.Max(0, AppliedCount - AlreadyOptimizedCount);

        [JsonPropertyName("alreadyOptimizedCount")]
        public int AlreadyOptimizedCount { get; set; }

        [JsonPropertyName("alreadyOptimalCount")]
        public int AlreadyOptimalCount => AlreadyOptimizedCount;

        [JsonPropertyName("supportedEligibleCount")]
        public int SupportedEligibleCount => EligibleCount + AlreadyOptimizedCount;

        [JsonPropertyName("verifiedCount")]
        public int VerifiedCount { get; set; }

        [JsonPropertyName("requiresRestartCount")]
        public int RequiresRestartCount { get; set; }

        [JsonPropertyName("requiresReboot")]
        public bool RequiresReboot => RequiresRestartCount > 0;

        [JsonPropertyName("protectedCount")]
        public int ProtectedCount { get; set; }

        [JsonPropertyName("blockedCount")]
        public int BlockedCount { get; set; }

        [JsonPropertyName("unsupportedCount")]
        public int UnsupportedCount { get; set; }

        [JsonPropertyName("requiresAdminCount")]
        public int RequiresAdminCount { get; set; }

        [JsonPropertyName("pendingRebootCount")]
        public int PendingRebootCount { get; set; }

        [JsonPropertyName("auditCount")]
        public int AuditCount { get; set; }

        [JsonPropertyName("failedCount")]
        public int FailedCount { get; set; }

        [JsonPropertyName("failedAttemptedCount")]
        public int FailedAttemptedCount => FailedCount;

        [JsonPropertyName("unverifiedCount")]
        public int UnverifiedCount { get; set; }

        [JsonPropertyName("abortedCount")]
        public int AbortedCount { get; set; }

        [JsonPropertyName("abortedBeforeExecutionCount")]
        public int AbortedBeforeExecutionCount { get; set; }

        [JsonPropertyName("notExecutedCount")]
        public int NotExecutedCount { get; set; }

        [JsonPropertyName("skippedCount")]
        public int SkippedCount { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("transactionId")]
        public string? TransactionId { get; set; }

        [JsonPropertyName("rollback")]
        public RollbackInfoDto Rollback => new RollbackInfoDto
        {
            Available = !string.IsNullOrEmpty(TransactionId),
            RestorePoint = TransactionId ?? "Internal State Backup",
            TransactionId = TransactionId
        };

        [JsonPropertyName("operations")]
        public List<UniversalOptimizationItemDto> Operations { get; set; } = new();

        [JsonPropertyName("excludedOperations")]
        public List<UniversalOptimizationItemDto> ExcludedOperations { get; set; } = new();

        [JsonPropertyName("submittedIds")]
        public List<string> SubmittedIds { get; set; } = new();

        [JsonPropertyName("resolvedIds")]
        public List<string> ResolvedIds { get; set; } = new();

        [JsonPropertyName("rejectedIds")]
        public List<string> RejectedIds { get; set; } = new();

        [JsonPropertyName("rejectionReasons")]
        public Dictionary<string, string> RejectionReasons { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("attemptedIds")]
        public List<string> AttemptedIds { get; set; } = new();

        [JsonPropertyName("aggregateState")]
        public string AggregateState { get; set; } = SharedAggregateStates.Completed;

        [JsonPropertyName("operationRecords")]
        public List<CanonicalOperationExecutionRecord> OperationRecords { get; set; } = new();
    }

    // =========================================================================
    // UNIVERSAL ELIGIBILITY ENGINE IMPLEMENTATION
    // =========================================================================

    public interface IUniversalEligibilityEngine
    {
        UniversalOptimizationPlanDto EvaluateTierProfile(string tierId);
        UniversalOptimizationPlanDto EvaluateRegistryIntelligence();
        UniversalOptimizationPlanDto EvaluateInputOptimizer();
        UniversalOptimizationPlanDto EvaluateDebloater(CancellationToken ct = default);
        UniversalOptimizationPlanDto EvaluateOneClick();
        Task<UniversalExecutionResultDto> ExecutePlanAsync(
            string moduleId,
            HashSet<string>? selectedItemIds,
            bool dryRun = false,
            CancellationToken ct = default);
    }

    public class UniversalEligibilityEngine : IUniversalEligibilityEngine
    {
        private readonly IProfileRepository _profileRepo;
        private readonly IEnvironmentDetector _envDetector;
        private readonly IActionRegistry _actionRegistry;
        private readonly IBackupManager _backupManager;
        private readonly IPackageManager _packageManager;
        private readonly TierEngine _tierEngine;
        private readonly ConditionEvaluator _conditionEvaluator;

        private static readonly HashSet<string> NeverTouchServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "WinDefend", "SecurityHealthService", "mpssvc", "wscsvc", "Sense", "WdNisSvc", "MpsSvc",
            "AudioSrv", "AudioEndpointBuilder", "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay",
            "Power", "EventLog", "EventSystem", "BrokerInfrastructure", "SystemEventsBroker",
            "TimeBrokerSvc", "Schedule", "CryptSvc", "Dhcp", "Dnscache", "netprofm", "nsi",
            "Winmgmt", "LSM", "FontCache", "StateRepository", "ProfSvc", "gpsvc",
            "LanmanWorkstation", "LanmanServer", "Themes", "WlanSvc", "WwanSvc", "NlaSvc",
            "Netman"
        };

        private static readonly Dictionary<string, string[]> TierCategoryMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Normal"] = new[] { "Power", "Input", "Memory", "RAM", "Storage", "Ntfs", "Privacy", "Telemetry", "Service", "Visual", "Startup" },
            ["Pro"] = new[] { "Cpu", "CPU", "Memory", "RAM", "Network", "Gaming", "Telemetry", "Power", "Service", "Storage" },
            ["Ultimate"] = new[] { "Cpu", "CPU", "Memory", "RAM", "Gpu", "GPU", "Gaming", "Network", "Storage", "Ntfs", "Power", "Service", "System", "Kernel" },
            ["Debloat"] = new[] { "Privacy", "Telemetry", "Bloatware", "Debloat", "Appx", "Feature" },
            ["BiosSafe"] = new[] { "System", "Bios", "BIOS", "Firmware", "Audit" },
            ["MaximumPerformance"] = new[] { "Cpu", "CPU", "Gpu", "GPU", "Power", "Memory", "RAM", "Gaming", "Storage", "Network", "Workload" },
            ["AaaGaming"] = new[] { "Gpu", "GPU", "Gaming", "Cpu", "CPU", "Input", "Power" },
            ["AfterEffectsTurbo"] = new[] { "Memory", "RAM", "Storage", "Cpu", "CPU", "Power", "Workload" },
            ["EmulatorMax"] = new[] { "System", "Power", "Cpu", "CPU", "Memory", "RAM", "Workload" },
            ["LowEndRescue"] = new[] { "System", "Power", "Memory", "RAM", "Storage" },
            ["RamTest"] = new[] { "Memory", "RAM" },
            ["TopazAI"] = new[] { "Gpu", "GPU", "Cpu", "CPU", "Power", "Workload" },
            ["TotalMax"] = new[] { "Cpu", "CPU", "Gpu", "GPU", "Power", "Memory", "RAM", "Storage", "Network", "Gaming", "Workload" }
        };

        public UniversalEligibilityEngine(
            IProfileRepository profileRepo,
            IEnvironmentDetector envDetector,
            IActionRegistry actionRegistry,
            IBackupManager backupManager,
            IPackageManager packageManager,
            IProcessSnapshot processSnapshot)
        {
            _profileRepo = profileRepo;
            _envDetector = envDetector;
            _actionRegistry = actionRegistry;
            _backupManager = backupManager;
            _packageManager = packageManager;
            _tierEngine = new TierEngine(profileRepo, envDetector, actionRegistry, processSnapshot, backupManager);
            _conditionEvaluator = new ConditionEvaluator();
        }

        // =========================================================================
        // 1. TIER PROFILE EVALUATION (Normal, Pro, Ultimate, Debloat, BiosSafe, etc.)
        // =========================================================================

        private static UniversalOptimizationPlanDto CreateAdaptivePendingPlan(string moduleId, string moduleTitle)
            => new UniversalOptimizationPlanDto
            {
                ModuleId = moduleId,
                ModuleTitle = moduleTitle,
                HardwareSummary = V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage
            };

        public UniversalOptimizationPlanDto EvaluateTierProfile(string tierId)
        {
            string normalizedTier = ProfileRepository.NormalizeProfileId(tierId);

            if (normalizedTier.Equals("Debloat", StringComparison.OrdinalIgnoreCase))
                return EvaluateDebloater();

            if (normalizedTier.Equals("BiosSafe", StringComparison.OrdinalIgnoreCase))
                return EvaluateBiosSafe();

            if (normalizedTier.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase))
                return EvaluateRegistryIntelligence();

            if (normalizedTier.Equals("InputLatency", StringComparison.OrdinalIgnoreCase))
                return EvaluateInputOptimizer();

            if (normalizedTier.Equals("Apex", StringComparison.OrdinalIgnoreCase))
                return EvaluateViaApexOrchestrator("Apex");

            return CreateAdaptivePendingPlan(normalizedTier, $"{normalizedTier} Optimization");
        }

        private UniversalOptimizationPlanDto EvaluateViaApexOrchestrator(string profileName)
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = profileName,
                ModuleTitle = $"{profileName} Optimization"
            };

            try
            {
                var apexPlan = V4.Apex.ApexOptimizationEngine.Instance
                    .PlanAsync(new V4.Apex.ApexExecutionOptions { Profile = profileName })
                    .GetAwaiter()
                    .GetResult();
                plan.HardwareSummary = $"{apexPlan.HardwareProfile.CpuName} | Eligible={apexPlan.EligibleCount}, AlreadyOptimal={apexPlan.AlreadyOptimalCount}";

                foreach (var c in apexPlan.Candidates)
                {
                    EligibilityState st = c.EligibilityStatus switch
                    {
                        V4.Apex.ApexEligibilityStates.AlreadyOptimized => EligibilityState.ALREADY_OPTIMIZED,
                        V4.Apex.ApexEligibilityStates.Eligible => EligibilityState.ELIGIBLE,
                        V4.Apex.ApexEligibilityStates.BlockedBySafety => EligibilityState.PROTECTED_BY_POLICY,
                        V4.Apex.ApexEligibilityStates.RequiresAdmin => EligibilityState.REQUIRES_ADMIN,
                        V4.Apex.ApexEligibilityStates.Unsupported => EligibilityState.UNSUPPORTED,
                        _ => EligibilityState.NOT_APPLICABLE
                    };

                    CategorizePlanItem(plan, new UniversalOptimizationItemDto
                    {
                        Id = c.CandidateId,
                        Name = c.DisplayName,
                        Category = c.Category.ToString(),
                        Description = c.Description,
                        Risk = c.Risk,
                        Action = c.ActionType,
                        Target = c.Target,
                        CurrentValue = c.CurrentValue,
                        TargetValue = c.TargetValue?.ToString() ?? c.TargetValueDisplay,
                        EligibilityState = st,
                        Reason = c.ExclusionExplanation,
                        RequiresAdmin = c.RequiresAdmin,
                        RequiresRestart = c.RequiresRestart,
                        Scope = "WINDOWS",
                        ExecutionType = "WINDOWS_AUTOMATIC"
                    });
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"Adaptive plan failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        private UniversalOptimizationPlanDto EvaluateBiosSafe()
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "BiosSafe",
                ModuleTitle = "BIOS Safe Optimization"
            };

            try
            {
                var cards = BiosSafe.BiosSafeEngine.Instance.GenerateFirmwareGuidanceCardsAsync(forceRescan: true).GetAwaiter().GetResult();
                var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
                plan.HardwareSummary = $"OS Build {devCtx.BuildNumber} | AC={NativePowerMethods.IsOnAcPower()} | Firmware Cards={cards.Count}";

                foreach (var card in cards)
                {
                    if ((card.Category == "WINDOWS_ACTIVE" || card.Category == "NOT_APPLICABLE") &&
                        !string.IsNullOrWhiteSpace(card.UefiSetupPath) && card.UefiSetupPath.Contains('|'))
                    {
                        bool alreadyOptimal = card.CurrentObservedState.StartsWith("0 ", StringComparison.Ordinal);
                        EligibilityState state = card.Category == "NOT_APPLICABLE"
                            ? EligibilityState.NOT_APPLICABLE
                            : alreadyOptimal
                                ? EligibilityState.ALREADY_OPTIMIZED
                                : (card.CanExecuteInWindows ? (devCtx.IsElevated ? EligibilityState.ELIGIBLE : EligibilityState.REQUIRES_ADMIN) : EligibilityState.NOT_APPLICABLE);

                        CategorizePlanItem(plan, new UniversalOptimizationItemDto
                        {
                            Id = card.SettingId,
                            Name = card.Title,
                            Category = "BiosSafe",
                            Description = card.WhyRecommended,
                            Risk = "Safe",
                            Action = "SetPowerSetting",
                            Target = card.UefiSetupPath,
                            CurrentValue = card.CurrentObservedState,
                            TargetValue = card.TargetRecommendedState,
                            EligibilityState = state,
                            Reason = card.WarningNotice ?? card.Evidence,
                            RequiresAdmin = true,
                            Scope = "WINDOWS",
                            ExecutionType = "WINDOWS_AUTOMATIC"
                        });
                    }
                    else
                    {
                        CategorizePlanItem(plan, new UniversalOptimizationItemDto
                        {
                            Id = card.SettingId,
                            Name = card.Title,
                            Category = "BiosSafe",
                            Description = card.WhyRecommended,
                            Risk = "Guidance",
                            Action = "AuditOnly",
                            Target = card.UefiSetupPath,
                            CurrentValue = card.CurrentObservedState,
                            TargetValue = card.TargetRecommendedState,
                            EligibilityState = EligibilityState.READ_ONLY_AUDIT,
                            Reason = card.WarningNotice ?? card.Evidence,
                            RequiresRestart = card.RequiresUefiReboot,
                            Scope = "UEFI",
                            ExecutionType = "READ_ONLY_AUDIT"
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"BIOS Safe inspection failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        public UniversalOptimizationPlanDto EvaluateRegistryIntelligence()
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "RegistryIntelligence",
                ModuleTitle = "Registry Intelligence"
            };

            try
            {
                var regPlan = new RegistryTweakEngine(_backupManager).PlanRegistryTweakAsync().GetAwaiter().GetResult();
                plan.HardwareSummary = regPlan.Message;
                foreach (var t in regPlan.Tweaks)
                {
                    EligibilityState st = t.Applicability?.ToUpperInvariant() switch
                    {
                        "ALREADY_OPTIMAL" => EligibilityState.ALREADY_OPTIMIZED,
                        "APPLIED_PENDING_REBOOT" => EligibilityState.PENDING_REBOOT,
                        "APPLICABLE" => EligibilityState.ELIGIBLE,
                        "UNSUPPORTED" => EligibilityState.UNSUPPORTED,
                        "REQUIRES_ADMIN" => EligibilityState.REQUIRES_ADMIN,
                        "BLOCKED" or "PROTECTED" => EligibilityState.PROTECTED_BY_POLICY,
                        _ => t.Status.Contains("ALREADY", StringComparison.OrdinalIgnoreCase)
                            ? EligibilityState.ALREADY_OPTIMIZED
                            : (t.Status.Contains("UNSUPPORTED", StringComparison.OrdinalIgnoreCase)
                                ? EligibilityState.UNSUPPORTED
                                : (t.Status.Contains("NOT", StringComparison.OrdinalIgnoreCase)
                                    ? EligibilityState.NOT_APPLICABLE
                                    : EligibilityState.ELIGIBLE))
                    };

                    CategorizePlanItem(plan, new UniversalOptimizationItemDto
                    {
                        Id = t.Id,
                        Name = t.Name,
                        Category = t.Category,
                        Description = t.Description,
                        Risk = t.RiskLevel,
                        Action = "SetRegistryValue",
                        Target = $@"{t.RootKey}\{t.SubKey}\{t.ValueName}",
                        CurrentValue = t.CurrentValue,
                        TargetValue = string.IsNullOrWhiteSpace(t.RawTargetValue) ? t.TargetValue : t.RawTargetValue,
                        EligibilityState = st,
                        Reason = string.IsNullOrWhiteSpace(t.ApplicabilityReason) ? t.DiagnosticsDetail : t.ApplicabilityReason,
                        RequiresAdmin = t.RequiresAdmin,
                        RequiresRestart = t.RequiresReboot,
                        Scope = "WINDOWS",
                        ExecutionType = "WINDOWS_AUTOMATIC"
                    });
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"Registry Intelligence scan failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        public UniversalOptimizationPlanDto EvaluateInputOptimizer()
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "InputLatency",
                ModuleTitle = "Input Optimizer"
            };

            try
            {
                var inputPlan = new InputOptimizerEngine().PlanInputOptimizationAsync().GetAwaiter().GetResult();
                plan.HardwareSummary = inputPlan.ProfileDescription;
                foreach (var a in inputPlan.Actions.Concat(inputPlan.ExcludedActions))
                {
                    bool isReqAdmin = string.Equals(a.Status, InputOptimizationState.RequiresAdmin, StringComparison.OrdinalIgnoreCase);
                    bool isPendingReboot = string.Equals(a.Status, InputOptimizationState.PendingReboot, StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(a.Status, InputOptimizationState.AppliedPendingReboot, StringComparison.OrdinalIgnoreCase);
                    EligibilityState st = a.AlreadyOptimized
                        ? EligibilityState.ALREADY_OPTIMIZED
                        : isPendingReboot
                            ? EligibilityState.PENDING_REBOOT
                            : isReqAdmin
                                ? EligibilityState.REQUIRES_ADMIN
                                : (a.Applicable ? EligibilityState.ELIGIBLE : EligibilityState.NOT_APPLICABLE);

                    CategorizePlanItem(plan, new UniversalOptimizationItemDto
                    {
                        Id = a.Id,
                        Name = a.Name,
                        Category = "InputLatency",
                        Description = a.Reason,
                        Risk = string.IsNullOrWhiteSpace(a.Risk) ? "Safe" : a.Risk,
                        Action = "SetRegistryValue",
                        Target = a.TechnicalLocation,
                        CurrentValue = a.CurrentValue,
                        TargetValue = a.TargetValue,
                        EligibilityState = st,
                        Reason = a.Reason,
                        RequiresAdmin = isReqAdmin || (a.TechnicalLocation?.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ?? false),
                        RequiresRestart = a.RequiresReboot,
                        Scope = "WINDOWS",
                        ExecutionType = "WINDOWS_AUTOMATIC"
                    });
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"Input Optimizer scan failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        public UniversalOptimizationPlanDto EvaluateDebloater(CancellationToken ct = default)
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "Debloat",
                ModuleTitle = "Debloater"
            };

            try
            {
                var packages = BiosOptimizer.Core.Implementations.Debloat.DebloatEngine.Instance
                    .DiscoverInstalledPackagesAsync(ct)
                    .GetAwaiter()
                    .GetResult();
                var (_, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: false);
                plan.HardwareSummary = $"OS Build {devCtx.BuildNumber} | Discovered {packages.Count} AppX packages";

                foreach (var pkg in packages)
                {
                    EligibilityState state = pkg.IsProtectedByPolicy
                        ? EligibilityState.PROTECTED_BY_POLICY
                        : (!pkg.IsInstalled && !pkg.IsProvisioned
                            ? EligibilityState.ALREADY_OPTIMIZED
                            : (pkg.RequiresAdminForProvisioned && !devCtx.IsElevated
                                ? EligibilityState.REQUIRES_ADMIN
                                : (pkg.IsEligible ? EligibilityState.ELIGIBLE : EligibilityState.NOT_APPLICABLE)));

                    CategorizePlanItem(plan, new UniversalOptimizationItemDto
                    {
                        Id = $"debloat.appx.{pkg.PackageName.ToLowerInvariant()}",
                        Name = string.IsNullOrWhiteSpace(pkg.DisplayName) ? pkg.PackageName : pkg.DisplayName,
                        Category = "Debloat",
                        Description = $"{pkg.Publisher} ({pkg.Version})",
                        Risk = "Safe",
                        Action = "RemoveAppxPackage",
                        Target = string.IsNullOrWhiteSpace(pkg.FullPackageName) ? pkg.PackageName : pkg.FullPackageName,
                        CurrentValue = pkg.IsInstalled ? "Installed" : "Not Installed",
                        TargetValue = "Removed",
                        EligibilityState = state,
                        Reason = string.IsNullOrWhiteSpace(pkg.ProtectionReason) ? pkg.EligibilityStatus : pkg.ProtectionReason,
                        RequiresAdmin = pkg.RequiresAdminForProvisioned,
                        Scope = "WINDOWS",
                        ExecutionType = "WINDOWS_AUTOMATIC"
                    });
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"Debloater scan failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        public UniversalOptimizationPlanDto EvaluateOneClick()
        {
            var plan = new UniversalOptimizationPlanDto
            {
                ModuleId = "1-Click",
                ModuleTitle = "1-Click Optimization"
            };

            try
            {
                var oneClickEngine = new OneClickOptimizationEngine();
                var discovered = oneClickEngine.DiscoverPlanAsync().GetAwaiter().GetResult();

                foreach (var act in discovered.Actions)
                {
                    EligibilityState state = act.Status switch
                    {
                        OneClickActionStatus.AlreadyCompleted => EligibilityState.ALREADY_OPTIMIZED,
                        OneClickActionStatus.NotApplicable => EligibilityState.NOT_APPLICABLE,
                        _ => EligibilityState.ELIGIBLE
                    };

                    if (state == EligibilityState.ELIGIBLE && act.RequiresAdmin && !V4.Architecture.WindowsEligibilityDeviceAdapter.Default.IsElevated())
                    {
                        state = EligibilityState.REQUIRES_ADMIN;
                    }

                    var item = new UniversalOptimizationItemDto
                    {
                        Id = act.Id,
                        Name = act.Title,
                        Category = act.CategoryName,
                        Description = act.SafetySummary,
                        Risk = string.IsNullOrWhiteSpace(act.RiskLevel) ? "Safe" : act.RiskLevel,
                        CurrentValue = act.CurrentStateText,
                        TargetValue = act.TargetStateText,
                        EligibilityState = state,
                        Reason = state switch
                        {
                            EligibilityState.ALREADY_OPTIMIZED => string.IsNullOrWhiteSpace(act.CurrentStateText) ? "Already in optimal state" : act.CurrentStateText,
                            EligibilityState.NOT_APPLICABLE => string.IsNullOrWhiteSpace(act.StatusBadgeText) ? "Not applicable on this machine" : act.StatusBadgeText,
                            EligibilityState.REQUIRES_ADMIN => "Administrator privileges required for this operation",
                            _ => string.IsNullOrWhiteSpace(act.Description) ? "Verified eligible on this device" : act.Description
                        },
                        RequiresAdmin = act.RequiresAdmin,
                        RequiresRestart = act.RequiresRestart,
                        Scope = "WINDOWS",
                        ExecutionType = "WINDOWS_AUTOMATIC"
                    };
                    CategorizePlanItem(plan, item);
                }
            }
            catch (Exception ex)
            {
                plan.HardwareSummary = $"One-Click discovery failed: {ex.Message}";
            }

            FinalizePlanCounts(plan);
            return plan;
        }

        // =========================================================================
        // 6. UNIVERSAL EXECUTION & READBACK ENGINE
        // =========================================================================

        public async Task<UniversalExecutionResultDto> ExecutePlanAsync(
            string moduleId,
            HashSet<string>? selectedItemIds,
            bool dryRun = false,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            string normalizedModule = ProfileRepository.NormalizeProfileId(moduleId);

            var res = new UniversalExecutionResultDto
            {
                ModuleId = normalizedModule,
                ModuleTitle = $"{normalizedModule} Optimization"
            };

            // Phase A (Phase 6): Mandatory Fresh Pre-Execution Scan (never authorize execution from stale scan cache)
            if (!dryRun)
            {
                AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: true);
            }
            UniversalOptimizationPlanDto freshPlan;
            if (normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase))
                freshPlan = EvaluateRegistryIntelligence();
            else if (normalizedModule.Equals("InputLatency", StringComparison.OrdinalIgnoreCase))
                freshPlan = EvaluateInputOptimizer();
            else if (normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase))
                freshPlan = EvaluateDebloater(ct);
            else if (normalizedModule.Equals("1-Click", StringComparison.OrdinalIgnoreCase))
                freshPlan = EvaluateOneClick();
            else
                freshPlan = EvaluateTierProfile(normalizedModule);

            res.TotalCatalogCount = freshPlan.TotalCatalogCount;
            res.EligibleCount = freshPlan.EligibleCount;
            res.IneligibleCount = 0; // Track only ineligibles within the executed request scope (matches AlreadyOptimizedCount)
            res.AlreadyOptimizedCount = 0; // will count requested items that are already optimal

            if (selectedItemIds != null)
            {
                res.SubmittedIds.AddRange(selectedItemIds);
            }

            bool hasExplicitSelection = selectedItemIds != null && selectedItemIds.Count > 0;
            var selectedSet = hasExplicitSelection
                ? new HashSet<string>(selectedItemIds!, StringComparer.OrdinalIgnoreCase)
                : null;

            var allPlanItems = freshPlan.Items.Concat(freshPlan.ExcludedItems).ToList();

            // Multi-Index Resolution Maps for robust identifier matching
            var idMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            var nameMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            var targetMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);
            var canonicalTargetMap = new Dictionary<string, UniversalOptimizationItemDto>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in allPlanItems)
            {
                if (!string.IsNullOrEmpty(p.Id)) idMap[p.Id] = p;
                if (!string.IsNullOrEmpty(p.Name)) nameMap[p.Name] = p;
                if (!string.IsNullOrEmpty(p.Target)) targetMap[p.Target] = p;
                string canTgt = GlobalOptimizationRegistry.NormalizeTarget(!string.IsNullOrEmpty(p.Action) ? p.Action : "SetRegistryValue", !string.IsNullOrEmpty(p.Target) ? p.Target : p.Id);
                if (!string.IsNullOrEmpty(canTgt)) canonicalTargetMap[canTgt] = p;
            }

            UniversalOptimizationItemDto? ResolveItem(string queryId)
            {
                if (string.IsNullOrWhiteSpace(queryId)) return null;
                if (idMap.TryGetValue(queryId, out var it)) return it;
                if (nameMap.TryGetValue(queryId, out it)) return it;
                if (targetMap.TryGetValue(queryId, out it)) return it;
                string canTgt = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", queryId);
                if (canonicalTargetMap.TryGetValue(canTgt, out it)) return it;

                var targetMatch = allPlanItems.FirstOrDefault(p =>
                    p.Target.Equals(queryId, StringComparison.OrdinalIgnoreCase) ||
                    p.Target.Contains(queryId, StringComparison.OrdinalIgnoreCase) ||
                    queryId.Contains(p.Target, StringComparison.OrdinalIgnoreCase));
                if (targetMatch != null) return targetMatch;

                var canonicalInputId = InputOptimizerEngine.ResolveCanonicalFromFrontendAlias(queryId);
                if (!string.IsNullOrEmpty(canonicalInputId))
                {
                    if (idMap.TryGetValue(canonicalInputId, out it)) return it;
                    if (targetMap.TryGetValue(canonicalInputId, out it)) return it;
                }

                var suffixMatch = allPlanItems.FirstOrDefault(p =>
                    p.Id.EndsWith("." + queryId, StringComparison.OrdinalIgnoreCase) ||
                    queryId.EndsWith("." + p.Id, StringComparison.OrdinalIgnoreCase));
                if (suffixMatch != null) return suffixMatch;

                return null;
            }

            var resolvedRequestedItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selectedItemIds != null)
            {
                foreach (var qId in selectedItemIds)
                {
                    var resolved = ResolveItem(qId);
                    if (resolved != null)
                    {
                        resolvedRequestedItemIds.Add(resolved.Id);
                        res.ResolvedIds.Add(resolved.Id);
                    }
                    else
                    {
                        res.RejectedIds.Add(qId);
                        res.RejectionReasons[qId] = $"Identifier '{qId}' not present in authoritative catalog for {normalizedModule}";
                    }
                }
            }

            // Separate eligible vs ineligible vs already optimal for the requested scope
            var itemsToExecute = new List<UniversalOptimizationItemDto>();

            foreach (var item in allPlanItems)
            {
                bool isRequested = selectedSet == null ||
                                   resolvedRequestedItemIds.Contains(item.Id) ||
                                   selectedSet.Contains(item.Id) ||
                                   selectedSet.Contains(item.Name);

                if (item.EligibilityState == EligibilityState.ELIGIBLE)
                {
                    if (isRequested)
                    {
                        res.ResolvedIds.Add(item.Id);
                        item.SelectionState = SelectionState.SELECTED;
                        itemsToExecute.Add(item);
                    }
                    else
                    {
                        item.SelectionState = SelectionState.USER_EXCLUDED;
                        item.FinalResult = FinalResultState.SKIPPED_BY_USER;
                        if (string.IsNullOrWhiteSpace(item.Reason))
                            item.Reason = "Excluded by user selection";
                        res.ExcludedOperations.Add(item);
                        res.ExcludedCount++;
                    }
                }
                else if (isRequested && selectedSet != null)
                {
                    // Item was explicitly requested but is NOT eligible
                    res.RejectedIds.Add(item.Id);
                    string reason = !string.IsNullOrWhiteSpace(item.Reason) ? item.Reason : "Item is not eligible for execution on this configuration";
                    res.RejectionReasons[item.Id] = reason;

                    if (item.EligibilityState == EligibilityState.ALREADY_OPTIMIZED || item.EligibilityState == EligibilityState.ALREADY_OPTIMAL)
                    {
                        res.AlreadyOptimizedCount++;
                    }
                    else if (item.EligibilityState == EligibilityState.PROTECTED_BY_POLICY)
                    {
                        res.ProtectedCount++;
                    }
                    else if (item.EligibilityState == EligibilityState.REQUIRES_ADMIN || item.EligibilityState == EligibilityState.REQUIRES_ELEVATION)
                    {
                        res.RequiresAdminCount++;
                    }
                    else if (item.EligibilityState == EligibilityState.PENDING_REBOOT)
                    {
                        res.PendingRebootCount++;
                    }
                    else if (item.EligibilityState == EligibilityState.UNSUPPORTED || item.EligibilityState == EligibilityState.NOT_APPLICABLE || item.EligibilityState == EligibilityState.UNSUPPORTED_HARDWARE || item.EligibilityState == EligibilityState.UNSUPPORTED_OS)
                    {
                        res.UnsupportedCount++;
                    }
                    else if (item.EligibilityState == EligibilityState.READ_ONLY_AUDIT)
                    {
                        res.AuditCount++;
                    }
                    // Non-eligible items are NEVER added to res.Operations
                }
            }

            res.AttemptedIds = itemsToExecute.Select(i => i.Id).ToList();
            res.SelectedCount = itemsToExecute.Count;

            // Check if 0 eligible operations need execution
            if (itemsToExecute.Count == 0)
            {
                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;

                bool hasAudits = res.AuditCount > 0;
                if (hasAudits && res.AlreadyOptimizedCount == 0 && res.ProtectedCount == 0)
                {
                    res.Success = true;
                    res.Status = "NO_ACTIONABLE_OPTIMIZATIONS";
                    res.Message = "NO ACTIONABLE OPTIMIZATIONS • Read-only diagnostic audits performed without firmware mutations";
                    res.Error = null;
                    return res;
                }

                if (res.AlreadyOptimizedCount > 0 && res.RequiresAdminCount == 0 && res.PendingRebootCount == 0)
                {
                    res.Success = true;
                    res.Status = "ALREADY_OPTIMAL";
                    res.VerifiedCount = 0;
                    res.SelectedCount = 0;
                    res.AttemptedCount = 0;
                    res.ExcludedCount = 0;
                    res.Message = res.ProtectedCount > 0
                        ? $"All {res.AlreadyOptimizedCount} actionable operations are already in their desired optimal state ({res.ProtectedCount} protected by system security policy)."
                        : $"All {res.AlreadyOptimizedCount} operations are already in their desired optimal state.";
                    res.Error = null;
                    return res;
                }

                res.Success = false;
                res.Status = "NO_ELIGIBLE_OPERATIONS";
                res.Message = "NO ELIGIBLE OPTIMIZATIONS";
                res.Error = res.RejectionReasons.Count > 0
                    ? string.Join("; ", res.RejectionReasons.Values.Take(2))
                    : (freshPlan.EligibleCount == 0
                        ? "No eligible optimizations found for this machine configuration."
                        : "No eligible optimizations were selected for execution.");
                return res;
            }

            // Phase A.5: Authoritative Backend Execution Gating & Duplicate Prevention
            var validatedItems = new List<UniversalOptimizationItemDto>();
            foreach (var item in itemsToExecute)
            {
                string actionType = !string.IsNullOrEmpty(item.Action)
                    ? item.Action
                    : (normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase) ? "RemoveAppxPackage" : (item.Scope == "UEFI" ? "BiosSafe" : "SetRegistryValue"));
                string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                string canTarget = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTarget);

                // 1. Defender / Security policy protection gate
                var (isBlockedByDefender, defenderReason) = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
                if (isBlockedByDefender)
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = defenderReason;
                    res.ProtectedCount++;
                    continue;
                }

                // 2. Global System Setting Registry validation gate
                if (!GlobalSystemSettingRegistry.Instance.ValidateExecution(normalizedModule, canTarget, item.TargetValue, out string regRejection))
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = regRejection;
                    res.IneligibleCount++;
                    continue;
                }

                // 3. Global Applied State Manager duplicate / conflict gate
                if (!GlobalAppliedStateManager.Instance.CanExecute(normalizedModule, canTarget, item.TargetValue, out string rej))
                {
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = rej;
                    if (rej.Contains("already optimal", StringComparison.OrdinalIgnoreCase))
                    {
                        GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                            canTarget,
                            item.Id,
                            normalizedModule,
                            normalizedModule,
                            item.CurrentValue,
                            item.TargetValue,
                            actionType);
                        res.AlreadyOptimizedCount++;
                    }
                    else if (rej.Contains("protected", StringComparison.OrdinalIgnoreCase))
                    {
                        res.ProtectedCount++;
                    }
                    else
                    {
                        res.IneligibleCount++;
                    }
                    continue;
                }

                // 4. Live current-value + handler revalidation gate immediately before applying: never execute already-optimal, pending-reboot, or protected targets!
                ProfileDef? liveProfile = null;
                if (!normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        liveProfile = _profileRepo.LoadResolvedProfile(normalizedModule);
                    }
                    catch (FileNotFoundException)
                    {
                        // Synthetic/aggregated module IDs do not map directly to a single profile JSON on disk.
                    }
                }
                if (liveProfile?.Entries.FirstOrDefault(e => e.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)) is { } liveEntry)
                {
                    var liveHandler = _actionRegistry.GetHandler(liveEntry.Action);
                    if (liveHandler != null)
                    {
                        var liveEnv = _envDetector.Detect();
                        TargetState liveAvail;
                        try
                        {
                            liveAvail = liveHandler.CheckAvailability(liveEntry, liveEnv);
                        }
                        catch (UnauthorizedAccessException uaCheck)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Access denied revalidating '{liveEntry.Target}': {uaCheck.Message}";
                            if (UniversalDeviceEligibilityProbe.Current.IsElevated()) res.ProtectedCount++; else res.RequiresAdminCount++;
                            continue;
                        }
                        catch (System.Security.SecurityException secCheck)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Security policy blocked revalidation for '{liveEntry.Target}': {secCheck.Message}";
                            res.ProtectedCount++;
                            continue;
                        }
                        catch (Exception revalEx) when (revalEx is not OutOfMemoryException and not StackOverflowException)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Pre-execution revalidation failed for '{liveEntry.Target}': {revalEx.Message}";
                            res.IneligibleCount++;
                            continue;
                        }
                        if (liveAvail == TargetState.PendingReboot)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Operation '{item.Name}' is already pending removal / restart in Windows.";
                            res.PendingRebootCount++;
                            continue;
                        }
                        if (liveAvail == TargetState.Protected)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = liveEntry.Target.Contains(@"Dsh\AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase) &&
                                                            BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected()
                                ? "Blocked by active Windows kernel driver UCPD.sys (UCPDWIDGETS) protecting HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\\AllowNewsAndInterests."
                                : $"Operation '{item.Name}' is protected by Windows policy or dependencies.";
                            res.ProtectedCount++;
                            continue;
                        }
                        if (liveAvail == TargetState.NotAvailable ||
                            liveAvail == TargetState.NotApplicable ||
                            liveAvail == TargetState.Unsupported)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = liveAvail == TargetState.NotAvailable
                                ? $"Target '{liveEntry.Target}' is not available on this system."
                                : $"Target '{liveEntry.Target}' is unsupported or not applicable to this device.";
                            res.UnsupportedCount++;
                            continue;
                        }
                        if (liveAvail == TargetState.RequiresAdmin)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Administrator privileges required to modify '{liveEntry.Target}'.";
                            res.RequiresAdminCount++;
                            continue;
                        }
                        if (liveAvail != TargetState.Ready)
                        {
                            res.RejectedIds.Add(item.Id);
                            res.RejectionReasons[item.Id] = $"Target '{liveEntry.Target}' is not eligible in current state ({liveAvail}).";
                            res.IneligibleCount++;
                            continue;
                        }
                        try
                        {
                            string liveDisp = liveHandler.GetCurrentValueDisplay(liveEntry);
                            if (!string.IsNullOrEmpty(liveDisp))
                                item.CurrentValue = liveDisp;
                            if (liveEntry.Action.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase) &&
                                item.TargetValue.Length == 0 && liveDisp != null && liveDisp.Length == 0)
                            {
                                GlobalAppliedStateManager.Instance.RecordObservedOptimal(canTarget, item.Id, normalizedModule, normalizedModule, "(Empty Default)", item.TargetValue, actionType);
                                res.RejectedIds.Add(item.Id);
                                res.RejectionReasons[item.Id] = $"Item '{item.Name}' is already in its optimal state.";
                                res.AlreadyOptimizedCount++;
                                continue;
                            }
                        }
                        catch { }
                    }
                }

                var globalStatus = GlobalAppliedStateManager.Instance.EvaluateTargetState(canTarget, item.TargetValue, out var liveObserved, item.CurrentValue);
                if (!string.IsNullOrWhiteSpace(liveObserved))
                {
                    item.CurrentValue = liveObserved;
                }

                if (globalStatus == GlobalAppliedStatus.ALREADY_APPLIED ||
                    globalStatus == GlobalAppliedStatus.ALREADY_OPTIMAL ||
                    globalStatus == GlobalAppliedStatus.ACTIVE_PROFILE ||
                    IsAlreadyOptimal(item.CurrentValue, item.TargetValue) ||
                    IsServiceDisabledSatisfyingManual(actionType, item.CurrentValue, item.TargetValue))
                {
                    GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                        canTarget,
                        item.Id,
                        normalizedModule,
                        normalizedModule,
                        item.CurrentValue,
                        item.TargetValue,
                        actionType);
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = $"Item '{item.Name}' is already in its optimal state (Current: '{item.CurrentValue}').";
                    res.AlreadyOptimizedCount++;
                    continue;
                }

                // Lock concurrency guard: acquire per-target execution lock so concurrent engines cannot mutate same target
                var conflictLease = dryRun
                    ? null
                    : TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(5));
                if (!dryRun && conflictLease == null)
                {
                    string lockMsg = $"Concurrent execution is currently mutating target '{canTarget}'. Simultaneous mutation rejected.";
                    res.RejectedIds.Add(item.Id);
                    res.RejectionReasons[item.Id] = lockMsg;
                    res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        lockMsg,
                        item.CurrentValue,
                        "ConcurrencyLock",
                        item.CurrentValue,
                        false,
                        lockMsg,
                        string.Empty,
                        lockMsg,
                        "REJECTED",
                        0));
                    res.IneligibleCount++;
                    continue;
                }
                conflictLease?.Dispose();

                validatedItems.Add(item);
            }
            // Strict Per-Item Preflight Gate: partition candidates so qualified items proceed
            // while any missing-handler, ownership, safety, elevation, or unverifiable item is excluded cleanly.
            bool execElevated = UniversalDeviceEligibilityProbe.Current.IsElevated();
            string engineCategoryKey = normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase)
                ? "Debloat"
                : normalizedModule;
            var preflightCandidates = validatedItems.Select(item =>
            {
                string actionType = !string.IsNullOrEmpty(item.Action)
                    ? item.Action
                    : (normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase) ? "RemoveAppxPackage" : (item.Scope == "UEFI" ? "SetPowerSetting" : "SetRegistryValue"));
                bool hasKnownEngine = normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase) ||
                                      normalizedModule.Equals("BiosSafe", StringComparison.OrdinalIgnoreCase) ||
                                      normalizedModule.Equals("InputLatency", StringComparison.OrdinalIgnoreCase);
                bool hasHandler = hasKnownEngine ||
                                  _actionRegistry?.GetHandler(actionType) != null ||
                                  OptimizationCatalog.Instance.GetById(item.Id)?.Execute != null;
                bool isAuditOnly = string.Equals(item.ExecutionType, "READ_ONLY_AUDIT", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(actionType, "AuditOnly", StringComparison.OrdinalIgnoreCase);
                bool supportsVerify = !isAuditOnly &&
                                      (hasKnownEngine ||
                                       _actionRegistry?.GetHandler(actionType) != null ||
                                       OptimizationCatalog.Instance.GetById(item.Id)?.Verify != null);
                bool supportsBackup = !isAuditOnly &&
                                      (dryRun ||
                                       hasKnownEngine ||
                                       normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase) ||
                                       V4.Backup.OptimizationBackupCapabilityResolver.Instance.ResolveOperation(
                                           item.Id, actionType, item.Target, item.Category, null, normalizedModule, item.Name).SupportsBackup);
                return new PreflightCandidateRequest
                {
                    CandidateId = item.Id,
                    DisplayName = item.Name,
                    ActionType = actionType,
                    RawTarget = string.IsNullOrWhiteSpace(item.Target) ? item.Id : item.Target,
                    ProposedValue = item.TargetValue ?? string.Empty,
                    IsSelected = true,
                    IsApplicable = !isAuditOnly,
                    IsAlreadyOptimal = false,
                    RequiresAdmin = item.RequiresAdmin,
                    DependenciesMet = true,
                    HasExecutionHandler = hasHandler,
                    SupportsBackup = supportsBackup,
                    SupportsReadback = supportsVerify,
                    IneligibleReason = isAuditOnly ? "Read-only diagnostic item cannot be mutated." : null
                };
            }).ToList();

            var (qualifiedIds, blockedDetails) = EnginePreflightValidator.PartitionQualified(
                engineCategoryKey,
                preflightCandidates,
                execElevated,
                enforceOwnership: !normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase));

            foreach (var bd in blockedDetails)
            {
                res.RejectedIds.Add(bd.CandidateId);
                res.RejectionReasons[bd.CandidateId] = bd.Reason;
                if (string.Equals(bd.Gate, "Elevation", StringComparison.OrdinalIgnoreCase))
                    res.RequiresAdminCount++;
                else if (string.Equals(bd.Gate, "SafetyKernel", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(bd.Gate, "Ownership", StringComparison.OrdinalIgnoreCase))
                    res.ProtectedCount++;
                else if (string.Equals(bd.Gate, "ExecutionHandler", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(bd.Gate, "BackupAndReadback", StringComparison.OrdinalIgnoreCase))
                    res.UnsupportedCount++;
                else
                    res.IneligibleCount++;
            }

            itemsToExecute = validatedItems.Where(v => qualifiedIds.Contains(v.Id)).ToList();
            res.AttemptedIds = itemsToExecute.Select(i => i.Id).ToList();
            res.SelectedCount = itemsToExecute.Count;

            if (itemsToExecute.Count == 0 && blockedDetails.Count > 0 && res.AlreadyOptimizedCount == 0)
            {
                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;
                res.Success = false;
                res.Status = "PREFLIGHT_BLOCKED";
                res.AggregateState = SharedAggregateStates.Failed;
                res.AbortedBeforeExecutionCount = validatedItems.Count;
                res.NotExecutedCount = validatedItems.Count;
                res.Error = $"Preflight blocked {blockedDetails.Count} candidate(s): {blockedDetails[0].Reason}";
                res.Message = res.Error;
                return res;
            }

            // Emit structured records for all pre-execution rejections (zero silent drops)
            foreach (var rejId in res.RejectedIds)
            {
                if (res.OperationRecords.Any(r => r.OperationId.Equals(rejId, StringComparison.OrdinalIgnoreCase)))
                    continue;
                res.RejectionReasons.TryGetValue(rejId, out var rejReason);
                var rejItem = freshPlan.Items.Concat(freshPlan.ExcludedItems)
                    .FirstOrDefault(x => x.Id.Equals(rejId, StringComparison.OrdinalIgnoreCase));
                string actionType = !string.IsNullOrEmpty(rejItem?.Action) ? rejItem!.Action : "SetRegistryValue";
                string rawTgt = !string.IsNullOrEmpty(rejItem?.Target) ? rejItem!.Target : rejId;
                string canTgt = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTgt);
                string finalSt = (rejReason ?? string.Empty).Contains("already", StringComparison.OrdinalIgnoreCase)
                    ? "ALREADY_OPTIMAL"
                    : "REJECTED";
                res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                    rejId,
                    normalizedModule,
                    1,
                    canTgt,
                    rawTgt,
                    rejItem?.RequiresAdmin == true ? "Administrator" : "StandardUser",
                    rejItem?.EligibilityState.ToString() ?? "INELIGIBLE",
                    rejReason ?? "Rejected during live pre-execution revalidation",
                    rejItem?.CurrentValue ?? string.Empty,
                    "PreExecutionRevalidation",
                    rejItem?.CurrentValue ?? string.Empty,
                    finalSt == "ALREADY_OPTIMAL",
                    rejReason ?? string.Empty,
                    string.Empty,
                    finalSt == "ALREADY_OPTIMAL" ? string.Empty : (rejReason ?? string.Empty),
                    finalSt,
                    0));
            }

            // Capture exact pre-execution rejected counts so Phase D never double-counts Phase C outcomes
            int preExecAlreadyOpt = res.AlreadyOptimizedCount;
            int preExecProtected = res.ProtectedCount;
            int preExecUnsupported = res.UnsupportedCount;
            int preExecAudit = res.AuditCount;
            int preExecIneligible = res.IneligibleCount;

            if (itemsToExecute.Count == 0)
            {
                sw.Stop();
                res.DurationMs = sw.ElapsedMilliseconds;
                bool allCleanAlreadyOptimal = res.AlreadyOptimizedCount > 0 &&
                                              res.ProtectedCount == 0 &&
                                              res.RequiresAdminCount == 0 &&
                                              res.PendingRebootCount == 0 &&
                                              preExecIneligible == 0 &&
                                              res.UnsupportedCount == 0;
                res.Success = allCleanAlreadyOptimal || (res.RejectedIds.Count == 0 && res.AlreadyOptimizedCount > 0);
                res.Status = res.AlreadyOptimizedCount > 0 && preExecIneligible == 0 && res.RequiresAdminCount == 0 && res.PendingRebootCount == 0
                    ? "ALREADY_OPTIMAL"
                    : "NO_ELIGIBLE_OPERATIONS";
                res.VerifiedCount = 0;
                res.SelectedCount = 0;
                res.AttemptedCount = 0;
                res.ExcludedCount = 0;
                res.SkippedCount = preExecProtected + preExecUnsupported + preExecAudit + preExecIneligible + res.RequiresAdminCount + res.PendingRebootCount;
                res.Message = res.AlreadyOptimizedCount > 0 && res.Success
                    ? $"All {res.AlreadyOptimizedCount} operations are already in their desired optimal state."
                    : (res.RejectionReasons.Count > 0
                        ? $"Pre-execution revalidation rejected {res.RejectedIds.Count} item(s): {string.Join("; ", res.RejectionReasons.Values.Take(2))}"
                        : "No eligible operations remain for execution.");
                res.Error = res.Success ? null : res.Message;
                return res;
            }

            // Phase B: Pre-optimization Application Vault Backup (skip heavyweight disk snapshot when RegistryIntelligence captures per-tweak backups)
            if (!dryRun && !normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var backupTx = _backupManager.CreateApplicationSnapshot(
                        $"Pre-{normalizedModule} Optimization Backup",
                        $"Automatic snapshot before executing {itemsToExecute.Count} verified operations");
                    res.TransactionId = backupTx.TransactionId;
                }
                catch (Exception bkEx)
                {
                    sw.Stop();
                    res.DurationMs = sw.ElapsedMilliseconds;
                    res.Success = false;
                    res.Status = "FAILED";
                    res.AbortedBeforeExecutionCount = itemsToExecute.Count;
                    res.NotExecutedCount = itemsToExecute.Count;
                    res.SkippedCount = res.ExcludedCount + res.IneligibleCount + res.NotExecutedCount;
                    res.Error = $"Pre-optimization backup failed: {bkEx.Message}";
                    res.Message = "OPTIMIZATION FAILED • Backup could not be verified";
                    return res;
                }
            }

            // Phase C: Native Execution & Readback Verification
            res.AttemptedCount = itemsToExecute.Count;
            res.ExecutionAttempts = itemsToExecute.Count;
            var targetIds = new HashSet<string>(itemsToExecute.Select(i => i.Id), StringComparer.OrdinalIgnoreCase);

            var heldLeases = new List<TargetExecutionCoordinator.TargetExecutionLease>();
            if (!dryRun)
            {
                var orderedTargets = itemsToExecute
                    .Select(it => GlobalOptimizationRegistry.NormalizeTarget(
                        !string.IsNullOrEmpty(it.Action) ? it.Action : "SetRegistryValue",
                        !string.IsNullOrEmpty(it.Target) ? it.Target : it.Id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var lockTarget in orderedTargets)
                {
                    var lease = TargetExecutionCoordinator.Instance.TryAcquire(lockTarget, TimeSpan.FromSeconds(5));
                    if (lease == null)
                    {
                        foreach (var l in heldLeases) l.Dispose();
                        sw.Stop();
                        res.DurationMs = sw.ElapsedMilliseconds;
                        res.Success = false;
                        res.Status = "FAILED";
                        res.AggregateState = SharedAggregateStates.Failed;
                        res.Error = $"Concurrent optimization is mutating shared target '{lockTarget}'. Aborting overlapping execution.";
                        res.Message = res.Error;
                        return res;
                    }
                    heldLeases.Add(lease);
                }
            }

            try
            {
            if (normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase))
            {
                var tweakEngine = new RegistryTweakEngine(_backupManager);
                var tweakRes = await tweakEngine.ExecuteRegistryTweaksAsync(
                    targetIds.ToList(),
                    acquireCoordinatorLocks: false,
                    dryRun: dryRun).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(res.TransactionId) && !string.IsNullOrWhiteSpace(tweakRes.TransactionId))
                {
                    res.TransactionId = tweakRes.TransactionId;
                }

                var opMap = (tweakRes.Operations ?? new List<RegistryTweakOperationResult>())
                    .GroupBy(o => o.Id, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var item in itemsToExecute)
                {
                    string actionType = !string.IsNullOrEmpty(item.Action) ? item.Action : "SetRegistryValue";
                    string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTarget);
                    string postObserved = item.CurrentValue;

                    if (opMap.TryGetValue(item.Id, out var op))
                    {
                        if (!string.IsNullOrWhiteSpace(op.ReadbackValue)) postObserved = op.ReadbackValue;
                        else if (!string.IsNullOrWhiteSpace(op.CurrentValue)) postObserved = op.CurrentValue;
                        if (op.Applied && op.ReadbackVerified)
                        {
                            item.ExecutionState = ExecutionState.VERIFIED;
                            item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                            item.Reason = string.IsNullOrWhiteSpace(op.Detail) ? (op.Verification ?? "Applied and verified via registry readback") : op.Detail;
                            res.AppliedCount++;
                            res.VerifiedCount++;
                            if (item.RequiresRestart || op.State.Equals("PENDING_REBOOT", StringComparison.OrdinalIgnoreCase))
                            {
                                res.RequiresRestartCount++;
                            }

                            if (!dryRun)
                            {
                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    item.Id,
                                    "RegistryIntelligence",
                                    "RegistryIntelligence",
                                    item.CurrentValue,
                                    item.TargetValue,
                                    verified: true,
                                    rollbackAvailable: true,
                                    !string.IsNullOrWhiteSpace(res.TransactionId) ? res.TransactionId : (tweakRes.TransactionId ?? string.Empty),
                                    actionType);
                            }
                        }
                        else if (op.AlreadyDesired || op.AlreadyOptimized || op.State.Equals("ALREADY_OPTIMAL", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                            item.Reason = "Already in optimal state";

                            if (!dryRun)
                            {
                                GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                                    canTarget,
                                    item.Id,
                                    "RegistryIntelligence",
                                    "RegistryIntelligence",
                                    item.CurrentValue,
                                    item.TargetValue,
                                    actionType);
                            }
                        }
                        else if (op.Skipped || op.State.Equals("NOT_APPLICABLE", StringComparison.OrdinalIgnoreCase) || op.State.Equals("SKIPPED", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.INELIGIBLE;
                            item.Reason = op.Reason ?? op.Detail ?? "Not applicable on this system";
                            res.IneligibleCount++;
                        }
                        else if (op.Applied)
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.UNVERIFIED;
                            item.Reason = "Applied, but readback state was unconfirmed";
                            res.AppliedCount++;
                            res.UnverifiedCount++;
                        }
                        else
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.FAILED;
                            item.Reason = op.FailureReason ?? op.Reason ?? "Registry write failed";
                            res.FailedCount++;
                        }
                    }
                    else
                    {
                        item.ExecutionState = ExecutionState.FAILED;
                        item.FinalResult = FinalResultState.FAILED;
                        item.Reason = !string.IsNullOrWhiteSpace(tweakRes.Message)
                            ? tweakRes.Message
                            : "Operation was not executed by registry engine";
                        res.FailedCount++;
                    }

                    res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        item.Reason,
                        item.CurrentValue,
                        actionType,
                        postObserved,
                        item.FinalResult is FinalResultState.APPLIED_AND_VERIFIED or FinalResultState.ALREADY_OPTIMIZED,
                        item.Reason,
                        ExecutionDiagnosticFormatter.ExtractNativeErrorCode(item.Reason),
                        item.FinalResult == FinalResultState.FAILED ? item.Reason : string.Empty,
                        item.FinalResult.ToString(),
                        sw.ElapsedMilliseconds));

                    res.Operations.Add(item);
                }
            }
            else if (normalizedModule.Equals("BiosSafe", StringComparison.OrdinalIgnoreCase))
            {
                var powerHandler = _actionRegistry?.GetHandler("SetPowerSetting")
                    ?? new BiosOptimizer.Core.ActionHandlers.PowerSettingOptimizationHandler();

                foreach (var item in itemsToExecute)
                {
                    string actionType = !string.IsNullOrEmpty(item.Action) ? item.Action : "SetPowerSetting";
                    string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTarget);
                    string postObserved = item.CurrentValue;

                    var entry = new OptimizationEntry
                    {
                        Id = item.Id,
                        DisplayName = item.Name,
                        Action = "SetPowerSetting",
                        Target = item.Target,
                        Value = item.TargetValue,
                        SourceProfile = "BiosSafe",
                        Category = "BiosSafe"
                    };

                    var execResult = dryRun
                        ? new OptimizationResult { ItemId = item.Id, ActionName = "SetPowerSetting", Status = ResultStatus.Success, Message = "Dry-run validated." }
                        : powerHandler.Apply(entry);

                    string liveAfter = dryRun ? item.TargetValue : powerHandler.GetCurrentValueDisplay(entry);
                    if (!string.IsNullOrWhiteSpace(liveAfter)) postObserved = liveAfter;

                    if (execResult.Status == ResultStatus.Success || execResult.Status == ResultStatus.Verified)
                    {
                        item.ExecutionState = ExecutionState.VERIFIED;
                        item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                        item.Reason = execResult.Message;
                        res.AppliedCount++;
                        res.VerifiedCount++;

                            if (!dryRun)
                            {
                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    item.Id,
                                    "BiosSafe",
                                    "BiosSafe",
                                    item.CurrentValue,
                                    item.TargetValue,
                                    verified: true,
                                    rollbackAvailable: true,
                                    res.TransactionId ?? string.Empty,
                                    actionType);
                            }
                        }
                        else if (execResult.Status == ResultStatus.AlreadyOptimized)
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                            item.Reason = execResult.Message;

                            if (!dryRun)
                            {
                                GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                                    canTarget,
                                    item.Id,
                                    "BiosSafe",
                                    "BiosSafe",
                                    postObserved,
                                    item.TargetValue,
                                    actionType);
                            }
                    }
                    else if (execResult.Status == ResultStatus.Skipped || execResult.Status == ResultStatus.NotApplicable || execResult.Status == ResultStatus.NotAvailable)
                    {
                        item.ExecutionState = ExecutionState.NOT_STARTED;
                        item.FinalResult = FinalResultState.UNSUPPORTED;
                        item.Reason = execResult.Message;
                        res.UnsupportedCount++;
                    }
                    else
                    {
                        item.ExecutionState = ExecutionState.FAILED;
                        item.FinalResult = FinalResultState.FAILED;
                        item.Reason = string.IsNullOrWhiteSpace(execResult.Message) ? "BIOS Safe power setting execution failed." : execResult.Message;
                        res.FailedCount++;
                    }

                    res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        item.Reason,
                        item.CurrentValue,
                        actionType,
                        postObserved,
                        item.FinalResult is FinalResultState.APPLIED_AND_VERIFIED or FinalResultState.ALREADY_OPTIMIZED,
                        item.Reason,
                        ExecutionDiagnosticFormatter.ExtractNativeErrorCode(item.Reason),
                        item.FinalResult == FinalResultState.FAILED ? item.Reason : string.Empty,
                        item.FinalResult.ToString(),
                        sw.ElapsedMilliseconds));

                    res.Operations.Add(item);
                }
            }
            else if (normalizedModule.Equals("InputLatency", StringComparison.OrdinalIgnoreCase))
            {
                var inputEngine = new InputOptimizerEngine();
                var payloadJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    selectedIds = targetIds.ToList(),
                    callerIsElevated = execElevated
                });
                var (inputOk, inputMsg) = await inputEngine.ApplyInputOptimizationAsync(
                    payloadJson,
                    acquireCoordinatorLocks: false,
                    dryRun: dryRun).ConfigureAwait(false);
                var tx = inputEngine.GetLatestTransaction();
                var txById = (tx?.Items ?? new List<InputTransactionItem>())
                    .GroupBy(x => x.OptimizationId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var item in itemsToExecute)
                {
                    string actionType = !string.IsNullOrEmpty(item.Action) ? item.Action : "SetRegistryValue";
                    string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTarget);
                    string postObserved = item.CurrentValue;

                    if (!dryRun && txById.TryGetValue(item.Id, out var txItem))
                    {
                        if (!string.IsNullOrWhiteSpace(txItem.AfterState)) postObserved = txItem.AfterState;
                        if (string.Equals(txItem.ApplyResult, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.VERIFIED;
                            item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                            item.Reason = string.IsNullOrWhiteSpace(txItem.IndependentVerificationResult) ? "Applied and verified" : txItem.IndependentVerificationResult;
                            res.AppliedCount++;
                            res.VerifiedCount++;
                            if (txItem.RequiresReboot) res.RequiresRestartCount++;
                        }
                        else if (string.Equals(txItem.ApplyResult, "ALREADY_OPTIMAL", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                            item.Reason = "Already in optimal state";
                        }
                        else if (string.Equals(txItem.ApplyResult, "INELIGIBLE", StringComparison.OrdinalIgnoreCase))
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.INELIGIBLE;
                            item.Reason = txItem.FailureReason;
                            res.IneligibleCount++;
                        }
                        else
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.FAILED;
                            item.Reason = string.IsNullOrWhiteSpace(txItem.FailureReason) ? inputMsg : txItem.FailureReason;
                            res.FailedCount++;
                        }
                    }
                    else if (dryRun && inputOk)
                    {
                        item.ExecutionState = ExecutionState.VERIFIED;
                        item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                        item.Reason = "Dry-run validated.";
                        postObserved = item.TargetValue;
                        res.AppliedCount++;
                        res.VerifiedCount++;
                    }
                    else
                    {
                        item.ExecutionState = ExecutionState.FAILED;
                        item.FinalResult = FinalResultState.FAILED;
                        item.Reason = string.IsNullOrWhiteSpace(inputMsg) ? "Input optimizer did not confirm execution." : inputMsg;
                        res.FailedCount++;
                    }

                    res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        item.Reason,
                        item.CurrentValue,
                        actionType,
                        postObserved,
                        item.FinalResult is FinalResultState.APPLIED_AND_VERIFIED or FinalResultState.ALREADY_OPTIMIZED,
                        item.Reason,
                        ExecutionDiagnosticFormatter.ExtractNativeErrorCode(item.Reason),
                        item.FinalResult == FinalResultState.FAILED ? item.Reason : string.Empty,
                        item.FinalResult.ToString(),
                        sw.ElapsedMilliseconds));

                    res.Operations.Add(item);
                }
            }
            else
            {
                // Execute through TierEngine (handles per-item backup, RemoveAppxPackageHandler, SetRegistryValueHandler, etc. with verified readback)
                var rawResults = await _tierEngine.ApplyAsync(
                    normalizedModule,
                    new ConfirmationContext { IsConfirmed = true },
                    dryRun,
                    ct,
                    progress: null,
                    allowedItemIds: targetIds).ConfigureAwait(false);

                var rawMap = rawResults
                    .GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var item in itemsToExecute)
                {
                    string actionType = !string.IsNullOrEmpty(item.Action) ? item.Action : (item.Scope == "UEFI" ? "BiosSafe" : "SetRegistryValue");
                    string rawTarget = !string.IsNullOrEmpty(item.Target) ? item.Target : item.Id;
                    string canTarget = GlobalOptimizationRegistry.NormalizeTarget(actionType, rawTarget);

                    if (rawMap.TryGetValue(item.Id, out var raw) || rawMap.TryGetValue(item.Name, out raw))
                    {
                        bool isSucceededOutcome = raw.Status == ResultStatus.Success ||
                                                  raw.Status == ResultStatus.Verified ||
                                                  raw.Status == ResultStatus.RequiresReboot;
                        if (isSucceededOutcome && (raw.Status == ResultStatus.RequiresReboot || raw.RequiresReboot || item.RequiresRestart))
                        {
                            bool preExistingPending = raw.Message != null &&
                                                      raw.Message.Contains("already marked pending removal", StringComparison.OrdinalIgnoreCase);
                            if (preExistingPending)
                            {
                                item.ExecutionState = ExecutionState.APPLIED;
                                item.FinalResult = FinalResultState.PENDING_REBOOT;
                                item.RequiresRestart = true;
                                item.Reason = raw.Message;
                                res.PendingRebootCount++;
                            }
                            else
                            {
                                item.ExecutionState = ExecutionState.VERIFIED;
                                item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                                item.RequiresRestart = true;
                                item.Reason = string.IsNullOrWhiteSpace(raw.Message)
                                    ? "Applied and verified. Windows restart required to engage kernel change."
                                    : (raw.Message.Contains("reboot", StringComparison.OrdinalIgnoreCase) || raw.Message.Contains("restart", StringComparison.OrdinalIgnoreCase)
                                        ? raw.Message
                                        : $"{raw.Message} (Requires Reboot)");
                                res.AppliedCount++;
                                res.VerifiedCount++;
                                res.RequiresRestartCount++;

                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    item.Id,
                                    normalizedModule,
                                    normalizedModule,
                                    item.CurrentValue,
                                    item.TargetValue,
                                    verified: true,
                                    rollbackAvailable: true,
                                    res.TransactionId ?? string.Empty,
                                    actionType);
                            }
                        }
                        else if (raw.Status == ResultStatus.Success || raw.Status == ResultStatus.Verified)
                        {
                            item.ExecutionState = ExecutionState.VERIFIED;
                            item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                            item.Reason = raw.Message;
                            res.AppliedCount++;
                            res.VerifiedCount++;

                            GlobalAppliedStateManager.Instance.RecordApplied(
                                canTarget,
                                item.Id,
                                normalizedModule,
                                normalizedModule,
                                item.CurrentValue,
                                item.TargetValue,
                                verified: true,
                                rollbackAvailable: true,
                                res.TransactionId ?? string.Empty,
                                actionType);
                        }
                        else if (raw.Status == ResultStatus.AlreadyOptimized)
                        {
                            item.ExecutionState = ExecutionState.APPLIED;
                            item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                            item.Reason = raw.Message;

                            GlobalAppliedStateManager.Instance.RecordObservedOptimal(
                                canTarget,
                                item.Id,
                                normalizedModule,
                                normalizedModule,
                                item.TargetValue,
                                item.TargetValue,
                                actionType);
                        }
                        else if (raw.Status == ResultStatus.Protected)
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.PROTECTED;
                            item.Reason = raw.Message;
                            res.ProtectedCount++;
                        }
                        else if (raw.Status == ResultStatus.Unsupported)
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.UNSUPPORTED;
                            item.Reason = raw.Message;
                            res.UnsupportedCount++;
                        }
                        else if (raw.Status == ResultStatus.Audit)
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.READ_ONLY_AUDIT;
                            item.Reason = raw.Message;
                            res.AuditCount++;
                        }
                        else if (raw.Status == ResultStatus.Blocked)
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.BLOCKED;
                            item.Reason = raw.Message;
                            res.BlockedCount++;
                        }
                        else if (raw.Status == ResultStatus.NotApplicable || raw.Status == ResultStatus.NotAvailable)
                        {
                            item.ExecutionState = ExecutionState.NOT_STARTED;
                            item.FinalResult = FinalResultState.UNSUPPORTED;
                            item.Reason = raw.Message;
                            res.UnsupportedCount++;
                        }
                        else if (raw.Status == ResultStatus.Failed)
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.FAILED;
                            item.Reason = raw.Message;
                            res.FailedCount++;
                        }
                        else
                        {
                            item.ExecutionState = ExecutionState.UNVERIFIED;
                            item.FinalResult = FinalResultState.UNVERIFIED;
                            item.Reason = raw.Message;
                        }
                    }
                    else
                    {
                        // Direct fallback to catalog metadata execution if registered
                        var meta = OptimizationCatalog.Instance.GetById(item.Id);
                        if (meta?.Execute != null)
                        {
                            var (success, msg, _) = meta.Execute(dryRun);
                            bool verified = false;
                            try { verified = meta.Verify != null && meta.Verify(); } catch { }

                            if (success && (verified || dryRun))
                            {
                                item.ExecutionState = ExecutionState.VERIFIED;
                                item.FinalResult = FinalResultState.APPLIED_AND_VERIFIED;
                                item.Reason = verified ? "Verified readback confirmed" : msg;
                                res.AppliedCount++;
                                res.VerifiedCount++;

                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    item.Id,
                                    normalizedModule,
                                    normalizedModule,
                                    item.CurrentValue,
                                    item.TargetValue,
                                    verified: verified,
                                    rollbackAvailable: true,
                                    res.TransactionId ?? string.Empty,
                                    actionType);
                            }
                            else if (success)
                            {
                                item.ExecutionState = ExecutionState.APPLIED;
                                item.FinalResult = FinalResultState.UNVERIFIED;
                                item.Reason = "Applied without verified readback confirmation";
                                res.AppliedCount++;
                                res.UnverifiedCount++;
                            }
                            else
                            {
                                item.ExecutionState = ExecutionState.FAILED;
                                item.FinalResult = FinalResultState.FAILED;
                                item.Reason = msg;
                                res.FailedCount++;
                            }
                        }
                        else
                        {
                            item.ExecutionState = ExecutionState.FAILED;
                            item.FinalResult = FinalResultState.FAILED;
                            item.Reason = "No execution handler reached target";
                            res.FailedCount++;
                        }
                    }

                    string liveAfter = dryRun ? item.TargetValue : GlobalAppliedStateManager.ReadLiveSystemValue(canTarget);
                    res.OperationRecords.Add(ExecutionDiagnosticFormatter.BuildRecord(
                        item.Id,
                        normalizedModule,
                        1,
                        canTarget,
                        rawTarget,
                        item.RequiresAdmin ? "Administrator" : "StandardUser",
                        item.EligibilityState.ToString(),
                        item.Reason,
                        item.CurrentValue,
                        actionType,
                        !string.IsNullOrWhiteSpace(liveAfter) ? liveAfter : item.CurrentValue,
                        item.FinalResult is FinalResultState.APPLIED_AND_VERIFIED or FinalResultState.ALREADY_OPTIMIZED,
                        item.Reason,
                        ExecutionDiagnosticFormatter.ExtractNativeErrorCode(item.Reason),
                        item.FinalResult == FinalResultState.FAILED ? item.Reason : string.Empty,
                        item.FinalResult.ToString(),
                        sw.ElapsedMilliseconds,
                        requiresReboot: item.RequiresRestart,
                        runtimeBehaviorActive: !item.RequiresRestart && item.FinalResult == FinalResultState.APPLIED_AND_VERIFIED));

                    res.Operations.Add(item);
                }
            }
            }
            finally
            {
                foreach (var l in heldLeases) l.Dispose();
            }

            sw.Stop();
            res.DurationMs = sw.ElapsedMilliseconds;

            // Strict invariant recalculation across mutually exclusive outcome categories (zero double-counting!)
            res.VerifiedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.APPLIED_AND_VERIFIED);
            res.AlreadyOptimizedCount = preExecAlreadyOpt + res.Operations.Count(o => o.FinalResult == FinalResultState.ALREADY_OPTIMIZED);
            res.ProtectedCount = preExecProtected + res.Operations.Count(o => o.FinalResult == FinalResultState.PROTECTED);
            res.BlockedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.BLOCKED);
            res.UnsupportedCount = preExecUnsupported + res.Operations.Count(o => o.FinalResult == FinalResultState.UNSUPPORTED);
            res.AuditCount = preExecAudit + res.Operations.Count(o => o.FinalResult == FinalResultState.READ_ONLY_AUDIT || o.ExecutionType == "READ_ONLY_AUDIT");
            res.FailedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.FAILED);
            res.UnverifiedCount = res.Operations.Count(o => o.FinalResult == FinalResultState.UNVERIFIED);
            res.SkippedCount = preExecProtected + preExecUnsupported + preExecAudit + preExecIneligible + res.Operations.Count(o =>
                o.FinalResult == FinalResultState.SKIPPED_BY_USER ||
                o.FinalResult == FinalResultState.DEFERRED ||
                o.FinalResult == FinalResultState.INELIGIBLE ||
                o.FinalResult == FinalResultState.UNSUPPORTED ||
                o.FinalResult == FinalResultState.PROTECTED ||
                o.FinalResult == FinalResultState.REQUIRES_ELEVATION ||
                o.FinalResult == FinalResultState.ABORTED ||
                o.FinalResult == FinalResultState.READ_ONLY_AUDIT);
            res.AppliedCount = res.VerifiedCount + res.UnverifiedCount;
            res.NotExecutedCount = Math.Max(0, res.SelectedCount - res.AttemptedCount);
            res.AggregateState = SharedAggregateStates.ComputeAggregateState(
                res.VerifiedCount,
                res.AlreadyOptimizedCount,
                res.FailedCount,
                res.RequiresRestartCount,
                rejectedCount: res.RejectedIds.Count(id =>
                    !res.RejectionReasons.TryGetValue(id, out var rr) ||
                    !rr.Contains("already", StringComparison.OrdinalIgnoreCase)),
                res.UnverifiedCount);

            // Phase D: Shared Result Aggregation
            int successfulOps = res.VerifiedCount + res.AlreadyOptimizedCount;

            bool allAudits = res.Operations.Count > 0 && res.Operations.All(o => 
                o.FinalResult == FinalResultState.READ_ONLY_AUDIT || 
                o.ExecutionType == "READ_ONLY_AUDIT" ||
                o.FinalResult == FinalResultState.ALREADY_OPTIMIZED ||
                o.FinalResult == FinalResultState.PROTECTED ||
                o.FinalResult == FinalResultState.UNSUPPORTED) &&
                res.Operations.Any(o => o.FinalResult == FinalResultState.READ_ONLY_AUDIT || o.ExecutionType == "READ_ONLY_AUDIT") &&
                res.VerifiedCount == 0 && res.FailedCount == 0 && res.UnverifiedCount == 0 && res.AlreadyOptimizedCount == 0;

            bool allOptimal = res.Operations.Count > 0 && 
                             res.FailedCount == 0 && 
                             res.UnverifiedCount == 0 && 
                             res.VerifiedCount == 0 &&
                             (res.AlreadyOptimizedCount > 0 || res.ProtectedCount > 0);

            if (allAudits)
            {
                res.Success = true;
                res.Status = "NO_ACTIONABLE_OPTIMIZATIONS";
                res.Message = "NO ACTIONABLE OPTIMIZATIONS • Read-only diagnostic audits performed without firmware mutations";
            }
            else if (allOptimal)
            {
                res.Success = true;
                res.Status = "ALREADY_OPTIMAL";
                res.SelectedCount = 0;
                res.AttemptedCount = 0;
                res.ExcludedCount = 0;
                res.Message = res.ProtectedCount > 0
                    ? $"All {res.AlreadyOptimizedCount} actionable operations are already in their desired optimal state ({res.ProtectedCount} protected by system security policy)."
                    : $"All {res.AlreadyOptimizedCount} operations are already in their desired optimal state.";
            }
            else if (res.FailedCount == 0 && res.UnverifiedCount == 0 && (successfulOps + res.ProtectedCount + res.UnsupportedCount >= res.SelectedCount || (res.SelectedCount == 0 && res.AlreadyOptimizedCount > 0)))
            {
                res.Success = true;
                res.Status = "SUCCESS";
                if (res.AlreadyOptimizedCount > 0 && res.VerifiedCount > 0)
                {
                    res.Message = $"{res.VerifiedCount} APPLIED & VERIFIED • {res.AlreadyOptimizedCount} ALREADY OPTIMAL" 
                        + (res.RequiresRestartCount > 0 ? $" • {res.RequiresRestartCount} REQUIRES REBOOT" : "")
                        + (res.ProtectedCount > 0 ? $" • {res.ProtectedCount} PROTECTED" : "");
                }
                else if (res.VerifiedCount > 0)
                {
                    res.Message = $"{res.VerifiedCount} OF {res.SelectedCount} ELIGIBLE OPERATIONS VERIFIED" 
                        + (res.RequiresRestartCount > 0 ? $" • {res.RequiresRestartCount} REQUIRES REBOOT" : "")
                        + (res.ProtectedCount > 0 ? $" • {res.ProtectedCount} PROTECTED" : "");
                }
                else
                {
                    res.Message = $"All {res.AlreadyOptimizedCount} operations are already optimal" + (res.ProtectedCount > 0 ? $" • {res.ProtectedCount} protected by system policy" : "");
                }
            }
            else if (successfulOps > 0)
            {
                res.Success = false;
                res.Status = "PARTIAL";
                res.Message = $"{res.VerifiedCount} VERIFIED • {res.FailedCount} FAILED • {res.ProtectedCount} PROTECTED";
            }
            else
            {
                res.Success = false;
                res.Status = "FAILED";
                res.Message = $"{res.FailedCount} FAILED • 0 VERIFIED";
            }

            if (!dryRun)
            {
                foreach (var failOp in res.Operations.Where(o =>
                    o.FinalResult == FinalResultState.FAILED || o.FinalResult == FinalResultState.UNVERIFIED))
                {
                    string actType = !string.IsNullOrEmpty(failOp.Action) ? failOp.Action : "SetRegistryValue";
                    string failTarget = GlobalOptimizationRegistry.NormalizeTarget(actType, !string.IsNullOrEmpty(failOp.Target) ? failOp.Target : failOp.Id);
                    GlobalAppliedStateManager.Instance.RecordPartialFailure(
                        failTarget,
                        failOp.Id,
                        normalizedModule,
                        failOp.CurrentValue ?? string.Empty,
                        failOp.TargetValue ?? string.Empty,
                        failOp.Reason ?? "Operation failed verification during post-execution rescan.",
                        res.TransactionId ?? string.Empty);
                }

                var rescanEngine = normalizedModule.Equals("RegistryIntelligence", StringComparison.OrdinalIgnoreCase)
                    ? AdaptiveScanEngineKind.RegistryIntelligence
                    : (normalizedModule.Equals("InputLatency", StringComparison.OrdinalIgnoreCase)
                        ? AdaptiveScanEngineKind.InputOptimizer
                        : (normalizedModule.Equals("Debloat", StringComparison.OrdinalIgnoreCase)
                            ? AdaptiveScanEngineKind.Debloater
                            : (normalizedModule.Equals("BiosSafe", StringComparison.OrdinalIgnoreCase)
                                ? AdaptiveScanEngineKind.BiosSafe
                                : AdaptiveScanEngineKind.CoreOptimization)));
                AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(rescanEngine, Array.Empty<AdaptiveCandidateInput>());
            }

            return res;
        }

        // =========================================================================
        // HELPER UTILITIES
        // =========================================================================

        private static void CategorizePlanItem(UniversalOptimizationPlanDto plan, UniversalOptimizationItemDto item)
        {
            plan.TotalCatalogCount++;

            switch (item.EligibilityState)
            {
                case EligibilityState.ELIGIBLE:
                    plan.EligibleCount++;
                    // ALL ELIGIBLE IS DEFAULT SELECTION
                    item.SelectionState = SelectionState.SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.NOT_EXECUTED;
                    plan.SelectedCount++;
                    plan.Items.Add(item);
                    break;

                case EligibilityState.ALREADY_OPTIMIZED:
                case EligibilityState.ALREADY_OPTIMAL:
                    plan.AlreadyOptimizedCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.ALREADY_OPTIMIZED;
                    // STRICT REQUIREMENT: Already optimal items must NEVER exist in available catalog (plan.Items)!
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.DEFERRED:
                case EligibilityState.TEMPORARILY_UNAVAILABLE:
                    plan.DeferredCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.DEFERRED;
                    plan.DeferredItems.Add(item);
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.REQUIRES_ADMIN:
                case EligibilityState.REQUIRES_ELEVATION:
                    plan.RequiresAdminCount++;
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.REQUIRES_ADMIN;
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.PENDING_REBOOT:
                    plan.PendingRebootCount++;
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.PENDING_REBOOT;
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.UNSUPPORTED:
                case EligibilityState.NOT_APPLICABLE:
                case EligibilityState.DRIVER_REQUIREMENT_NOT_MET:
                case EligibilityState.UNSUPPORTED_HARDWARE:
                case EligibilityState.UNSUPPORTED_OS:
                    plan.UnsupportedCount++;
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.UNSUPPORTED;
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.PROTECTED_BY_POLICY:
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.PROTECTED;
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.READ_ONLY_AUDIT:
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.READ_ONLY_AUDIT;
                    plan.ExcludedItems.Add(item);
                    break;

                case EligibilityState.RECOMMENDATION_ONLY:
                case EligibilityState.INELIGIBLE:
                case EligibilityState.DEPENDENCY_NOT_MET:
                case EligibilityState.CONFLICT_DETECTED:
                case EligibilityState.FAILED_VALIDATION:
                case EligibilityState.FAILED:
                default:
                    plan.IneligibleCount++;
                    item.SelectionState = SelectionState.NOT_SELECTED;
                    if (item.ExecutionState == ExecutionState.NOT_STARTED)
                        item.FinalResult = FinalResultState.INELIGIBLE;
                    // STRICT REQUIREMENT: Ineligible and protected items must NEVER exist in available catalog (plan.Items)!
                    plan.ExcludedItems.Add(item);
                    break;
            }
        }

        private static void FinalizePlanCounts(UniversalOptimizationPlanDto plan)
        {
            // NeedsOptimization = Selected + UserExcluded
            // UserExcludedCount tracks only eligible items the user chose not to include; never counts AlreadyOptimal or Ineligible
            plan.UserExcludedCount = Math.Max(0, plan.EligibleCount - plan.SelectedCount);

            // Authoritative mutually exclusive counter reconciliation invariant:
            // TotalCatalogCount = EligibleCount (Actionable) + AlreadyOptimizedCount + IneligibleCount + DeferredCount
            plan.TotalCatalogCount = plan.EligibleCount + plan.AlreadyOptimizedCount + plan.IneligibleCount + plan.DeferredCount;
        }

        private static bool IsAlreadyOptimal(string current, string target)
        {
            if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(target)) return false;
            return StateNormalizer.IsSatisfied(current, target);
        }

        private static bool IsServiceDisabledSatisfyingManual(string? action, string? current, string? target)
        {
            if (string.IsNullOrWhiteSpace(action)) return false;
            if (!action.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase) &&
                !action.Equals("DisableService", StringComparison.OrdinalIgnoreCase))
                return false;
            string curNorm = StateNormalizer.NormalizeServiceState(current);
            string tgtNorm = StateNormalizer.NormalizeServiceState(target);
            return curNorm == "DISABLED" && tgtNorm == "MANUAL";
        }

        private static bool IsBlockedByDefenderProtection(OptimizationEntry entry, out string reason)
        {
            if (NeverTouchServices.Contains(entry.Target))
            {
                reason = $"Blocked by policy: '{entry.Target}' is a core Windows system/security service.";
                return true;
            }
            if (entry.Target.Contains("SecurityHealthService", StringComparison.OrdinalIgnoreCase) ||
                entry.Target.Contains("WinDefend", StringComparison.OrdinalIgnoreCase) ||
                entry.Target.Contains("Sense", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Blocked: Windows Defender core protection components are protected.";
                return true;
            }
            reason = string.Empty;
            return false;
        }

        public static bool IsOsSupported(OptimizationEntry entry, EnvironmentContext env)
        {
            if (entry.Os == null || entry.Os.Count == 0) return true;

            var hostId = BiosOptimizer.Core.Common.CanonicalSystemIdentity.GetWindowsIdentity();
            int build = hostId.Build > 0 ? hostId.Build : Environment.OSVersion.Version.Build;
            bool isWin11 = env.IsWindows11;
            bool isWin10 = env.IsWindows10;

            if (!isWin10 && !isWin11)
            {
                isWin11 = hostId.IsWindows11 || build >= 22000;
                isWin10 = hostId.IsWindows10 || (!isWin11 && build >= 10240);
            }

            // Preserve simulated Windows 10 test contexts even when executed on a Windows 11 host
            int effectiveBuild = (isWin10 && !isWin11)
                ? (build >= 10240 && build < 22000 ? build : 19045)
                : (isWin11 && !isWin10 ? (build >= 22000 ? build : 22631) : build);

            return entry.Os.Any(os =>
            {
                if (string.IsNullOrWhiteSpace(os)) return true;
                string norm = os.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
                if (norm is "all" or "universal" or "any" or "both" or "windows" or "win") return true;
                if (norm.Contains("build", StringComparison.OrdinalIgnoreCase) ||
                    norm.Contains("24h2", StringComparison.OrdinalIgnoreCase) ||
                    norm.Contains("25h2", StringComparison.OrdinalIgnoreCase))
                {
                    return BiosOptimizer.Core.Common.CanonicalSystemIdentity.IsWindowsRuleSupported(os, effectiveBuild);
                }
                if (isWin11 && (norm is "win11" or "windows11" or "w11" or "win11+" or "21h2" or "22h2" or "23h2" or "24h2" or "25h2" or "26h2")) return true;
                if (isWin10 && (norm is "win10" or "windows10" or "w10")) return true;
                return false;
            });
        }

        private static string BuildConditionReason(List<ConditionDef>? conditions, EnvironmentContext env)
        {
            if (conditions == null || conditions.Count == 0) return "Condition failed";
            var parts = conditions.Select(c => $"{c.Type} {c.Operator} {c.Value}");
            return $"Requirements not satisfied ({string.Join(", ", parts)})";
        }
    }
}
