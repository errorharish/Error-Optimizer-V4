#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.Core.V4.Apex
{
    /// <summary>
    /// Single Authoritative APEX Optimization Engine facade.
    /// Coordinates Hardware Detection -> Unified 4-Profile Merge -> Deduplication ->
    /// Eligibility Evaluation -> Safety Validation -> Backup -> Execution -> Readback Verification -> Rollback.
    /// </summary>
    public sealed class ApexOptimizationEngine
    {
        private static readonly Lazy<ApexOptimizationEngine> _instance = new(() => new ApexOptimizationEngine());
        public static ApexOptimizationEngine Instance => _instance.Value;

        private readonly ApexHardwareProfiler _profiler = ApexHardwareProfiler.Instance;
        private readonly ApexEligibilityEvaluator _evaluator = new();
        private readonly ApexOptimizationExecutor _executor = ApexOptimizationExecutor.Instance;

        private ApexExecutionResultDto? _lastExecutionResult;
        private DateTime? _lastOptimizedAtUtc;

        public static void ConfigureRuntimeDependencies(IActionRegistry actionRegistry, IProfileRepository? profileRepo = null, IEnvironmentDetector? envDetector = null)
        {
            ApexRuntimeServices.ConfigureRuntimeDependencies(actionRegistry, profileRepo, envDetector);
        }

        public Task<ApexHardwareProfileDto> ScanAsync() => _profiler.CaptureProfileAsync();

        public Task<ApexPlanDto> PlanAsync(ApexExecutionOptions? options = null) =>
            _evaluator.GeneratePlanAsync(options);

        public async Task<ApexExecutionResultDto> ExecuteAsync(
            ApexExecutionOptions? options = null,
            CancellationToken ct = default,
            Action<int, string>? progress = null,
            Action<ApexProgressDto>? detailedProgress = null)
        {
            var result = await _executor.ExecuteAsync(options, ct, progress, detailedProgress).ConfigureAwait(false);
            if (result.ActionsVerified > 0 || result.Success)
            {
                _lastExecutionResult = result;
                _lastOptimizedAtUtc = DateTime.UtcNow;
            }
            return result;
        }

        public bool Rollback(string batchId, out string summary) =>
            _executor.RollbackOptimization(batchId, out summary);

        public async Task<ApexStatusDto> GetStatusAsync()
        {
            var hw = await _profiler.CaptureProfileAsync().ConfigureAwait(false);
            return new ApexStatusDto
            {
                IsOptimized = _lastOptimizedAtUtc.HasValue,
                LastOptimizedAtUtc = _lastOptimizedAtUtc,
                LastBatchId = _lastExecutionResult?.BackupBatchId,
                LastOptimizationProfile = _lastExecutionResult?.SelectedProfile ?? ApexCatalogBuilder.NormalizeProfileName(null),
                LastOptimizationFocus = _lastExecutionResult?.Status ?? "Universal",
                CurrentProcessCount = hw.CurrentProcessCount,
                BackgroundProcessCount = hw.CurrentBackgroundProcessCount,
                RamUsagePercent = hw.RamLoadPercent,
                IsOnAcPower = hw.IsOnAcPower,
                ActivePowerPlan = hw.ActivePowerPlan,
                HardwareSummary = $"{hw.CpuName} · {hw.GpuName} · {hw.TotalRamGb:F0} GB RAM",
                ActiveSafetyRulesEnforced = BiosOptimizer.Core.V4.Safety.SafetyKernel.EnforcedRuleIds.Count,
                EngineVersion = "V4.Apex-Rebuilt"
            };
        }
    }
}
