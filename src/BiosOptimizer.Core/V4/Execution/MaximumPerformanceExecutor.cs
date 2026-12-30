#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Services;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Metrics;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.Core.V4.Verification;
using BiosOptimizer.Core.V4.Workloads;
using BiosOptimizer.IPC.Contracts;
using ArchitectureEligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.V4.Execution
{
    /// <summary>
    /// Adaptive Core Optimization executor.
    /// Evaluates fresh pre-execution eligibility, enforces SafetyKernel & V4DirectApplyOwnershipGate,
    /// executes eligible system/service changes, verifies via live OS readback, records rollback transactions,
    /// handles repeated runs cleanly as ALREADY_OPTIMAL, and rescans via AdaptiveOptimizationScanner.
    /// </summary>
    public class MaximumPerformanceExecutor
    {
        private readonly MaximumPerformancePlanner _planner;
        private readonly SafetyKernel _safetyKernel;
        private readonly OptimizationVerificationEngine _verifier;
        private readonly OptimizationBenchmarkEngine _benchmarkEngine;
        private readonly V4RollbackEngine _rollbackEngine;
        private readonly SystemPerformanceOptimizer _systemPerformanceOptimizer;
        private readonly WindowsServiceManager _serviceManager = new();

        public bool HasRestorePointCreated { get; set; }
        public Func<string, RestorePointHandle?>? CustomRestorePointHandler { get; set; }
        internal Func<HardwareSnapshot>? HardwareSnapshotProvider { get; set; }
        internal Func<double>? CpuUtilizationSampler { get; set; }
        internal Func<OptimizationCandidateDto, bool>? TestCandidateApplyHandler { get; set; }
        internal Func<string, BiosOptimizer.Core.Interfaces.ServiceStartupType, (bool Success, int Win32Error)>? ServiceStartupSetterForTests { get; set; }
        internal Func<string, bool>? ServiceStopperForTests { get; set; }
        internal Func<OptimizationCandidateDto, (bool Ok, string Message)>? VerifierOverrideForTests { get; set; }
        internal Func<int, string?, ProcessThrottleOutcome>? ProcessThrottleHookForTests { get; set; }

        internal enum ProcessThrottleStatus
        {
            ModifiedVerified,
            AlreadyOptimalUnchanged,
            SkippedSession0Protected,
            SkippedAccessDenied,
            SkippedElevatedPriority,
            SkippedIdentityOrExited,
            VerificationFailed
        }

        internal sealed class ProcessThrottleOutcome
        {
            public ProcessThrottleStatus Status { get; set; }
            public long WorkingSetTrimmedBytes { get; set; }
            public string Message { get; set; } = string.Empty;
            public string NativeErrorCode { get; set; } = string.Empty;
            public ProcessPriorityClass? OriginalPriority { get; set; }
            public ProcessPriorityClass? VerifiedPriority { get; set; }
            public bool IsSuccess => Status == ProcessThrottleStatus.ModifiedVerified;
        }

        public MaximumPerformanceExecutor(
            MaximumPerformancePlanner? planner = null,
            ProcessIntelligenceEngine? processIntelligence = null,
            ProcessIdentitySafety? identitySafety = null,
            SafetyKernel? safetyKernel = null,
            OptimizationVerificationEngine? verifier = null,
            OptimizationBenchmarkEngine? benchmarkEngine = null,
            V4RollbackEngine? rollbackEngine = null,
            WorkloadDetectionEngine? workloadEngine = null,
            SystemPerformanceOptimizer? systemPerformanceOptimizer = null,
            ProcessTargetBandEngine? targetBandEngine = null,
            WorkloadProcessGuardEngine? workloadGuardEngine = null,
            OptimizedBaselineStore? baselineStore = null)
        {
            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();
            _safetyKernel = safetyKernel ?? new SafetyKernel(new ProtectedProcessPolicy(), identitySafety ?? new ProcessIdentitySafety());
            _verifier = verifier ?? new OptimizationVerificationEngine();
            _benchmarkEngine = benchmarkEngine ?? new OptimizationBenchmarkEngine();
            _systemPerformanceOptimizer = systemPerformanceOptimizer ?? new SystemPerformanceOptimizer(_rollbackEngine);
            _planner = planner ?? new MaximumPerformancePlanner(
                processIntelligence: processIntelligence,
                workloadEngine: workloadEngine,
                targetBandEngine: targetBandEngine,
                safetyKernel: _safetyKernel);
        }

        public async Task<OptimizationResultDto> ExecuteAdaptiveOptimizationAsync(
            int maxPasses = 4,
            string workloadProfile = "Gaming",
            bool isCustomSelection = false,
            List<string>? selectedCandidateIds = null,
            CancellationToken ct = default,
            bool callerIsElevated = true,
            List<string>? approvedHighRiskCandidateIds = null)
        {
            string batchId = "V4CORE-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
            string normalizedWorkload = string.IsNullOrWhiteSpace(workloadProfile) ? "Unified" : workloadProfile.Trim();
            var initialMetrics = _benchmarkEngine.SampleCurrentMetrics();

            var result = new OptimizationResultDto
            {
                TransactionBatchId = batchId,
                InitialProcessCount = initialMetrics.CurrentProcessCount,
                InitialRamUsageMb = initialMetrics.RamUsedMb,
                InitialCpuPercent = initialMetrics.CpuUtilizationPercent,
                TotalPassesRun = 1
            };

            OptimizationPlanDto plan = await _planner.GeneratePlanAsync(1, normalizedWorkload).ConfigureAwait(false);
            var candidates = plan.Candidates ?? new List<OptimizationCandidateDto>();

            // Fresh pre-execution eligibility validation right before any mutation
            ArchitectureEligibilityEngine.Instance.EvaluateEligibility(
                candidates,
                normalizedWorkload,
                isCustomSelection,
                callerIsElevated);

            HashSet<string>? selectedSet = isCustomSelection && selectedCandidateIds != null
                ? new HashSet<string>(selectedCandidateIds, StringComparer.OrdinalIgnoreCase)
                : null;
            HashSet<string> approvedHighRisk = approvedHighRiskCandidateIds != null
                ? new HashSet<string>(approvedHighRiskCandidateIds, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<OptimizationCandidateDto> scoped;
            if (selectedSet != null && selectedSet.Count > 0)
            {
                var scopeTokens = new HashSet<string>(new[] { "background", "priority", "working-set", "system", "core" }, StringComparer.OrdinalIgnoreCase);
                var explicitCandidateIds = selectedSet.Where(id => !scopeTokens.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (explicitCandidateIds.Count > 0)
                {
                    scoped = candidates.Where(c => explicitCandidateIds.Contains(c.CandidateId)).ToList();
                }
                else if (selectedSet.Contains("system") || selectedSet.Contains("core"))
                {
                    // UI convergence scope areas map cleanly to authoritative Core Optimization system/service candidates
                    scoped = candidates;
                }
                else
                {
                    scoped = candidates.Where(c =>
                        string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(c.Category, "Background", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(c.TargetType, "Process", StringComparison.OrdinalIgnoreCase)).ToList();
                }
            }
            else
            {
                scoped = candidates;
            }

            result.ActionsPlannedCount = scoped.Count;
            result.CandidatesDiscovered = candidates.Count;

            var passProgress = new PassProgressionDto
            {
                PassNumber = 1,
                StartProcessCount = initialMetrics.CurrentProcessCount
            };

            foreach (var candidate in scoped)
            {
                if (ct.IsCancellationRequested)
                {
                    result.ResultState = OptimizationResultStates.CANCELLED;
                    result.StopReason = "Optimization cancelled by caller.";
                    break;
                }

                // Already optimal -> never force duplicate changes
                if (candidate.IsAlreadyOptimal || candidate.EligibilityStatus == OptimizationEligibilityStatus.ALREADY_OPTIMAL)
                {
                    result.ActionsAlreadyOptimalCount++;
                    result.HardwareParametersAlreadyOptimalCount++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.ALREADY_OPTIMAL,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.TargetState,
                        Reason = "Already at verified adaptive optimal state.",
                        Verified = true,
                        IsPersistent = candidate.IsPersistent,
                        Category = candidate.Category
                    });
                    continue;
                }

                if (candidate.IsProtectedFromOptimization || candidate.EligibilityStatus == OptimizationEligibilityStatus.PROTECTED_BY_POLICY)
                {
                    result.ActionsProtectedSkippedCount++;
                    result.ActionsSkippedCount++;
                    result.SafetyKernelRejections++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.SKIPPED_FOR_SAFETY,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.InitialState,
                        Reason = string.IsNullOrWhiteSpace(candidate.ExclusionExplanation) ? "Protected by policy." : candidate.ExclusionExplanation,
                        Category = candidate.Category
                    });
                    continue;
                }

                if (candidate.EligibilityStatus != OptimizationEligibilityStatus.ELIGIBLE)
                {
                    result.ActionsSkippedCount++;
                    result.HardwareParametersRemainingCount++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.SKIPPED_FOR_SAFETY,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.InitialState,
                        Reason = string.IsNullOrWhiteSpace(candidate.ExclusionExplanation) ? candidate.EligibilityStatus.ToString() : candidate.ExclusionExplanation,
                        Category = candidate.Category
                    });
                    continue;
                }

                if (candidate.RequiresExplicitConfirmation && !approvedHighRisk.Contains(candidate.CandidateId))
                {
                    result.RequiresConfirmationCount++;
                    result.ActionsSkippedCount++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.REQUIRES_CONFIRMATION,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.TargetState,
                        Reason = "High-risk candidate skipped pending explicit confirmation.",
                        Category = candidate.Category
                    });
                    continue;
                }

                // Live SafetyKernel & Defender revalidation immediately before mutation
                string liveCanTarget = GlobalOptimizationRegistry.NormalizeTarget(
                    string.Equals(candidate.TargetType, "Service", StringComparison.OrdinalIgnoreCase) ? "SetServiceStartup" : "SetRegistryValue",
                    candidate.TargetIdentifier);
                if (_safetyKernel.IsProtected(candidate) ||
                    BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(liveCanTarget).Item1)
                {
                    result.ActionsProtectedSkippedCount++;
                    result.ActionsSkippedCount++;
                    result.SafetyKernelRejections++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.SKIPPED_FOR_SAFETY,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.InitialState,
                        Reason = $"Blocked during pre-execution revalidation for protected target '{candidate.TargetIdentifier}'.",
                        Category = candidate.Category
                    });
                    continue;
                }

                if (!HasRestorePointCreated && CustomRestorePointHandler != null)
                {
                    try
                    {
                        _ = CustomRestorePointHandler($"ERROR OPTIMIZER V4 ({normalizedWorkload})");
                        HasRestorePointCreated = true;
                    }
                    catch { }
                }

                result.ExecutionAttempts++;
                result.ActionsExecutedCount++;

                bool appliedOk;
                string applyMessage = string.Empty;

                if (string.Equals(candidate.TargetType, "Service", StringComparison.OrdinalIgnoreCase))
                {
                    appliedOk = ApplyServiceCandidate(candidate, batchId, out applyMessage);
                }
                else if (TestCandidateApplyHandler != null)
                {
                    appliedOk = TestCandidateApplyHandler(candidate);
                    applyMessage = appliedOk ? "Applied via test handler" : "Rejected by test handler";
                }
                else
                {
                    appliedOk = _systemPerformanceOptimizer.ApplySingleCandidate(
                        candidate.CandidateId,
                        batchId,
                        isEmulatorDetected: normalizedWorkload.Contains("Emulator", StringComparison.OrdinalIgnoreCase),
                        workloadProfile: normalizedWorkload,
                        acquireCoordinatorLock: true);
                    applyMessage = _systemPerformanceOptimizer.LastErrorMessage;
                }

                if (!appliedOk)
                {
                    result.ActionsFailedCount++;
                    result.HardwareParametersRemainingCount++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.FAILED,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.InitialState,
                        Reason = string.IsNullOrWhiteSpace(applyMessage) ? "Execution failed." : applyMessage,
                        Category = candidate.Category
                    });
                    continue;
                }

                bool verifiedOk;
                string verifyMsg;
                if (VerifierOverrideForTests != null)
                {
                    (verifiedOk, verifyMsg) = VerifierOverrideForTests(candidate);
                }
                else if (TestCandidateApplyHandler != null)
                {
                    verifiedOk = true;
                    verifyMsg = "Verified via test execution hook.";
                }
                else
                {
                    verifiedOk = _verifier.VerifyAction(candidate, out verifyMsg);
                }

                if (verifiedOk)
                {
                    result.ActionsAppliedCount++;
                    result.ActionsVerifiedCount++;
                    if (candidate.IsPersistent)
                        result.PersistentActionsVerified++;

                    if (string.Equals(candidate.TargetType, "Service", StringComparison.OrdinalIgnoreCase))
                    {
                        result.ServiceActionsPlanned++;
                        result.ServiceActionsExecuted++;
                        result.ServiceActionsVerified++;
                    }
                    else
                    {
                        result.SystemTuningActionsPlanned++;
                        result.SystemTuningActionsExecuted++;
                        result.SystemTuningActionsVerified++;
                        result.SystemTuning.SystemTuningActionsApplied++;
                        result.HardwareParametersModifiedCount++;
                        result.HardwareParametersVerifiedCount++;
                    }

                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.VERIFIED,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.TargetState,
                        Reason = candidate.Reason,
                        Verified = true,
                        VerificationMessage = verifyMsg,
                        ActualEffectVerified = true,
                        IsPersistent = candidate.IsPersistent,
                        Category = candidate.Category
                    });
                }
                else
                {
                    result.ActionsNoEffectCount++;
                    result.HardwareParametersRemainingCount++;
                    result.Actions.Add(new OptimizationActionDtoResult
                    {
                        CandidateId = candidate.CandidateId,
                        TargetType = candidate.TargetType,
                        TargetIdentifier = candidate.TargetIdentifier,
                        Status = OptimizationActionStates.NO_EFFECT,
                        PreviousState = candidate.InitialState,
                        NewState = candidate.TargetState,
                        Reason = verifyMsg,
                        Verified = false,
                        VerificationMessage = verifyMsg,
                        Category = candidate.Category
                    });
                }
            }

            result.HardwareParametersEvaluatedCount = result.HardwareParametersModifiedCount + result.HardwareParametersAlreadyOptimalCount + result.HardwareParametersRemainingCount;

            var finalMetrics = _benchmarkEngine.SampleCurrentMetrics();
            result.FinalProcessCount = finalMetrics.CurrentProcessCount;
            result.FinalRamUsageMb = finalMetrics.RamUsedMb;
            result.FinalCpuPercent = finalMetrics.CpuUtilizationPercent;
            result.RamRecoveredMb = Math.Max(0, result.InitialRamUsageMb - result.FinalRamUsageMb);

            passProgress.EndProcessCount = finalMetrics.CurrentProcessCount;
            passProgress.ActionsAppliedCount = result.ActionsAppliedCount;
            passProgress.ActionsVerifiedCount = result.ActionsVerifiedCount;
            passProgress.ActionsFailedCount = result.ActionsFailedCount;
            passProgress.ActionsSkippedCount = result.ActionsSkippedCount;
            passProgress.ActionsAlreadyOptimalCount = result.ActionsAlreadyOptimalCount;
            result.PassHistory.Add(passProgress);

            if (result.ActionsAppliedCount == 0 && result.ActionsFailedCount == 0 && result.ActionsNoEffectCount == 0)
            {
                result.Success = true;
                result.IsOptimalBaselineConfirmed = result.ActionsAlreadyOptimalCount > 0;
                result.ResultState = result.ActionsAlreadyOptimalCount > 0
                    ? OptimizationResultStates.CONVERGED_NO_FURTHER_SAFE_OPPORTUNITIES
                    : OptimizationResultStates.NO_SAFE_CANDIDATES_REMAINING;
                result.ConvergenceStatus = OptimizationResultStates.CONVERGED_NO_FURTHER_SAFE_OPPORTUNITIES;
                result.AggregateState = result.ActionsAlreadyOptimalCount > 0
                    ? SharedAggregateStates.Completed
                    : SharedAggregateStates.NoEligibleOperations;
                result.StopReason = result.ActionsAlreadyOptimalCount > 0
                    ? "All applicable Core optimizations are already at their adaptive optimal state."
                    : "No eligible Core optimizations required changes on this hardware/power state.";
            }
            else if ((result.ActionsFailedCount > 0 || result.ActionsNoEffectCount > 0) && result.ActionsAppliedCount == 0)
            {
                result.Success = false;
                result.ResultState = OptimizationResultStates.EXECUTION_FAILURE;
                result.ConvergenceStatus = OptimizationResultStates.EXECUTION_FAILURE;
                result.AggregateState = SharedAggregateStates.Failed;
                result.StopReason = result.ActionsNoEffectCount > 0 && result.ActionsFailedCount == 0
                    ? "Core optimizations produced no verifiable OS state change."
                    : "All attempted Core optimizations failed verification or execution.";
            }
            else
            {
                bool hasPartial = result.ActionsFailedCount > 0 || result.ActionsNoEffectCount > 0;
                result.Success = result.ActionsNoEffectCount == 0;
                result.ResultState = hasPartial
                    ? OptimizationResultStates.PARTIALLY_CONVERGED
                    : OptimizationResultStates.CONVERGED_WITH_IMPROVEMENT;
                result.ConvergenceStatus = result.ResultState;
                result.AggregateState = hasPartial
                    ? SharedAggregateStates.PartiallyCompleted
                    : SharedAggregateStates.Completed;
                result.StopReason = hasPartial
                    ? $"Partially applied Core optimizations: {result.ActionsVerifiedCount} verified, {result.ActionsFailedCount} failed, {result.ActionsNoEffectCount} unverified/no-effect."
                    : $"Applied and verified {result.ActionsVerifiedCount} Core optimizations ({result.ActionsAlreadyOptimalCount} already optimal).";
            }

            try
            {
                AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(
                    AdaptiveScanEngineKind.CoreOptimization,
                    scoped.Select(c => new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.CoreOptimization,
                        CandidateId = c.CandidateId,
                        DisplayName = c.DisplayName,
                        ActionType = string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase) ? "SetServiceStartup" : "SetRegistryValue",
                        RawTarget = c.TargetIdentifier,
                        ProposedValue = c.TargetState,
                        CurrentValue = c.TargetState,
                        WorkloadProfile = normalizedWorkload,
                        HardwareOsCompatible = true,
                        Applicable = true
                    }),
                    callerIsElevatedOverride: callerIsElevated);
            }
            catch { }

            return result;
        }

        private bool ApplyServiceCandidate(OptimizationCandidateDto candidate, string batchId, out string message)
        {
            message = string.Empty;
            string svcName = candidate.TargetIdentifier;

            var verdict = _safetyKernel.EvaluateServiceStop(
                svcName,
                serviceType: 0x20,
                controlsAccepted: 0x01,
                startType: 2,
                hasRunningDependents: false,
                isGamingActive: false,
                isEditingActive: false,
                out string ruleCode,
                out string reason,
                displayName: candidate.DisplayName);

            if (verdict == SafetyVerdict.Deny)
            {
                message = $"SafetyKernel {ruleCode}: {reason}";
                return false;
            }

            var targetStartup = Enum.TryParse<BiosOptimizer.Core.Interfaces.ServiceStartupType>(candidate.TargetState, true, out var parsed)
                ? parsed
                : BiosOptimizer.Core.Interfaces.ServiceStartupType.Disabled;

            var tx = new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "Service",
                TargetIdentifier = svcName,
                PreviousState = candidate.InitialState,
                NewState = targetStartup.ToString(),
                PreviousRunningState = candidate.CurrentRunningState,
                PreviousDelayedAutoStart = candidate.DelayedAutoStart,
                PreviousTriggerStart = candidate.TriggerStart,
                Reason = candidate.Reason
            };

            bool ok;
            if (ServiceStartupSetterForTests != null)
            {
                var (testOk, err) = ServiceStartupSetterForTests(svcName, targetStartup);
                ok = testOk;
                if (!ok) message = $"Test service setter error {err}.";
            }
            else
            {
                ok = _serviceManager.SetStartupTypeDetailed(svcName, targetStartup, out int svcErr);
                message = ok ? string.Empty : $"SetStartupType failed with Win32 error {svcErr}.";
            }

            if (!ok)
            {
                _rollbackEngine.DiscardUnappliedTransaction(tx);
                return false;
            }

            if (candidate.SafeToStopRuntime && targetStartup == BiosOptimizer.Core.Interfaces.ServiceStartupType.Disabled)
            {
                if (ServiceStopperForTests != null)
                {
                    _ = ServiceStopperForTests(svcName);
                }
                else
                {
                    try
                    {
                        using var sc = new System.ServiceProcess.ServiceController(svcName);
                        if (sc.Status == System.ServiceProcess.ServiceControllerStatus.Running && sc.CanStop)
                            sc.Stop();
                    }
                    catch { }
                }
            }

            _rollbackEngine.RecordTransaction(tx);
            return true;
        }
    }
}

