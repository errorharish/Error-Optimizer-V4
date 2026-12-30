#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.V4.Safety;

namespace BiosOptimizer.Core.V4.Architecture
{
    public enum PreflightRunState
    {
        Ready,
        AlreadyOptimal,
        NoApplicableActions,
        Blocked
    }

    public sealed class PreflightCandidateRequest
    {
        public string CandidateId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ActionType { get; init; } = "SetRegistryValue";
        public string RawTarget { get; init; } = string.Empty;
        public string ProposedValue { get; init; } = string.Empty;
        public bool IsSelected { get; init; } = true;
        public bool IsApplicable { get; init; } = true;
        public bool IsAlreadyOptimal { get; init; }
        public bool RequiresAdmin { get; init; }
        public bool DependenciesMet { get; init; } = true;
        public bool HasExecutionHandler { get; init; } = true;
        public bool SupportsBackup { get; init; } = true;
        public bool SupportsReadback { get; init; } = true;
        public string? IneligibleReason { get; init; }
    }

    public sealed class PreflightBlockDetail
    {
        public string CandidateId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Gate { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class EnginePreflightResult
    {
        public string EngineCategory { get; init; } = string.Empty;
        public PreflightRunState RunState { get; init; } = PreflightRunState.NoApplicableActions;
        public bool CanRun => RunState == PreflightRunState.Ready;
        public string StatusBadge => RunState switch
        {
            PreflightRunState.Ready => "READY",
            PreflightRunState.AlreadyOptimal => "ALREADY OPTIMAL",
            PreflightRunState.Blocked => "PREFLIGHT BLOCKED",
            _ => "NO APPLICABLE ACTIONS"
        };
        public string SummaryMessage { get; init; } = string.Empty;
        public int ApplicableSelectedCount { get; init; }
        public int AlreadyOptimalCount { get; init; }
        public List<PreflightBlockDetail> BlockedCandidates { get; init; } = new();
    }

    /// <summary>
    /// Strict Pre-Run Preflight Gate shared across ERROR OPTIMIZER V4 engines.
    /// Ensures Run is blocked unless EVERY selected applicable candidate has a valid handler,
    /// authoritative ownership, required privileges, safety approval, unlocked target lease,
    /// backup support, and OS readback capability.
    /// </summary>
    public static class EnginePreflightValidator
    {
        /// <summary>
        /// Evaluates a single candidate against all mandatory pre-execution qualification gates:
        /// applicability, execution handler, ownership, elevation, dependencies, SafetyKernel/HardProtect/Defender,
        /// and backup + readback capability.
        /// </summary>
        public static PreflightBlockDetail? ValidateCandidate(
            string engineCategory,
            PreflightCandidateRequest c,
            bool callerIsElevated,
            bool enforceOwnership = true)
        {
            if (c == null)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = string.Empty,
                    DisplayName = "Unknown",
                    Gate = "Eligibility",
                    Reason = "Candidate definition is null."
                };
            }

            if (!c.IsApplicable)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "Eligibility",
                    Reason = string.IsNullOrWhiteSpace(c.IneligibleReason)
                        ? $"Candidate '{c.DisplayName}' is not applicable to current hardware/OS."
                        : c.IneligibleReason!
                };
            }

            if (!c.HasExecutionHandler)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "ExecutionHandler",
                    Reason = $"No execution handler registered for '{c.ActionType}' ({c.CandidateId})."
                };
            }

            string rawTarget = string.IsNullOrWhiteSpace(c.RawTarget) ? c.CandidateId : c.RawTarget;
            string canTarget = GlobalOptimizationRegistry.NormalizeTarget(c.ActionType, rawTarget);

            if (enforceOwnership && !GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, engineCategory))
            {
                string owner = GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canTarget);
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "Ownership",
                    Reason = $"Target '{canTarget}' is owned by '{owner}', not '{engineCategory}'."
                };
            }

            if (c.RequiresAdmin && !callerIsElevated)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "Elevation",
                    Reason = $"Administrator elevation required for '{c.DisplayName}'."
                };
            }

            if (!c.DependenciesMet)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "Dependencies",
                    Reason = string.IsNullOrWhiteSpace(c.IneligibleReason)
                        ? $"Prerequisites or dependencies not satisfied for '{c.DisplayName}'."
                        : c.IneligibleReason!
                };
            }

            if (SafetyKernel.Instance.IsProtected(c.ActionType, rawTarget, c.DisplayName))
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "SafetyKernel",
                    Reason = $"SafetyKernel blocked modification of protected target '{rawTarget}'."
                };
            }

            var (defenderBlocked, defenderReason) = BiosOptimizer.Core.V4.Recommendations.OptimizationSettingOwnership.Instance.EvaluateDefenderProtection(canTarget);
            if (defenderBlocked)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "SafetyKernel",
                    Reason = string.IsNullOrWhiteSpace(defenderReason) ? $"Target '{canTarget}' is protected by Defender policy." : defenderReason
                };
            }

            if (HardProtectRegistry.IsRegressiveRegistryWrite(canTarget, c.ProposedValue, out string safetyReason))
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "SafetyKernel",
                    Reason = safetyReason
                };
            }

            if (!c.SupportsBackup || !c.SupportsReadback)
            {
                return new PreflightBlockDetail
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    Gate = "BackupAndReadback",
                    Reason = $"Candidate '{c.DisplayName}' lacks required backup or OS readback verification support."
                };
            }

            return null;
        }

        /// <summary>
        /// Evaluates every selected applicable candidate independently so invalid or blocked items
        /// are cleanly excluded BEFORE execution without aborting valid sibling items.
        /// </summary>
        public static (HashSet<string> QualifiedIds, List<PreflightBlockDetail> BlockedDetails) PartitionQualified(
            string engineCategory,
            IEnumerable<PreflightCandidateRequest> candidates,
            bool callerIsElevated,
            bool enforceOwnership = true)
        {
            var qualified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var blocked = new List<PreflightBlockDetail>();

            foreach (var c in candidates ?? Enumerable.Empty<PreflightCandidateRequest>())
            {
                if (!c.IsSelected || c.IsAlreadyOptimal)
                    continue;

                var block = ValidateCandidate(engineCategory, c, callerIsElevated, enforceOwnership);
                if (block != null)
                    blocked.Add(block);
                else if (!string.IsNullOrWhiteSpace(c.CandidateId))
                    qualified.Add(c.CandidateId);
            }

            return (qualified, blocked);
        }

        public static EnginePreflightResult Evaluate(
            string engineCategory,
            IEnumerable<PreflightCandidateRequest> candidates,
            bool callerIsElevated,
            bool enforceOwnership = true)
        {
            var all = candidates?.ToList() ?? new List<PreflightCandidateRequest>();
            int optimalCount = all.Count(c => c.IsAlreadyOptimal);

            var selectedApplicable = all.Where(c => c.IsSelected && c.IsApplicable && !c.IsAlreadyOptimal).ToList();
            if (selectedApplicable.Count == 0)
            {
                bool hasOptimal = optimalCount > 0;
                return new EnginePreflightResult
                {
                    EngineCategory = engineCategory,
                    RunState = hasOptimal ? PreflightRunState.AlreadyOptimal : PreflightRunState.NoApplicableActions,
                    ApplicableSelectedCount = 0,
                    AlreadyOptimalCount = optimalCount,
                    SummaryMessage = hasOptimal
                        ? $"ALREADY OPTIMAL — all {optimalCount} applicable operation(s) already verified."
                        : "NO APPLICABLE ACTIONS — no eligible candidates selected for execution."
                };
            }

            var blocked = new List<PreflightBlockDetail>();
            foreach (var c in selectedApplicable)
            {
                var detail = ValidateCandidate(engineCategory, c, callerIsElevated, enforceOwnership);
                if (detail != null)
                    blocked.Add(detail);
            }

            if (blocked.Count > 0)
            {
                return new EnginePreflightResult
                {
                    EngineCategory = engineCategory,
                    RunState = PreflightRunState.Blocked,
                    ApplicableSelectedCount = selectedApplicable.Count,
                    AlreadyOptimalCount = optimalCount,
                    BlockedCandidates = blocked,
                    SummaryMessage = $"Preflight blocked {blocked.Count} of {selectedApplicable.Count} selected candidate(s): {blocked[0].Reason}"
                };
            }

            return new EnginePreflightResult
            {
                EngineCategory = engineCategory,
                RunState = PreflightRunState.Ready,
                ApplicableSelectedCount = selectedApplicable.Count,
                AlreadyOptimalCount = optimalCount,
                SummaryMessage = $"Preflight passed for all {selectedApplicable.Count} applicable selected candidate(s)."
            };
        }
    }
}
