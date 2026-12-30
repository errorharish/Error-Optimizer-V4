#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Apex
{
    public delegate bool BackupInitializationDelegate(string batchId, out string errorMessage);

    /// <summary>
    /// Standalone Adaptive APEX Execution Engine.
    /// Executes only Apex's own hardware-aware catalog via authoritative action handlers,
    /// enforces the strict pre-run EnginePreflightValidator gate before mutating any target,
    /// performs backup, lock coordination, live OS readback verification, post-execution rescan,
    /// and complete batch rollback without calling or wrapping any peer engine.
    /// </summary>
    public sealed class ApexOptimizationExecutor
    {
        private static readonly Lazy<ApexOptimizationExecutor> _instance = new(() => new ApexOptimizationExecutor());
        public static ApexOptimizationExecutor Instance => _instance.Value;

        public static Func<string, string, object?, RegistryValueKind, (bool Success, string Message)>? RegistryWriteHookForTests { get; set; }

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
            var sw = Stopwatch.StartNew();
            DateTime startedUtc = DateTime.UtcNow;
            string batchId = "APEX-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];

            void Report(int pct, string stage, string op, ApexExecutionResultDto? r = null)
            {
                progress?.Invoke(pct, stage);
                detailedProgress?.Invoke(new ApexProgressDto
                {
                    Percent = pct,
                    StageName = stage,
                    Status = stage,
                    CurrentOperation = op,
                    TotalCount = r?.ActionsPlanned ?? 0,
                    CompletedCount = (r?.ActionsVerified ?? 0) + (r?.ActionsAlreadyOptimal ?? 0) + (r?.ActionsFailed ?? 0) + (r?.ActionsSkipped ?? 0),
                    SucceededCount = r?.ActionsVerified ?? 0,
                    FailedCount = r?.ActionsFailed ?? 0,
                    SkippedCount = r?.ActionsSkipped ?? 0,
                    AlreadyOptimalCount = r?.ActionsAlreadyOptimal ?? 0
                });
            }

            Report(10, "Running standalone APEX hardware & eligibility preflight...", "ApexEligibilityEvaluator");
            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                options,
                repoOverride,
                registryOverride,
                hardwareOverride).ConfigureAwait(false);

            HashSet<string>? explicitSet = options.SelectedCandidateIds != null && options.SelectedCandidateIds.Count > 0
                ? new HashSet<string>(options.SelectedCandidateIds, StringComparer.OrdinalIgnoreCase)
                : null;

            var scoped = explicitSet != null
                ? plan.Candidates.Where(c => explicitSet.Contains(c.CandidateId)).ToList()
                : plan.Candidates;

            var actionRegistry = registryOverride ?? ApexRuntimeServices.GetActionRegistry();
            var regHandler = actionRegistry.GetHandler("SetRegistryValue");
            bool hasRegHandler = regHandler != null || RegistryWriteHookForTests != null;
            bool callerElevated = UniversalDeviceEligibilityProbe.Current.IsElevated();

            // Strict Per-Item Preflight Gate: exclude any candidate missing a handler, ownership,
            // elevation, safety approval, or backup/readback capability without aborting valid siblings.
            var preflightReqs = scoped.Select(c =>
            {
                bool blockedForMissingHandler = !hasRegHandler &&
                    (c.ExclusionExplanation?.Contains("Execution handler", StringComparison.OrdinalIgnoreCase) ?? false);
                bool requiresElevationAndExcluded = c.EligibilityStatus == ApexEligibilityStates.RequiresAdmin && !callerElevated;
                return new PreflightCandidateRequest
                {
                    CandidateId = c.CandidateId,
                    DisplayName = c.DisplayName,
                    ActionType = c.ActionType,
                    RawTarget = c.Target,
                    ProposedValue = c.TargetValue?.ToString() ?? string.Empty,
                    IsSelected = blockedForMissingHandler || explicitSet == null || explicitSet.Contains(c.CandidateId),
                    IsApplicable = blockedForMissingHandler ||
                                   (!requiresElevationAndExcluded &&
                                    c.EligibilityStatus is not (ApexEligibilityStates.Ineligible or ApexEligibilityStates.Unsupported or ApexEligibilityStates.BlockedBySafety or ApexEligibilityStates.RequiresAdmin)),
                    IsAlreadyOptimal = c.IsAlreadyOptimal || c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized,
                    RequiresAdmin = c.RequiresAdmin,
                    DependenciesMet = c.EligibilityStatus != ApexEligibilityStates.Ineligible && c.EligibilityStatus != ApexEligibilityStates.Unsupported,
                    HasExecutionHandler = hasRegHandler,
                    SupportsBackup = c.SupportsBackup,
                    SupportsReadback = c.VerificationRequired,
                    IneligibleReason = c.ExclusionExplanation
                };
            }).ToList();

            var (qualifiedIds, blockedDetails) = EnginePreflightValidator.PartitionQualified("ApexOptimization", preflightReqs, callerElevated, enforceOwnership: true);
            var blockedById = blockedDetails
                .GroupBy(b => b.CandidateId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var result = new ApexExecutionResultDto
            {
                StartedAtUtc = startedUtc,
                CompletedAtUtc = DateTime.UtcNow,
                BackupBatchId = batchId,
                SelectedProfile = "Apex",
                ActionsPlanned = scoped.Count
            };

            bool anyOptimalScoped = scoped.Any(c => c.IsAlreadyOptimal || c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized);
            if (qualifiedIds.Count == 0 && blockedDetails.Count > 0 && !anyOptimalScoped)
            {
                foreach (var c in scoped.Where(x => blockedById.ContainsKey(x.CandidateId)))
                {
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false, blockedById[c.CandidateId].Reason, isSkipped: true);
                }
                sw.Stop();
                result.Success = false;
                result.Status = SharedAggregateStates.Failed;
                result.VerificationStatus = "PREFLIGHT_BLOCKED";
                result.ErrorMessage = $"Preflight blocked {blockedDetails.Count} candidate(s): {blockedDetails[0].Reason}";
                result.CompletedAtUtc = DateTime.UtcNow;
                return result;
            }

            if (qualifiedIds.Count == 0)
            {
                foreach (var c in scoped)
                {
                    if (c.IsAlreadyOptimal || c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized)
                        RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: true, "Already at optimal state.");
                    else
                        RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false,
                            blockedById.TryGetValue(c.CandidateId, out var bd) ? bd.Reason : c.ExclusionExplanation, isSkipped: true);
                }

                sw.Stop();
                result.Success = true;
                result.Status = result.ActionsAlreadyOptimal > 0
                    ? SharedAggregateStates.Completed
                    : SharedAggregateStates.NoEligibleOperations;
                result.VerificationStatus = result.ActionsAlreadyOptimal > 0 ? "ALREADY_OPTIMAL" : "NO_APPLICABLE_ACTIONS";
                result.CompletedAtUtc = DateTime.UtcNow;
                return result;
            }

            if (backupInitOverride != null && !backupInitOverride(batchId, out string backupErr))
            {
                sw.Stop();
                result.Success = false;
                result.Status = SharedAggregateStates.Failed;
                result.VerificationStatus = "BACKUP_INITIALIZATION_FAILED";
                result.ErrorMessage = backupErr;
                result.CompletedAtUtc = DateTime.UtcNow;
                return result;
            }

            var actionable = new List<ApexCandidateDto>();
            foreach (var c in scoped)
            {
                if (c.IsAlreadyOptimal || c.EligibilityStatus == ApexEligibilityStates.AlreadyOptimized)
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: true, "Already at optimal state.");
                else if (blockedById.TryGetValue(c.CandidateId, out var bd))
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false, bd.Reason, isSkipped: true);
                else if (!c.IsEligible || !qualifiedIds.Contains(c.CandidateId))
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false, c.ExclusionExplanation, isSkipped: true);
                else
                    actionable.Add(c);
            }

            for (int idx = 0; idx < actionable.Count; idx++)
            {
                if (ct.IsCancellationRequested) break;
                var c = actionable[idx];
                int pct = 20 + (int)(((idx + 1) / (double)Math.Max(1, actionable.Count)) * 70.0);
                Report(pct, $"Applying & verifying {c.DisplayName}...", c.CandidateId, result);

                string canTarget = GlobalOptimizationRegistry.NormalizeTarget(c.ActionType, c.Target);
                using var lease = TargetExecutionCoordinator.Instance.TryAcquire(canTarget, TimeSpan.FromSeconds(5));
                if (lease == null)
                {
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false, $"Concurrent lock busy for '{canTarget}'.");
                    continue;
                }

                string desired = c.TargetValue?.ToString() ?? string.Empty;
                var kind = string.Equals(c.ValueType, "REG_SZ", StringComparison.OrdinalIgnoreCase)
                    ? RegistryValueKind.String
                    : RegistryValueKind.DWord;

                string beforeVal = ReadCurrentTargetString(c.Target, out bool existedBefore);
                if (existedBefore && string.Equals(beforeVal.Trim(), desired.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    GlobalAppliedStateManager.Instance.RecordObservedOptimal(canTarget, c.CandidateId, "ApexOptimization", "ApexOptimization", beforeVal, desired, c.ActionType);
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: true, "Already at optimal state.", beforeVal);
                    continue;
                }

                if (!TryCaptureBackup(batchId, c, beforeVal, existedBefore, kind, out string capErr))
                {
                    RecordOutcome(result, c, applied: false, verified: false, alreadyOptimal: false, $"Pre-execution backup failed: {capErr}", beforeVal);
                    continue;
                }

                SplitTarget(c.Target, out _, out _, out string valName);
                bool writeOk;
                string writeMsg;
                string afterVal;
                if (RegistryWriteHookForTests != null)
                {
                    object? parsed = kind == RegistryValueKind.DWord && int.TryParse(desired, out int dw) ? dw : desired;
                    (writeOk, writeMsg) = RegistryWriteHookForTests(c.Target, valName, parsed, kind);
                    afterVal = writeOk ? desired : beforeVal;
                }
                else
                {
                    var optEntry = new OptimizationEntry
                    {
                        Id = c.CandidateId,
                        DisplayName = c.DisplayName,
                        Action = "SetRegistryValue",
                        Target = c.Target,
                        Value = kind == RegistryValueKind.DWord && int.TryParse(desired, out int dwVal) ? dwVal : desired,
                        SourceProfile = "Apex",
                        Category = c.CategoryName
                    };
                    var execRes = regHandler!.Apply(optEntry);
                    writeOk = execRes.Status is ResultStatus.Success or ResultStatus.Verified or ResultStatus.AlreadyOptimized;
                    writeMsg = execRes.Message;
                    afterVal = ReadCurrentTargetString(c.Target, out _);
                }

                bool verified = writeOk && string.Equals(afterVal.Trim(), desired.Trim(), StringComparison.OrdinalIgnoreCase);
                if (verified)
                {
                    GlobalAppliedStateManager.Instance.RecordApplied(
                        canTarget, c.CandidateId, "ApexOptimization", "ApexOptimization",
                        beforeVal, desired, verified: !c.RequiresRestart, rollbackAvailable: true, batchId, c.ActionType);
                    RecordOutcome(result, c, applied: true, verified: true, alreadyOptimal: false,
                        string.IsNullOrWhiteSpace(writeMsg) ? $"Verified OS readback: {afterVal}" : writeMsg, afterVal);
                }
                else
                {
                    RecordOutcome(result, c, applied: writeOk, verified: false, alreadyOptimal: false,
                        writeOk ? $"Readback mismatch (observed '{afterVal}', expected '{desired}')." : writeMsg, afterVal);
                }
            }

            Report(95, "Capturing post-execution verification rescan...", "AdaptiveOptimizationScanner", result);
            try
            {
                AdaptiveOptimizationScanner.Instance.RunPostExecutionRescan(
                    AdaptiveScanEngineKind.ApexOptimization,
                    actionable.Select(c => new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.ApexOptimization,
                        CandidateId = c.CandidateId,
                        DisplayName = c.DisplayName,
                        ActionType = c.ActionType,
                        RawTarget = c.Target,
                        ProposedValue = c.TargetValue?.ToString() ?? string.Empty,
                        CurrentValue = c.TargetValue?.ToString() ?? string.Empty,
                        WorkloadProfile = options.WorkloadFocus,
                        RequiresAdmin = c.RequiresAdmin,
                        HardwareOsCompatible = true,
                        Applicable = true
                    }),
                    callerIsElevatedOverride: callerElevated);
            }
            catch { }

            sw.Stop();
            result.CompletedAtUtc = DateTime.UtcNow;
            result.RollbackAvailable = result.ActionsVerified > 0;
            if (result.ActionsExecuted == 0 && result.ActionsFailed == 0)
            {
                result.Success = true;
                result.Status = result.ActionsAlreadyOptimal > 0 ? SharedAggregateStates.Completed : SharedAggregateStates.NoEligibleOperations;
                result.VerificationStatus = result.ActionsAlreadyOptimal > 0 ? "ALREADY_OPTIMAL" : "NO_APPLICABLE_ACTIONS";
            }
            else if (result.ActionsFailed > 0 && result.ActionsVerified == 0)
            {
                result.Success = false;
                result.Status = SharedAggregateStates.Failed;
                result.VerificationStatus = "FAILED";
            }
            else
            {
                result.Success = result.ActionsFailed == 0;
                result.Status = result.ActionsFailed > 0 ? SharedAggregateStates.PartiallyCompleted : SharedAggregateStates.Completed;
                result.VerificationStatus = result.RequiresReboot ? "PENDING_REBOOT" : (result.ActionsFailed > 0 ? "PARTIALLY_VERIFIED" : "VERIFIED");
            }

            return result;
        }

        private bool TryCaptureBackup(string batchId, ApexCandidateDto c, string beforeVal, bool existed, RegistryValueKind kind, out string error)
        {
            error = string.Empty;
            try
            {
                SplitTarget(c.Target, out string hive, out string subKey, out string valName);
                _rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = c.Target,
                    PreviousState = existed ? beforeVal : "VALUE_DID_NOT_EXIST",
                    NewState = c.TargetValue?.ToString() ?? string.Empty,
                    ValueKind = kind.ToString(),
                    RegistryView = "Registry64",
                    Reason = c.Description
                });

                BackupManager.Instance.CaptureRegistryTweak(
                    "Apex", c.DisplayName, hive, subKey, valName,
                    existed ? beforeVal : null, kind.ToString(),
                    c.TargetValue?.ToString() ?? string.Empty, c.Risk);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string ReadCurrentTargetString(string target, out bool existed)
        {
            existed = false;
            SplitTarget(target, out string hiveName, out string subKey, out string valName);
            var hive = hiveName.Equals("HKCU", StringComparison.OrdinalIgnoreCase) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
            if (ApexCatalogBuilder.RegistryReadHookForTests != null)
            {
                var (handled, val) = ApexCatalogBuilder.RegistryReadHookForTests(hive, subKey, valName);
                if (handled)
                {
                    existed = val != null;
                    return val?.ToString() ?? string.Empty;
                }
            }

            try
            {
                using var baseK = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var k = baseK.OpenSubKey(subKey, false);
                object? v = k?.GetValue(valName);
                existed = v != null;
                return v?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void SplitTarget(string target, out string hive, out string subKey, out string valueName)
        {
            hive = "HKLM";
            subKey = string.Empty;
            valueName = string.Empty;
            if (string.IsNullOrWhiteSpace(target)) return;
            var first = target.Split('\\', 2);
            if (first.Length < 2) return;
            hive = first[0];
            int lastSlash = first[1].LastIndexOf('\\');
            if (lastSlash <= 0) return;
            subKey = first[1][..lastSlash];
            valueName = first[1][(lastSlash + 1)..];
        }

        private static void RecordOutcome(
            ApexExecutionResultDto result,
            ApexCandidateDto c,
            bool applied,
            bool verified,
            bool alreadyOptimal,
            string msg,
            string? observedAfter = null,
            bool isSkipped = false)
        {
            if (alreadyOptimal)
            {
                result.ActionsAlreadyOptimal++;
                result.ActionResults[c.CandidateId] = "ALREADY_OPTIMAL";
            }
            else if (isSkipped)
            {
                result.ActionsSkipped++;
                result.ActionResults[c.CandidateId] = "SKIPPED";
            }
            else if (applied)
            {
                result.ActionsExecuted++;
                if (verified)
                {
                    result.ActionsVerified++;
                    result.ActionResults[c.CandidateId] = "VERIFIED";
                }
                else
                {
                    result.ActionsUnverified++;
                    result.ActionResults[c.CandidateId] = "UNVERIFIED";
                }
            }
            else
            {
                result.ActionsFailed++;
                result.ActionResults[c.CandidateId] = "FAILED";
            }

            if (c.RequiresRestart && applied)
                result.RequiresReboot = true;

            result.Operations.Add(new ApexOperationOutcomeDto
            {
                Id = c.CandidateId,
                Title = c.DisplayName,
                OriginProfile = "ApexOptimization",
                Category = c.CategoryName,
                ActionType = c.ActionType,
                Target = c.Target,
                BeforeValue = c.CurrentValue,
                AfterValue = observedAfter ?? (verified ? (c.TargetValue?.ToString() ?? c.TargetValueDisplay) : c.CurrentValue),
                Status = alreadyOptimal ? "already_optimized" : (isSkipped ? "skipped" : (verified ? "applied" : (applied ? "unverified" : "failed"))),
                CanonicalStatus = alreadyOptimal ? "ALREADY_OPTIMAL" : (isSkipped ? "SKIPPED" : (verified ? "VERIFIED" : (applied ? "UNVERIFIED" : "FAILED"))),
                Outcome = alreadyOptimal ? "AlreadyOptimized" : (isSkipped ? "Skipped" : (verified ? "Verified" : (applied ? "Applied" : "Failed"))),
                Succeeded = applied || alreadyOptimal,
                Verified = verified,
                AlreadyOptimized = alreadyOptimal,
                RequiresReboot = c.RequiresRestart && applied,
                Reason = msg,
                Verification = msg
            });
        }

        public bool RollbackOptimization(string batchId, out string summary)
        {
            bool v4Ok = _rollbackEngine.RollbackBatch(batchId, out int restored, out int failed, out string v4Summary);
            if (restored > 0)
            {
                try
                {
                    foreach (var rec in GlobalAppliedStateManager.Instance.GetAllRecords())
                    {
                        if (string.Equals(rec.TransactionId, batchId, StringComparison.OrdinalIgnoreCase))
                            GlobalAppliedStateManager.Instance.RecordRollback(rec.CanonicalTarget, rec.PreviousValue);
                    }
                }
                catch { }
            }

            summary = restored > 0
                ? $"Rolled back {restored} standalone APEX change(s) ({failed} failed). {v4Summary}".Trim()
                : (string.IsNullOrWhiteSpace(v4Summary) ? "No reversible APEX backup entries found for this batch." : v4Summary);

            return failed == 0 && (restored > 0 || v4Ok);
        }
    }
}
