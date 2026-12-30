#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.Implementations
{
    public enum OptimizationAuditStatus
    {
        Applicable,
        AlreadyOptimized,
        AlreadyOptimal = AlreadyOptimized,
        NotApplicable,
        Ineligible,
        PendingReboot,
        Unsupported,
        RequiresReview,
        RequiresAdmin,
        Verified,
        Failed,
        ReadOnlyAudit,
        Deferred,
        RecommendationOnly
    }

    public class OptimizationMetadata
    {
        public string OptimizationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string RiskLevel { get; set; } = "Low";
        public string VendorScope { get; set; } = "Universal";
        public string SupportedWindows { get; set; } = "Windows 10 / 11";
        public string SupportedArchitecture { get; set; } = "x64, ARM64";
        public string RequiredCapabilities { get; set; } = "None";
        public bool RequiresAdmin { get; set; } = true;
        public bool RequiresRestart { get; set; }
        public bool RequiresService { get; set; }
        public bool BackupRequirement { get; set; } = true;
        public bool RollbackSupport { get; set; } = true;
        public string VerificationMethod { get; set; } = "RegistryReadback";
        public string ApplicabilityRule { get; set; } = string.Empty;
        public string ExecutionMethod { get; set; } = "DirectRegistry";
        public int TimeoutMs { get; set; } = 5000;
        public string EvidenceSource { get; set; } = "Windows Documentation / Hardware Spec";
        public string ExpectedEffect { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public string InactiveReason { get; set; } = string.Empty;

        public Func<HardwareSnapshot, OptimizationApplicabilityResult>? Evaluator { get; set; }
        public Func<string>? ReadCurrentState { get; set; }
        public Func<string>? ReadTargetState { get; set; }
        public Func<bool, (bool Success, string Message, object? BackupData)>? Execute { get; set; }
        public Func<object?, bool>? Rollback { get; set; }
        public Func<bool>? Verify { get; set; }
    }

    public class OptimizationApplicabilityResult
    {
        public OptimizationAuditStatus Status { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string CurrentState { get; set; } = string.Empty;
        public string TargetState { get; set; } = string.Empty;
        public object? ExtraData { get; set; }
    }

    public class OptimizationAuditReport
    {
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public string MachineName { get; set; } = Environment.MachineName;
        public string OsVersion { get; set; } = Environment.OSVersion.ToString();
        public double RamGb { get; set; }
        public string CpuVendor { get; set; } = "Unknown";
        public string GpuVendor { get; set; } = "Unknown";
        public bool IsSimulated { get; set; }

        public int TotalOptimizations { get; set; }
        public int SupportedCount { get; set; }
        public int ApplicableCount { get; set; }
        public int AlreadyOptimizedCount { get; set; }
        public int PendingCount { get; set; }
        public int NotApplicableCount { get; set; }
        public int UnsupportedCount { get; set; }
        public int RequiresReviewCount { get; set; }
        public int VerifiedCount { get; set; }
        public int FailedCount { get; set; }

        public Dictionary<string, (int Total, int Applicable, int Optimized, int Pending, int NotApplicable)> CategoryBreakdown { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<OptimizationEvaluationDetail> Details { get; set; } = new();
    }

    public class OptimizationEvaluationDetail
    {
        public string OptimizationId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string VendorScope { get; set; } = string.Empty;
        public OptimizationAuditStatus Status { get; set; }
        public string Reason { get; set; } = string.Empty;
        public string CurrentState { get; set; } = string.Empty;
        public string TargetState { get; set; } = string.Empty;
        public string RiskLevel { get; set; } = string.Empty;
        public bool RequiresAdmin { get; set; }
        public bool RequiresRestart { get; set; }
    }

    /// <summary>
    /// Cleared legacy optimization catalog container preserved for shared metadata contracts only.
    /// All obsolete legacy tweak entries have been removed pending the Adaptive Optimization Engine.
    /// </summary>
    public sealed class OptimizationCatalog
    {
        private static readonly Lazy<OptimizationCatalog> _instance = new(() => new OptimizationCatalog());
        public static OptimizationCatalog Instance => _instance.Value;

        private readonly Dictionary<string, OptimizationMetadata> _catalog = new(StringComparer.OrdinalIgnoreCase);

        public OptimizationCatalog()
        {
        }

        public IReadOnlyList<OptimizationMetadata> GetAll() => _catalog.Values.ToList();

        public OptimizationMetadata? GetById(string id) =>
            string.IsNullOrWhiteSpace(id) ? null : (_catalog.TryGetValue(id, out var meta) ? meta : null);

        public OptimizationAuditReport RunFullAudit(HardwareSnapshot? simulatedHw = null, bool dryRun = true)
        {
            var hw = simulatedHw ?? HardwareDetectionService.Instance.GetSnapshot(false);
            return new OptimizationAuditReport
            {
                Timestamp = DateTime.UtcNow,
                MachineName = Environment.MachineName,
                OsVersion = hw.Windows?.FullDisplayString ?? "Windows",
                RamGb = hw.Memory?.InstalledPhysicalGb ?? 0,
                CpuVendor = hw.Cpu?.Name ?? "Unknown",
                GpuVendor = hw.PrimaryGpu?.VendorName ?? "Unknown",
                IsSimulated = simulatedHw != null
            };
        }
    }
}
