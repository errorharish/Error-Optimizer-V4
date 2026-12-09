#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;

namespace BiosOptimizer.Core.V4.Apex
{
    public delegate bool BackupInitializationDelegate(string batchId, out string errorMessage);

    /// <summary>
    /// Authoritative Execution, Read-Back Verification, Backup Failure Gate, & Rollback Engine for APEX.
    /// Executes ONLY eligible deduplicated items, enforces real read-back verification (marking
    /// unconfirmed writes as UNVERIFIED rather than SUCCESS), handles partial failures, and integrates
    /// BackupManager + V4RollbackEngine + GlobalAppliedStateManager.
    /// </summary>
    public sealed class ApexOptimizationExecutor
    {
        private static readonly Lazy<ApexOptimizationExecutor> _instance = new(() => new ApexOptimizationExecutor());
        public static ApexOptimizationExecutor Instance => _instance.Value;

        private readonly ApexEligibilityEvaluator _evaluator = new();
        private readonly V4RollbackEngine _rollbackEngine = new();

        public async Task<ApexExecutionResultDto> ExecuteAsync(
            ApexExecutionOptions? options = null,
            CancellationToken ct = default,
            Action<int, string>? progress = null,
            Action<ApexProgressDto>? detailedProgress = null,
            IProfileRepository? repoOverride = null,
            IActionRegistry? registryOverride = null,
            ApexHardwareProfileDto? hardwareOverride = null,
            BackupInitializationDelegate? backupInitOverride = null)
        {
            options ??= new ApexExecutionOptions();
            string normalizedProfile = ApexCatalogBuilder.NormalizeProfileName(options.Profile);
            string batchId = $"APEX_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
            var result = new ApexExecutionResultDto
            {
                StartedAtUtc = DateTime.UtcNow,
                SelectedProfile = normalizedProfile,
                BackupBatchId = batchId
            };

            void Emit(int pct, string stage, string status, string op, int done, int total)
            {
                int clamped = Math.Clamp(pct, 0, 100);
                try { progress?.Invoke(clamped, status); } catch { }
                try
                {
                    detailedProgress?.Invoke(new ApexProgressDto
                    {
                        Percent = clamped,
                        StageName = stage,
                        Status = status,
                        CurrentOperation = op,
                        CompletedCount = done,
                        RemainingCount = Math.Max(0, total - done),
                        TotalCount = total,
                        SucceededCount = result.ActionsVerified,
                        FailedCount = result.ActionsFailed,
                        SkippedCount = result.ActionsSkipped + result.ActionsAlreadyOptimal + result.ActionsProtected,
                        AlreadyOptimalCount = result.ActionsAlreadyOptimal,
                        ProtectedCount = result.ActionsProtected,
                        UnverifiedCount = result.ActionsUnverified
                    });
                }
                catch { }
            }

            void Log(int stage, string name, string msg, string level = "Info") =>
                result.ExecutionLogs.Add(new ApexStepLogDto { Stage = stage, StageName = name, Message = msg, Level = level });

            try
            {
                Emit(5, "ANALYZING", $"Evaluating APEX ({normalizedProfile}) profile eligibility against live Windows state...", "Profile Eligibility", 0, 0);
                bool isLiveHost = hardwareOverride == null;
                var hw = hardwareOverride ?? await ApexHardwareProfiler.Instance.CaptureProfileAsync().ConfigureAwait(false);
                var env = ApexRuntimeServices.BuildEnvironmentContext(hw, isLiveHost);
                var plan = await _evaluator.GeneratePlanAsync(options, repoOverride, registryOverride, hw).ConfigureAwait(false);
                var registry = registryOverride ?? ApexRuntimeServices.GetActionRegistry();
                var safety = ApexSafetyValidator.Instance;

                // Resolve candidates requested by user (Custom vs All Eligible)
                List<ApexCandidateDto> requested;
                if (options.IsCustomSelection && options.SelectedCandidateIds != null)
                {
                    var reqSet = new HashSet<string>(options.SelectedCandidateIds, StringComparer.OrdinalIgnoreCase);
                    requested = plan.Candidates.Where(c => reqSet.Contains(c.CandidateId)).ToList();
                }
                else
                {
                    requested = plan.Candidates.ToList();
                }

                // Partition actionable vs non-actionable (Already Optimal, Protected, Unsupported, Ineligible)
                var toExecute = new List<ApexCandidateDto>();
                var seenCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenNormalizedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var c in requested)
                {
                    if (!seenCanonical.Add(c.CanonicalKey)) continue;
                    string normTargetKey = $"{c.ActionType}|{GlobalOptimizationRegistry.NormalizeTarget(c.ActionType, c.Target)}";
                    if (!seenNormalizedTargets.Add(normTargetKey)) continue;

                    if (c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized)
                    {
                        result.ActionsAlreadyOptimal++;
                        result.Operations.Add(new ApexOperationOutcomeDto
                        {
                            Id = c.CandidateId,
                            Title = c.DisplayName,
                            Category = c.CategoryName,
                            OriginProfile = c.OriginProfile,
                            ActionType = c.ActionType,
                            Target = c.Target,
                            Status = "already_optimized",
                            CanonicalStatus = "ALREADY_OPTIMIZED",
                            Outcome = "Already Optimized",
                            AlreadyOptimized = true,
                            Succeeded = true,
                            Verified = false,
                            BeforeValue = c.CurrentValue,
                            AfterValue = c.CurrentValue,
                            Verification = "Already in optimal state",
                            Reason = c.ExclusionExplanation
                        });
                        continue;
                    }

                    if (c.IsProtected || c.EligibilityStatus == ApexEligibilityStates.BlockedBySafety)
                    {
                        result.ActionsProtected++;
                        result.Operations.Add(new ApexOperationOutcomeDto
                        {
                            Id = c.CandidateId,
                            Title = c.DisplayName,
                            Category = c.CategoryName,
                            OriginProfile = c.OriginProfile,
                            ActionType = c.ActionType,
                            Target = c.Target,
                            Status = "protected",
                            CanonicalStatus = "PROTECTED",
                            Outcome = "Protected",
                            Reason = c.ExclusionExplanation,
                            SkippedReason = c.ExclusionExplanation
                        });
                        continue;
                    }

                    if (!c.IsEligible)
                    {
                        bool isUnsup = c.EligibilityStatus == ApexEligibilityStates.Unsupported;
                        result.ActionsSkipped++;
                        result.Operations.Add(new ApexOperationOutcomeDto
                        {
                            Id = c.CandidateId,
                            Title = c.DisplayName,
                            Category = c.CategoryName,
                            OriginProfile = c.OriginProfile,
                            ActionType = c.ActionType,
                            Target = c.Target,
                            Status = isUnsup ? "unsupported" : "skipped",
                            CanonicalStatus = isUnsup ? "UNSUPPORTED" : c.EligibilityStatus,
                            Outcome = isUnsup ? "Unsupported" : "Skipped",
                            Reason = c.ExclusionExplanation,
                            SkippedReason = c.ExclusionExplanation
                        });
                        continue;
                    }

                    // High-risk Windows Update Persistent Control is opt-in only — never execute implicitly during global "All Eligible" runs unless confirmed
                    if (!options.IsCustomSelection &&
                        !options.WindowsUpdateConfirmed &&
                        c.CandidateId.Equals(BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase))
                    {
                        result.ActionsSkipped++;
                        result.Operations.Add(new ApexOperationOutcomeDto
                        {
                            Id = c.CandidateId,
                            Title = c.DisplayName,
                            Category = c.CategoryName,
                            OriginProfile = c.OriginProfile,
                            ActionType = c.ActionType,
                            Target = c.Target,
                            Status = "skipped",
                            CanonicalStatus = "SKIPPED",
                            Outcome = "Requires Explicit Confirmation",
                            Reason = "High-risk Windows Update control requires explicit user confirmation via its Disable action.",
                            SkippedReason = "Requires explicit confirmation"
                        });
                        continue;
                    }

                    toExecute.Add(c);
                }

                result.ActionsPlanned = toExecute.Count;
                if (toExecute.Count == 0)
                {
                    bool cleanOptimal = result.ActionsAlreadyOptimal > 0 && result.ActionsProtected == 0;
                    result.Success = cleanOptimal;
                    result.Status = result.ActionsAlreadyOptimal > 0
                        ? "ALREADY_OPTIMAL"
                        : "NO_ELIGIBLE_OPERATIONS";
                    result.CompletedAtUtc = DateTime.UtcNow;
                    Emit(100, "FINALIZING",
                        cleanOptimal ? "No pending eligible APEX changes required." : "No selected APEX operations passed eligibility prerequisites.",
                        cleanOptimal ? "Completed" : "Rejected",
                        0, 0);
                    return result;
                }

                // Mandatory Pre-Execution Backup Gate (aborts cleanly if backup fails!)
                Emit(12, "PREPARING", "Creating pre-optimization backup snapshot...", "Backup Initialization", 0, toExecute.Count);
                if (backupInitOverride != null)
                {
                    if (!backupInitOverride(batchId, out string backupErr))
                    {
                        result.Success = false;
                        result.Status = "BACKUP_FAILED";
                        result.ErrorMessage = $"Backup initialization failed — execution prevented for safety: {backupErr}";
                        Log(7, "Backup Gate", result.ErrorMessage, "Error");
                        result.CompletedAtUtc = DateTime.UtcNow;
                        Emit(100, "FINALIZING", result.ErrorMessage, "Aborted (Backup Failed)", 0, toExecute.Count);
                        return result;
                    }
                }

                IDisposable? batchScope = null;
                try
                {
                    bool anyNeedsBackup = toExecute.Any(c =>
                        BiosOptimizer.Core.V4.Backup.OptimizationBackupCapabilityResolver.Instance
                            .ResolveOperation(c.CandidateId, c.ActionType, c.Target, c.CategoryName, profileHint: normalizedProfile, displayNameHint: c.DisplayName)
                            .SupportsBackup);
                    if (anyNeedsBackup && backupInitOverride == null && options.FailIfBackupUnavailable)
                    {
                        if (!BackupManager.Instance.VerifyVaultWritable(out string? vaultErr))
                        {
                            result.Success = false;
                            result.Status = "BACKUP_FAILED";
                            result.ErrorMessage = $"Backup initialization failed — execution prevented for safety: {vaultErr}";
                            Log(7, "Backup Gate", result.ErrorMessage, "Error");
                            result.CompletedAtUtc = DateTime.UtcNow;
                            Emit(100, "FINALIZING", result.ErrorMessage, "Aborted (Backup Failed)", 0, toExecute.Count);
                            return result;
                        }
                    }

                    batchScope = BackupManager.PushProfileBatchScope("Apex", "APEX Optimization", batchId);
                }
                catch (Exception bkEx)
                {
                    if (options.FailIfBackupUnavailable)
                    {
                        result.Success = false;
                        result.Status = "BACKUP_FAILED";
                        result.ErrorMessage = $"Backup scope creation failed: {bkEx.Message}";
                        result.CompletedAtUtc = DateTime.UtcNow;
                        Emit(100, "FINALIZING", result.ErrorMessage, "Aborted (Backup Failed)", 0, toExecute.Count);
                        return result;
                    }
                }

                using (batchScope)
                {
                    int processed = 0;
                    foreach (var c in toExecute)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            result.Status = "CANCELLED";
                            result.Success = false;
                            result.ErrorMessage = "APEX execution cancelled by user.";
                            Log(8, "Execution", "Cancelled cleanly before completing batch.", "Warning");
                            break;
                        }

                        processed++;
                        int pct = 15 + (int)Math.Round((processed / (double)toExecute.Count) * 80.0);
                        Emit(pct, "APPLYING", $"Executing {processed} of {toExecute.Count}: {c.DisplayName}", c.DisplayName, processed - 1, toExecute.Count);

                        var outcome = ExecuteSingleCandidate(c, registry, safety, env, hw, isLiveHost, batchId, options.WindowsUpdateConfirmed);
                        result.Operations.Add(outcome);

                        switch (outcome.CanonicalStatus)
                        {
                            case "VERIFIED":
                                result.ActionsExecuted++;
                                result.ActionsVerified++;
                                if (outcome.RequiresReboot) result.RequiresReboot = true;
                                result.ActionResults[c.CandidateId] = outcome.RequiresReboot ? "VERIFIED_REBOOT_REQUIRED" : "VERIFIED";
                                break;
                            case "ALREADY_OPTIMIZED":
                                result.ActionsAlreadyOptimal++;
                                result.ActionResults[c.CandidateId] = "ALREADY_OPTIMIZED";
                                break;
                            case "PROTECTED":
                            case "BLOCKED":
                                result.ActionsProtected++;
                                result.ActionResults[c.CandidateId] = outcome.CanonicalStatus == "BLOCKED"
                                    ? $"BLOCKED: {outcome.Reason}"
                                    : "PROTECTED";
                                break;
                            case "UNVERIFIED":
                                result.ActionsExecuted++;
                                result.ActionsUnverified++;
                                result.ActionResults[c.CandidateId] = "UNVERIFIED";
                                break;
                            case "SKIPPED":
                            case "UNSUPPORTED":
                                result.ActionsSkipped++;
                                result.ActionResults[c.CandidateId] = outcome.CanonicalStatus;
                                break;
                            default:
                                result.ActionsFailed++;
                                result.ActionResults[c.CandidateId] = $"FAILED: {outcome.Reason}";
                                break;
                        }

                        Emit(pct, "APPLYING", $"Completed {processed} of {toExecute.Count}: {c.DisplayName}", c.DisplayName, processed, toExecute.Count);
                    }
                }

                result.RollbackAvailable = result.ActionsVerified > 0 &&
                                           (ApexRuntimeServices.DoesBatchHaveRealBackupTransactions(batchId) ||
                                            result.Operations.Any(o => o.Id.Equals(BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase) && o.Succeeded));

                if (result.Status != "CANCELLED")
                {
                    bool anyVerifiedOrOptimal = result.ActionsVerified > 0 || result.ActionsAlreadyOptimal > 0;
                    if (result.ActionsFailed == 0 && result.ActionsUnverified == 0)
                    {
                        if (anyVerifiedOrOptimal)
                        {
                            result.Success = true;
                            result.Status = result.ActionsVerified == 0 && result.ActionsAlreadyOptimal > 0
                                ? "ALREADY_OPTIMAL"
                                : "COMPLETED";
                            result.VerificationStatus = result.ActionsVerified > 0 ? "VERIFIED" : "ALREADY_OPTIMIZED";
                        }
                        else if (result.ActionsProtected > 0)
                        {
                            result.Success = false;
                            result.Status = "BLOCKED";
                            result.VerificationStatus = "BLOCKED";
                        }
                        else
                        {
                            result.Success = false;
                            result.Status = "SKIPPED";
                            result.VerificationStatus = "SKIPPED";
                        }
                    }
                    else if (anyVerifiedOrOptimal)
                    {
                        result.Success = false;
                        result.Status = (result.ActionsFailed == 0 && result.ActionsUnverified > 0)
                            ? "PARTIALLY_VERIFIED"
                            : "PARTIALLY_COMPLETED";
                        result.VerificationStatus = result.ActionsVerified > 0 ? "PARTIALLY_VERIFIED" : "VERIFICATION_FAILED";
                    }
                    else
                    {
                        result.Success = false;
                        result.Status = "FAILED";
                        result.VerificationStatus = result.ActionsUnverified > 0 ? "VERIFICATION_FAILED" : "FAILED";
                    }
                }

                result.CompletedAtUtc = DateTime.UtcNow;
                Emit(100, "FINALIZING", $"APEX {result.Status}: {result.ActionsVerified} verified, {result.ActionsUnverified} unverified, {result.ActionsFailed} failed.", "Completed", toExecute.Count, toExecute.Count);
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Status = "FAILED";
                result.ErrorMessage = ex.Message;
                result.CompletedAtUtc = DateTime.UtcNow;
                Emit(100, "FINALIZING", $"Failed: {ex.Message}", "Failed", 0, 0);
                return result;
            }
        }

        private ApexOperationOutcomeDto ExecuteSingleCandidate(
            ApexCandidateDto candidate,
            IActionRegistry registry,
            ApexSafetyValidator safety,
            EnvironmentContext env,
            ApexHardwareProfileDto hw,
            bool isLiveHost,
            string batchId,
            bool windowsUpdateConfirmed)
        {
            var outcome = new ApexOperationOutcomeDto
            {
                Id = candidate.CandidateId,
                Title = candidate.DisplayName,
                Category = candidate.CategoryName,
                OriginProfile = candidate.OriginProfile,
                ActionType = candidate.ActionType,
                Target = candidate.Target,
                AfterValue = candidate.TargetValueDisplay
            };

            if (!safety.ValidateCandidate(candidate, out string safetyErr))
            {
                outcome.Status = "protected";
                outcome.CanonicalStatus = "PROTECTED";
                outcome.Outcome = "Protected";
                outcome.Reason = safetyErr;
                outcome.SkippedReason = safetyErr;
                return outcome;
            }

            if (candidate.CandidateId.Equals(BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase))
            {
                var wuRes = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new BiosOptimizer.IPC.Contracts.WindowsUpdateControlRequestDto
                    {
                        Confirmed = windowsUpdateConfirmed,
                        CallerIsElevated = hw.IsAdministrator,
                        BatchId = batchId
                    },
                    _rollbackEngine);

                outcome.BeforeValue = candidate.CurrentValue;
                if (wuRes.Outcome == "REQUIRES_CONFIRMATION")
                {
                    outcome.Status = "blocked";
                    outcome.CanonicalStatus = "BLOCKED";
                    outcome.Outcome = "Requires Confirmation";
                    outcome.Succeeded = false;
                    outcome.Verified = false;
                    outcome.Reason = wuRes.Message;
                    outcome.SkippedReason = wuRes.Message;
                    return outcome;
                }

                if (wuRes.Outcome == "REQUIRES_ADMIN")
                {
                    outcome.Status = "skipped";
                    outcome.CanonicalStatus = "SKIPPED";
                    outcome.Outcome = "Requires Admin";
                    outcome.Succeeded = false;
                    outcome.Verified = false;
                    outcome.Reason = wuRes.Message;
                    outcome.SkippedReason = wuRes.Message;
                    return outcome;
                }

                if (wuRes.Outcome == "ALREADY_OPTIMIZED")
                {
                    outcome.Status = "already_optimized";
                    outcome.CanonicalStatus = "ALREADY_OPTIMIZED";
                    outcome.Outcome = "Already Optimized";
                    outcome.AlreadyOptimized = true;
                    outcome.Succeeded = true;
                    outcome.Verified = true;
                    outcome.AfterValue = "Disabled";
                    outcome.Verification = "Verified (Already Disabled)";
                    outcome.Reason = wuRes.Message;
                    return outcome;
                }

                if (wuRes.Success && wuRes.Verified && wuRes.Outcome == "VERIFIED")
                {
                    outcome.Verified = true;
                    outcome.Succeeded = true;
                    outcome.RequiresReboot = wuRes.RequiresRestart;
                    outcome.Status = wuRes.RequiresRestart ? "requires_reboot" : "applied";
                    outcome.CanonicalStatus = "VERIFIED";
                    outcome.Outcome = wuRes.RequiresRestart ? "Verified (Restart Required)" : "Verified";
                    outcome.AfterValue = "Disabled";
                    outcome.Verification = wuRes.Message;
                    outcome.Reason = wuRes.Message;
                    return outcome;
                }

                outcome.Verified = false;
                outcome.Succeeded = false;
                outcome.Status = "failed";
                outcome.CanonicalStatus = "FAILED";
                outcome.Outcome = "Failed";
                outcome.Reason = wuRes.Message;
                return outcome;
            }

            if (!ApexRuntimeServices.ValidateTargetAuthenticity(candidate, hw, isLiveHost, out string authErr))
            {
                outcome.Status = "unsupported";
                outcome.CanonicalStatus = "UNSUPPORTED";
                outcome.Outcome = "Unsupported";
                outcome.Reason = authErr;
                outcome.SkippedReason = authErr;
                return outcome;
            }

            var entry = ApexRuntimeServices.ToOptimizationEntry(candidate);
            var handler = registry.GetHandler(entry.Action);
            if (handler == null)
            {
                outcome.Status = "failed";
                outcome.CanonicalStatus = "FAILED";
                outcome.Outcome = "Failed";
                outcome.Reason = $"No handler registered for '{entry.Action}'.";
                return outcome;
            }

            // Live pre-execution revalidation right before mutating Windows state
            try
            {
                var liveAvail = handler.CheckAvailability(entry, env);
                string liveCur = string.Empty;
                try { liveCur = handler.GetCurrentValueDisplay(entry) ?? string.Empty; } catch { }
                outcome.BeforeValue = liveCur;

                if (liveAvail == TargetState.Protected)
                {
                    outcome.Status = "protected";
                    outcome.CanonicalStatus = "PROTECTED";
                    outcome.Outcome = "Protected";
                    outcome.Reason = candidate.Target.Contains(@"Dsh\AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase) &&
                                     BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected()
                        ? "Protected by active Windows kernel driver UCPD.sys (UCPDWIDGETS), which blocks writes to HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\\AllowNewsAndInterests."
                        : $"Live safety revalidation blocked '{candidate.Target}'.";
                    outcome.SkippedReason = outcome.Reason;
                    return outcome;
                }

                if (liveAvail is TargetState.Unsupported or TargetState.NotApplicable)
                {
                    outcome.Status = "unsupported";
                    outcome.CanonicalStatus = "UNSUPPORTED";
                    outcome.Outcome = "Unsupported";
                    outcome.Reason = $"Live revalidation found '{candidate.Target}' unsupported on host.";
                    outcome.SkippedReason = outcome.Reason;
                    return outcome;
                }

                if (liveAvail is TargetState.NotAvailable or TargetState.RequiresAdmin or TargetState.PendingReboot)
                {
                    outcome.Status = "skipped";
                    outcome.CanonicalStatus = "SKIPPED";
                    outcome.Outcome = "Skipped";
                    outcome.Reason = $"Pre-execution revalidation failed: {liveAvail}.";
                    outcome.SkippedReason = outcome.Reason;
                    return outcome;
                }

                if (ApexRuntimeServices.IsCurrentValueOptimal(candidate, liveCur))
                {
                    outcome.Status = "already_optimized";
                    outcome.CanonicalStatus = "ALREADY_OPTIMIZED";
                    outcome.Outcome = "Already Optimized";
                    outcome.AlreadyOptimized = true;
                    outcome.Succeeded = true;
                    outcome.AfterValue = liveCur;
                    outcome.Verification = "Already in optimal state (pre-execution check)";
                    outcome.Reason = $"Already optimal ({liveCur}).";
                    return outcome;
                }
            }
            catch (Exception preEx)
            {
                outcome.Status = "skipped";
                outcome.CanonicalStatus = "SKIPPED";
                outcome.Outcome = "Skipped";
                outcome.Reason = $"Pre-execution revalidation threw: {preEx.Message}";
                outcome.SkippedReason = outcome.Reason;
                return outcome;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(outcome.BeforeValue))
                {
                    try { outcome.BeforeValue = handler.GetCurrentValueDisplay(entry) ?? string.Empty; } catch { }
                }

                var applyResult = handler.Apply(entry);

                switch (applyResult.Status)
                {
                    case ResultStatus.AlreadyOptimized:
                        outcome.Status = "already_optimized";
                        outcome.CanonicalStatus = "ALREADY_OPTIMIZED";
                        outcome.Outcome = "Already Optimized";
                        outcome.AlreadyOptimized = true;
                        outcome.Succeeded = true;
                        outcome.AfterValue = outcome.BeforeValue;
                        outcome.Verification = "Verified (Already Optimal)";
                        outcome.Reason = applyResult.Message ?? "Already in optimal state.";
                        return outcome;

                    case ResultStatus.Protected:
                    case ResultStatus.Blocked:
                        outcome.Status = "protected";
                        outcome.CanonicalStatus = "PROTECTED";
                        outcome.Outcome = "Protected";
                        outcome.Reason = applyResult.Message ?? "Blocked by SafetyKernel.";
                        outcome.SkippedReason = outcome.Reason;
                        return outcome;

                    case ResultStatus.Skipped:
                    case ResultStatus.NotApplicable:
                    case ResultStatus.NotAvailable:
                    case ResultStatus.Unsupported:
                        outcome.Status = applyResult.Status == ResultStatus.Unsupported ? "unsupported" : "skipped";
                        outcome.CanonicalStatus = applyResult.Status == ResultStatus.Unsupported ? "UNSUPPORTED" : "SKIPPED";
                        outcome.Outcome = applyResult.Status == ResultStatus.Unsupported ? "Unsupported" : "Skipped";
                        outcome.Reason = applyResult.Message ?? "Unavailable on host.";
                        outcome.SkippedReason = outcome.Reason;
                        return outcome;

                    case ResultStatus.Success:
                    case ResultStatus.Verified:
                    case ResultStatus.RequiresReboot:
                        bool verified = ApexRuntimeServices.VerifyRealStateReadback(candidate, handler, applyResult, out string afterDisplay);
                        if (!string.IsNullOrWhiteSpace(afterDisplay)) outcome.AfterValue = afterDisplay;
                        bool reboot = applyResult.RequiresReboot || applyResult.Status == ResultStatus.RequiresReboot || candidate.RequiresRestart;
                        outcome.RequiresReboot = reboot;

                        if (verified)
                        {
                            outcome.Verified = true;
                            outcome.Succeeded = true;
                            outcome.Status = reboot ? "requires_reboot" : "applied";
                            outcome.CanonicalStatus = "VERIFIED";
                            outcome.Outcome = reboot ? "Verified (Restart Required)" : "Verified";
                            outcome.Verification = reboot ? "Verified via Read-Back (Restart Recommended)" : "Verified via Windows Read-Back";
                            outcome.Reason = string.IsNullOrWhiteSpace(applyResult.Message) ? "Applied and verified." : applyResult.Message;

                            try
                            {
                                string canTarget = GlobalOptimizationRegistry.NormalizeTarget(entry.Action, entry.Target);
                                GlobalAppliedStateManager.Instance.RecordApplied(
                                    canTarget,
                                    candidate.CandidateId,
                                    "Apex",
                                    "Apex",
                                    outcome.BeforeValue,
                                    outcome.AfterValue,
                                    verified: true,
                                    rollbackAvailable: candidate.SupportsBackup,
                                    batchId,
                                    entry.Action);
                            }
                            catch { }
                        }
                        else
                        {
                            // Explicit requirement 3.3 / 9 #7: Successful command without matching readback MUST NOT be marked Verified or Success!
                            outcome.Verified = false;
                            outcome.Succeeded = false;
                            outcome.Status = "unverified";
                            outcome.CanonicalStatus = "UNVERIFIED";
                            outcome.Outcome = "Unverified";
                            outcome.Verification = "Read-back could not confirm expected Windows state";
                            outcome.Reason = string.IsNullOrWhiteSpace(applyResult.Message)
                                ? "Command returned without error, but live Windows state read-back did not match target."
                                : $"{applyResult.Message} (Unconfirmed by state read-back)";
                        }
                        return outcome;

                    default:
                        outcome.Verified = false;
                        outcome.Succeeded = false;
                        outcome.Status = "failed";
                        outcome.CanonicalStatus = "FAILED";
                        outcome.Outcome = "Failed";
                        outcome.Reason = string.IsNullOrWhiteSpace(applyResult.Message)
                            ? $"Execution returned {applyResult.Status}."
                            : applyResult.Message;
                        return outcome;
                }
            }
            catch (Exception ex)
            {
                outcome.Verified = false;
                outcome.Succeeded = false;
                outcome.Status = "failed";
                outcome.CanonicalStatus = "FAILED";
                outcome.Outcome = "Failed";
                outcome.Reason = ex.Message;
                return outcome;
            }
        }

        public bool RollbackOptimization(string batchId, out string summary)
        {
            int restored = 0;
            int failed = 0;

            try
            {
                var manifest = BackupManager.Instance.GetAllTransactions();
                var batchTxs = manifest
                    .Where(t => (string.IsNullOrWhiteSpace(batchId)
                                    ? string.Equals(t.ProfileId, "Apex", StringComparison.OrdinalIgnoreCase)
                                    : string.Equals(t.ParentTransactionId, batchId, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(t.TransactionId, batchId, StringComparison.OrdinalIgnoreCase)) &&
                                t.CanRollback &&
                                !string.Equals(t.RollbackStatus, "RESTORED", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(t.OperationType, "BatchContainer", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(t => t.Timestamp)
                    .ToList();

                foreach (var tx in batchTxs)
                {
                    var res = BackupManager.Instance.RestoreSingleTransactionAsync(tx.TransactionId).GetAwaiter().GetResult();
                    if (res.Success)
                    {
                        restored++;
                        try
                        {
                            string canTarget = GlobalOptimizationRegistry.NormalizeTarget(tx.OperationType, tx.TargetKey);
                            GlobalAppliedStateManager.Instance.RecordRollback(canTarget, tx.BeforeState ?? string.Empty);
                        }
                        catch { }
                    }
                    else failed++;
                }
            }
            catch { }

            bool v4Ok = _rollbackEngine.RollbackBatch(batchId, out int v4Restored, out int v4Failed, out string v4Summary);
            restored += v4Restored;
            failed += v4Failed;

            summary = restored > 0
                ? $"Rolled back {restored} APEX change(s) ({failed} failed). {v4Summary}".Trim()
                : (string.IsNullOrWhiteSpace(v4Summary) ? "No reversible APEX backup entries found for this batch." : v4Summary);

            return failed == 0 && (restored > 0 || v4Ok);
        }
    }
}
