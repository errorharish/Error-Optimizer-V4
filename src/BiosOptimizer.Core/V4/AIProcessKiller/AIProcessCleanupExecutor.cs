#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Executes approved third-party cleanup candidates sequentially under target execution leases,
    /// performs fresh preflight revalidation immediately before each mutation, verifies actual OS
    /// post-state via ProcessStateVerifier, and records execution & rollback metadata cleanly.
    /// </summary>
    public sealed class AIProcessCleanupExecutor
    {
        private readonly CleanupPreflightValidator _preflight;
        private readonly AdaptiveCleanupPlanner _planner;
        private readonly IProcessSystemControl _systemControl;
        private readonly ProcessStateVerifier _verifier;
        private readonly AIProcessOptimizationLogger _logger;
        private readonly V4RollbackEngine _rollbackEngine;

        public AIProcessCleanupExecutor(
            CleanupPreflightValidator preflight,
            AdaptiveCleanupPlanner planner,
            IProcessSystemControl? systemControl = null,
            ProcessStateVerifier? verifier = null,
            AIProcessOptimizationLogger? logger = null,
            V4RollbackEngine? rollbackEngine = null)
        {
            _preflight = preflight ?? throw new ArgumentNullException(nameof(preflight));
            _planner = planner ?? throw new ArgumentNullException(nameof(planner));
            _systemControl = systemControl ?? WindowsProcessSystemControl.Default;
            _verifier = verifier ?? new ProcessStateVerifier(_systemControl);
            _logger = logger ?? new AIProcessOptimizationLogger();
            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();
        }

        public (List<PreflightValidationDecision> Decisions, List<CleanupExecutionOutcome> Outcomes) ExecuteCandidates(
            IReadOnlyList<CleanupCandidateRecord> candidates,
            string runId,
            bool requireEngineEnabled = true)
        {
            var decisions = new List<PreflightValidationDecision>();
            var outcomes = new List<CleanupExecutionOutcome>();
            if (candidates == null || candidates.Count == 0)
                return (decisions, outcomes);

            foreach (var cand in candidates)
            {
                // Revalidate fresh live dependencies, session ownership, and SafetyKernel immediately before EACH action
                var decision = _preflight.ValidateFresh(cand, freshPlan: null, requireEngineEnabled);
                decisions.Add(decision);

                if (!decision.Allowed)
                {
                    var blockedOutcome = new CleanupExecutionOutcome
                    {
                        ComponentKey = cand.ComponentKey,
                        Kind = cand.Kind,
                        Name = cand.Name,
                        ProcessId = cand.ProcessId,
                        Action = cand.Kind == ComponentKind.Process ? "TerminateProcess" : "StopService",
                        Disposition = decision.BlockingGate.Contains("Drift", StringComparison.OrdinalIgnoreCase)
                            ? ComponentDisposition.SkippedDrift
                            : ComponentDisposition.PreflightBlocked,
                        Executed = false,
                        Verified = false,
                        BeforeState = "Running",
                        AfterState = "Unchanged",
                        NativeStatus = decision.BlockingGate,
                        Message = decision.Reason,
                        TimestampUtc = DateTime.UtcNow
                    };
                    outcomes.Add(blockedOutcome);
                    _logger.Log("Preflight", cand.Name, blockedOutcome.Disposition.ToString(), decision.Reason, decision.BlockingGate);
                    continue;
                }

                string lockKey = cand.Kind == ComponentKind.Process
                    ? $"PROC:{cand.Name.ToUpperInvariant()}:{cand.ProcessId}"
                    : GlobalOptimizationRegistry.NormalizeTarget("Service", cand.ServiceName);

                using var lease = TargetExecutionCoordinator.Instance.TryAcquire(lockKey, TimeSpan.FromSeconds(5));
                if (lease == null)
                {
                    var lockOutcome = new CleanupExecutionOutcome
                    {
                        ComponentKey = cand.ComponentKey,
                        Kind = cand.Kind,
                        Name = cand.Name,
                        ProcessId = cand.ProcessId,
                        Action = cand.Kind == ComponentKind.Process ? "TerminateProcess" : "StopService",
                        Disposition = ComponentDisposition.PreflightBlocked,
                        Executed = false,
                        Verified = false,
                        BeforeState = "Running",
                        AfterState = "Unchanged",
                        NativeStatus = "LOCK_TIMEOUT",
                        Message = $"Concurrent target lock active on '{cand.Name}'; cleanup skipped safely.",
                        TimestampUtc = DateTime.UtcNow
                    };
                    outcomes.Add(lockOutcome);
                    _logger.Log("Preflight", cand.Name, "Locked", lockOutcome.Message);
                    continue;
                }

                bool terminated;
                string nativeStatus;
                StateVerificationResult verification;

                if (cand.Kind == ComponentKind.Process)
                {
                    terminated = _systemControl.TerminateProcess(cand.ProcessId, out nativeStatus);
                    verification = terminated
                        ? _verifier.VerifyProcessTerminated(cand.ProcessId, cand.StartTimeUtc, cand.Name)
                        : new StateVerificationResult(false, "StillRunning", $"Process termination returned '{nativeStatus}'.");
                }
                else
                {
                    try
                    {
                        _rollbackEngine.RecordTransaction(new V4TransactionRecord
                        {
                            BatchId = runId,
                            TargetType = "Service",
                            TargetIdentifier = cand.ServiceName,
                            PreviousState = cand.SourceComponent?.StartupType.ToString() ?? "Unknown",
                            NewState = "Stopped",
                            PreviousRunningState = "Running",
                            Reason = cand.Reason
                        });
                    }
                    catch { }

                    terminated = _systemControl.StopService(cand.ServiceName, out nativeStatus);
                    verification = terminated
                        ? _verifier.VerifyServiceStopped(cand.ServiceName)
                        : new StateVerificationResult(false, "Running", $"SCM Stop returned '{nativeStatus}'.");
                }

                // Only enter duplicate suppression cooldown after verified cleanup success so transient failures remain retryable
                if (verification.Verified)
                {
                    _preflight.RecordCleanupAttempt(cand.ComponentKey);
                }

                var finalOutcome = new CleanupExecutionOutcome
                {
                    ComponentKey = cand.ComponentKey,
                    Kind = cand.Kind,
                    Name = cand.Name,
                    ProcessId = cand.ProcessId,
                    Action = cand.Kind == ComponentKind.Process ? "TerminateProcess" : "StopService",
                    Disposition = verification.Verified ? ComponentDisposition.Cleaned : ComponentDisposition.Failed,
                    Executed = true,
                    Verified = verification.Verified,
                    BeforeState = "Running",
                    AfterState = verification.ObservedAfterState,
                    NativeStatus = nativeStatus,
                    Message = verification.Detail,
                    TimestampUtc = DateTime.UtcNow
                };
                outcomes.Add(finalOutcome);
                _logger.Log(
                    "Cleanup",
                    cand.Name,
                    verification.Verified ? "VerifiedCleaned" : "Failed",
                    verification.Detail,
                    $"Action={finalOutcome.Action}; Native={nativeStatus}");
            }

            return (decisions, outcomes);
        }
    }
}
