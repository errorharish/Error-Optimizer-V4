#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Debloat
{
    public sealed class UnifiedDebloatService
    {
        private readonly IUniversalEligibilityEngine _universalEngine;
        private readonly InstalledApplicationsService _appsService;
        private int _lastRunFailedCount;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastFailedById = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastBlockedById = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastOutcomeById = new(StringComparer.OrdinalIgnoreCase);

        // Maps canonical Debloat IDs -> Toolbox Section labels (preserving legacy Toolbox grouping inside the ONE unified catalog)
        private static readonly Dictionary<string, string> ToolboxGroupMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["debloat.appx.candycrush"] = "BLOATWARE",
            ["debloat.appx.tiktok"] = "BLOATWARE",
            ["debloat.appx.facebook"] = "BLOATWARE",
            ["debloat.appx.instagram"] = "BLOATWARE",
            ["debloat.appx.clipchamp"] = "BLOATWARE",
            ["debloat.appx.bingnews"] = "BLOATWARE",
            ["debloat.appx.xbox_gamebar"] = "BLOATWARE",
            ["debloat.feature.onedrive.startup"] = "FEATURES",
            ["debloat.feature.cortana"] = "FEATURES",
            ["debloat.feature.widgets"] = "WINDOWS UI",
            ["debloat.feature.teams"] = "FEATURES",
            ["debloat.privacy.advertising"] = "PRIVACY",
            ["debloat.privacy.tailored"] = "PRIVACY",
            ["debloat.privacy.activityfeed"] = "PRIVACY",
            ["debloat.privacy.telemetry_keys"] = "REGISTRY",
            ["debloat.registry.suggestions"] = "WINDOWS UI",
            ["debloat.registry.lockscreen"] = "WINDOWS UI",
            ["debloat.registry.silentapps"] = "WINDOWS UI",
            ["debloat.feature.edge_background_extensions_disable"] = "ADVANCED",
            ["debloat.feature.recall_optional_feature_disable"] = "FEATURES"
        };

        public UnifiedDebloatService(
            IUniversalEligibilityEngine universalEngine,
            InstalledApplicationsService appsService)
        {
            _universalEngine = universalEngine;
            _appsService = appsService;
        }

        public UnifiedDebloatCatalogResponse GetUnifiedCatalog()
            => GetUnifiedCatalog(clearTransientFailures: false);

        public UnifiedDebloatCatalogResponse RefreshAndGetUnifiedCatalog()
            => GetUnifiedCatalog(clearTransientFailures: true);

        public UnifiedDebloatCatalogResponse GetUnifiedCatalog(bool clearTransientFailures)
        {
            if (clearTransientFailures)
            {
                _lastFailedById.Clear();
                _lastBlockedById.Clear();
            }

            var os = _appsService.GetOsInfo();
            var plan = _universalEngine.EvaluateTierProfile("Debloat");
            var blocklist = new HashSet<string>(DebloatBlocklistStore.LoadBlockedIds(), StringComparer.OrdinalIgnoreCase);

            var allRaw = new List<UniversalOptimizationItemDto>();
            if (plan.Items != null) allRaw.AddRange(plan.Items);
            if (plan.ExcludedItems != null) allRaw.AddRange(plan.ExcludedItems);

            // Reconcile Toolbox + Debloat tier items strictly deduplicating by both ID and canonical action+target
            var items = new List<UnifiedDebloatItemDto>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCanonicalTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int deduplicated = 0;

            foreach (var raw in allRaw)
            {
                if (string.IsNullOrWhiteSpace(raw.Id) || !seenIds.Add(raw.Id))
                {
                    deduplicated++;
                    continue;
                }

                string canonicalKey = !string.IsNullOrWhiteSpace(raw.Target)
                    ? $"{raw.Action}:{GlobalOptimizationRegistry.NormalizeTarget(raw.Action, raw.Target)}"
                    : $"ID:{raw.Id}";

                if (!seenCanonicalTargets.Add(canonicalKey))
                {
                    deduplicated++;
                    continue;
                }

                string toolboxGroup = ResolveToolboxGroup(raw);
                string eligState = MapEligibilityString(raw.EligibilityState);
                string reason = raw.Reason ?? string.Empty;

                // Preservation & blocklist protection checks for AppX removals
                if (raw.Action.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(raw.Target) &&
                    eligState == "ELIGIBLE")
                {
                    if (DebloatBlocklistStore.IsDailyUsePreserved(raw.Target))
                    {
                        eligState = "PROTECTED";
                        reason = $"Protected by Debloater daily-use & media codec preservation policy ({raw.Target}).";
                    }
                    else if (blocklist.Contains(raw.Target))
                    {
                        eligState = "PROTECTED";
                        reason = $"Protected by saved Debloat blocklist ({raw.Target}).";
                    }
                }

                // Surface prior run blocked / failure state cleanly (never ELIGIBLE or COMPLETED) until resolved/refreshed
                if (eligState == "ELIGIBLE" && _lastBlockedById.TryGetValue(raw.Id, out string? prevBlock))
                {
                    eligState = "PROTECTED";
                    reason = $"Blocked by Windows policy protection: {prevBlock}";
                }
                else if (eligState == "ELIGIBLE" && _lastFailedById.TryGetValue(raw.Id, out string? prevFail))
                {
                    eligState = "EXECUTION_FAILED";
                    reason = $"Last execution failed/blocked: {prevFail} (refresh eligibility after resolving).";
                }

                string canTarget = !string.IsNullOrWhiteSpace(raw.Target)
                    ? GlobalOptimizationRegistry.NormalizeTarget(string.IsNullOrWhiteSpace(raw.Action) ? "SetRegistryValue" : raw.Action, raw.Target)
                    : raw.Id;
                GlobalAppliedStateManager.Instance.TryGetRecord(canTarget, out var stateRec);
                _lastOutcomeById.TryGetValue(raw.Id, out string? lastOutcome);

                items.Add(new UnifiedDebloatItemDto
                {
                    Id = raw.Id,
                    Name = raw.Name,
                    Category = raw.Category,
                    ToolboxGroup = toolboxGroup,
                    Description = raw.Description,
                    Risk = string.IsNullOrWhiteSpace(raw.Risk) ? "Low" : raw.Risk,
                    Target = raw.Target,
                    Action = raw.Action,
                    CurrentValue = raw.CurrentValue ?? string.Empty,
                    TargetValue = raw.TargetValue ?? string.Empty,
                    ExecutionType = raw.ExecutionType ?? "WINDOWS_AUTOMATIC",
                    EligibilityState = eligState,
                    Reason = reason,
                    RequiresRestart = raw.RequiresRestart,
                    IsToolboxItem = !string.IsNullOrEmpty(toolboxGroup),
                    DesiredState = raw.TargetValue ?? string.Empty,
                    OriginalState = stateRec?.PreviousValue ?? string.Empty,
                    CurrentLiveState = raw.CurrentValue ?? string.Empty,
                    LastVerifiedState = stateRec?.CurrentObservedValue ?? string.Empty,
                    TransactionId = stateRec?.TransactionId ?? string.Empty,
                    LastExecutionResult = lastOutcome ?? stateRec?.VerificationStatus ?? string.Empty,
                    RollbackAvailable = stateRec?.RollbackAvailable ?? false
                });
            }

            // Re-sort deterministically: Eligible -> Already Optimized -> Pending Reboot -> Blocked/Failed -> Unsupported -> Protected
            items = items
                .OrderBy(i => OrderRank(i.EligibilityState))
                .ThenBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int eligible = items.Count(i => i.EligibilityState == "ELIGIBLE");
            int optimal = items.Count(i => i.EligibilityState == "ALREADY_OPTIMIZED");
            int unsupported = items.Count(i => i.EligibilityState is "UNSUPPORTED" or "NOT_APPLICABLE");
            int pendingReboot = items.Count(i => i.EligibilityState == "PENDING_REBOOT");
            int blocked = items.Count(i => i.EligibilityState is "BLOCKED" or "PROTECTED" or "REQUIRES_ADMIN");
            int failedLast = items.Count(i => i.EligibilityState == "EXECUTION_FAILED");
            int ineligible = items.Count - eligible - optimal - unsupported;

            return new UnifiedDebloatCatalogResponse
            {
                Success = true,
                Message = $"{os.OsName} (Build {os.BuildNumber}): {eligible} eligible, {optimal} already optimized, {unsupported} unsupported/not installed, {ineligible} protected/blocked.",
                OsInfo = os,
                Items = items,
                TotalCatalogCount = items.Count,
                EligibleCount = eligible,
                AlreadyOptimizedCount = optimal,
                UnsupportedCount = unsupported,
                IneligibleCount = ineligible,
                PendingRebootCount = pendingReboot,
                BlockedCount = blocked,
                FailedLastRunCount = Math.Max(_lastRunFailedCount, failedLast),
                FailedLastRunIds = _lastFailedById.Keys.ToList(),
                DeduplicatedCount = deduplicated,
                ScannedAtUtc = DateTime.UtcNow,
                WindowsUpdateStatus = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus()
            };
        }

        public async Task<UnifiedDebloatExecuteResponse> ExecuteUnifiedAsync(
            UnifiedDebloatExecuteRequest? request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            progress?.Invoke(5, "Evaluating live Windows state & eligibility before queuing...");
            if (request?.RefreshFailedEligibility == true)
            {
                _lastFailedById.Clear();
            }

            var catalog = GetUnifiedCatalog(clearTransientFailures: false);
            var byId = catalog.Items.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);

            var requestedIds = (request?.SelectedItemIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => ResolveAliasId(id.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool includeWu = request?.IncludeWindowsUpdateDisable == true;
            bool wuConfirmed = request?.WindowsUpdateConfirmed == true;

            // Empty explicit selection executes All Eligible items safely when no WU-only override is set
            if (requestedIds.Count == 0 && !includeWu)
            {
                requestedIds = catalog.Items
                    .Where(i => i.EligibilityState == "ELIGIBLE")
                    .Select(i => i.Id)
                    .ToList();
            }

            var response = new UnifiedDebloatExecuteResponse
            {
                RequestedCount = requestedIds.Count + (includeWu ? 1 : 0),
                SelectedCount = requestedIds.Count + (includeWu ? 1 : 0)
            };

            var eligibleToExecute = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTargetDedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in requestedIds)
            {
                if (!byId.TryGetValue(id, out var item))
                {
                    response.UnsupportedCount++;
                    response.SkippedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = id,
                        Title = id,
                        Outcome = "SKIPPED",
                        Unsupported = true,
                        Skipped = true,
                        Message = "Operation ID not found in authoritative Debloat catalog."
                    });
                    continue;
                }

                string canonicalKey = !string.IsNullOrWhiteSpace(item.Target)
                    ? $"{item.Action}:{GlobalOptimizationRegistry.NormalizeTarget(item.Action, item.Target)}"
                    : $"ID:{item.Id}";

                if (!seenTargetDedupe.Add(canonicalKey))
                {
                    response.SkippedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "SKIPPED",
                        Skipped = true,
                        Message = "Duplicate operation targeting the same Windows resource within this transaction."
                    });
                    continue;
                }

                if (item.EligibilityState == "ALREADY_OPTIMIZED")
                {
                    response.AlreadyOptimizedCount++;
                    _lastFailedById.TryRemove(item.Id, out _);
                    _lastOutcomeById[item.Id] = "ALREADY_OPTIMIZED";
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "ALREADY_OPTIMIZED",
                        AlreadyOptimized = true,
                        Succeeded = true,
                        Verified = true,
                        PreviousValue = item.CurrentValue,
                        TargetValue = item.TargetValue,
                        Message = string.IsNullOrWhiteSpace(item.Reason) ? "Already in desired optimal state." : item.Reason
                    });
                    continue;
                }

                if (item.EligibilityState == "PENDING_REBOOT")
                {
                    response.RequiresRestartCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "REQUIRES_RESTART",
                        RequiresRestart = true,
                        PreviousValue = item.CurrentValue,
                        TargetValue = item.TargetValue,
                        Message = string.IsNullOrWhiteSpace(item.Reason) ? "Restart required to complete pending removal." : item.Reason
                    });
                    continue;
                }

                if (item.EligibilityState == "EXECUTION_FAILED")
                {
                    response.BlockedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "BLOCKED",
                        Blocked = true,
                        Message = item.Reason
                    });
                    continue;
                }

                bool requiresAdmin = !item.Target.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) &&
                                     !item.Action.Contains("CurrentUser", StringComparison.OrdinalIgnoreCase);
                if (request != null && !request.CallerIsElevated && requiresAdmin)
                {
                    response.BlockedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "BLOCKED",
                        Blocked = true,
                        TargetPath = item.Target,
                        EligibilityReason = item.Reason,
                        Message = $"Administrator elevation required to modify '{item.Target}'."
                    });
                    continue;
                }

                if (item.EligibilityState != "ELIGIBLE")
                {
                    bool isUnsupported = item.EligibilityState is "UNSUPPORTED" or "NOT_APPLICABLE";
                    bool isProtectedOrBlocked = item.EligibilityState is "PROTECTED" or "BLOCKED" or "INELIGIBLE";
                    if (isUnsupported)
                    {
                        response.UnsupportedCount++;
                        response.SkippedCount++;
                    }
                    else if (isProtectedOrBlocked)
                    {
                        response.BlockedCount++;
                    }
                    else
                    {
                        response.SkippedCount++;
                    }

                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = isProtectedOrBlocked ? "BLOCKED" : "SKIPPED",
                        Unsupported = isUnsupported,
                        Blocked = isProtectedOrBlocked,
                        Skipped = !isProtectedOrBlocked,
                        Message = string.IsNullOrWhiteSpace(item.Reason) ? "Not eligible for execution on current system state." : item.Reason
                    });
                    continue;
                }

                eligibleToExecute.Add(item.Id);
            }

            if (eligibleToExecute.Count == 0 && !(includeWu && wuConfirmed))
            {
                if (includeWu && !wuConfirmed)
                {
                    response.SkippedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId,
                        Title = "Disable Windows Automatic Updates (Persistent Control)",
                        Category = "Windows Update",
                        Action = "WindowsUpdateControl",
                        Outcome = "SKIPPED",
                        Skipped = true,
                        Message = "Explicit High-Risk confirmation required before modifying Windows Update control settings."
                    });
                }

                _lastRunFailedCount = response.FailedCount;
                response.AggregateState = SharedAggregateStates.ComputeAggregateState(
                    response.VerifiedCount + response.RequiresRestartCount,
                    response.AlreadyOptimizedCount,
                    response.FailedCount + response.BlockedCount,
                    response.RequiresRestartCount,
                    rejectedCount: response.SkippedCount,
                    unverifiedCount: 0);
                response.Success = response.FailedCount == 0 && response.BlockedCount == 0 && response.AggregateState != SharedAggregateStates.Failed;
                response.Status = response.AlreadyOptimizedCount > 0 && response.SkippedCount == 0 && response.BlockedCount == 0 && response.FailedCount == 0
                    ? "ALREADY_OPTIMAL"
                    : response.BlockedCount > 0 ? "PARTIAL" : response.AggregateState;
                response.Message = response.AlreadyOptimizedCount > 0
                    ? $"{response.AlreadyOptimizedCount} already optimal, {response.BlockedCount} blocked, {response.SkippedCount} skipped."
                    : "No eligible Debloat operations require execution.";
                response.UpdatedWindowsUpdateStatus = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus();
                response.UpdatedCatalog = GetUnifiedCatalog(clearTransientFailures: false);
                progress?.Invoke(100, response.Message);
                return response;
            }

            progress?.Invoke(30, $"Executing {eligibleToExecute.Count} eligible Debloat optimization(s) via Windows service...");
            var execResult = eligibleToExecute.Count > 0
                ? await _universalEngine.ExecutePlanAsync("Debloat", eligibleToExecute, dryRun: false, ct).ConfigureAwait(false)
                : new UniversalExecutionResultDto();
            var diagProbe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            var devCtx = diagProbe.CaptureDeviceContext();
            string execIdentity = devCtx.IsRunningAsSystem ? @"NT AUTHORITY\SYSTEM" : Environment.UserName;
            string activeSidDiag = diagProbe.ResolveActiveUserSid(out _) ?? string.Empty;
            var emittedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var op in execResult.Operations)
            {
                emittedIds.Add(op.Id);
                bool alreadyOpt = op.AlreadyOptimized || op.FinalResult == FinalResultState.ALREADY_OPTIMIZED;
                bool blocked = op.FinalResult is FinalResultState.BLOCKED or FinalResultState.PROTECTED or FinalResultState.REQUIRES_ADMIN or FinalResultState.REQUIRES_ELEVATION;
                bool unsupported = op.FinalResult == FinalResultState.UNSUPPORTED;
                bool failed = op.FinalResult == FinalResultState.FAILED || op.ExecutionState == ExecutionState.FAILED;
                bool verified = !blocked && !failed && !alreadyOpt && (op.Verified || op.ExecutionState == ExecutionState.VERIFIED || op.FinalResult == FinalResultState.APPLIED_AND_VERIFIED);
                bool requiresRestart = (verified && op.RequiresRestart) || op.FinalResult == FinalResultState.PENDING_REBOOT;

                string outcome = alreadyOpt
                    ? "ALREADY_OPTIMIZED"
                    : blocked
                        ? "BLOCKED"
                        : failed
                            ? "FAILED"
                            : requiresRestart
                                ? "REQUIRES_RESTART"
                                : verified
                                    ? "APPLIED_AND_VERIFIED"
                                    : "SKIPPED";

                byId.TryGetValue(op.Id, out var preItem);
                var codeMatch = System.Text.RegularExpressions.Regex.Match(op.Reason ?? string.Empty, @"0x[0-9A-Fa-f]{8}");
                string nativeErr = codeMatch.Success ? codeMatch.Value.ToUpperInvariant() : string.Empty;

                if (outcome == "BLOCKED")
                {
                    _lastBlockedById[op.Id] = op.Reason ?? "Blocked by Windows access protection";
                    _lastFailedById.TryRemove(op.Id, out _);
                }
                else if (outcome == "FAILED")
                {
                    _lastFailedById[op.Id] = op.Reason ?? outcome;
                    _lastBlockedById.TryRemove(op.Id, out _);
                }
                else
                {
                    _lastFailedById.TryRemove(op.Id, out _);
                    _lastBlockedById.TryRemove(op.Id, out _);
                }
                _lastOutcomeById[op.Id] = outcome;

                var opDto = new UnifiedDebloatOpResultDto
                {
                    Id = op.Id,
                    Title = op.Name,
                    Category = op.Category,
                    Action = op.Action,
                    Outcome = outcome,
                    Succeeded = outcome is "APPLIED_AND_VERIFIED" or "ALREADY_OPTIMIZED" or "REQUIRES_RESTART",
                    Verified = outcome is "APPLIED_AND_VERIFIED" or "ALREADY_OPTIMIZED" or "REQUIRES_RESTART",
                    AlreadyOptimized = outcome == "ALREADY_OPTIMIZED",
                    Unsupported = unsupported,
                    Blocked = outcome == "BLOCKED",
                    Skipped = outcome == "SKIPPED",
                    RequiresRestart = op.RequiresRestart || outcome == "REQUIRES_RESTART",
                    PreviousValue = op.CurrentValue ?? string.Empty,
                    TargetValue = op.TargetValue ?? string.Empty,
                    Message = op.Reason ?? (verified ? "Applied and verified via readback." : "Completed."),
                    TargetPath = op.Target ?? preItem?.Target ?? string.Empty,
                    EligibilityReason = preItem?.Reason ?? string.Empty,
                    ExecutionIdentity = execIdentity,
                    TargetSid = activeSidDiag,
                    NativeErrorCode = nativeErr,
                    ExecutionMethod = op.Action
                };

                response.Operations.Add(opDto);
                switch (outcome)
                {
                    case "ALREADY_OPTIMIZED":
                        response.AlreadyOptimizedCount++;
                        break;
                    case "APPLIED_AND_VERIFIED":
                        response.AppliedCount++;
                        response.VerifiedCount++;
                        response.ExecutedCount++;
                        break;
                    case "REQUIRES_RESTART":
                        response.RequiresRestartCount++;
                        if (op.FinalResult != FinalResultState.PENDING_REBOOT)
                        {
                            response.AppliedCount++;
                            response.ExecutedCount++;
                        }
                        break;
                    case "BLOCKED":
                        response.BlockedCount++;
                        response.ExecutedCount++;
                        break;
                    case "FAILED":
                        response.FailedCount++;
                        response.ExecutedCount++;
                        break;
                    default:
                        if (unsupported) response.UnsupportedCount++;
                        response.SkippedCount++;
                        break;
                }

                _appsService.RecordHistory(new DebloatHistoryEntryDto
                {
                    Kind = "UnifiedOptimization",
                    TargetId = opDto.Id,
                    Title = opDto.Title,
                    Mechanism = opDto.Action,
                    Outcome = opDto.Outcome,
                    Verified = opDto.Verified,
                    Message = opDto.Message
                });
            }

            // Surface every live pre-execution revalidation rejection instead of silently omitting RejectedIds
            foreach (var rejId in execResult.RejectedIds)
            {
                if (!emittedIds.Add(rejId)) continue;
                execResult.RejectionReasons.TryGetValue(rejId, out var rejReason);
                byId.TryGetValue(rejId, out var rejItem);
                string rejMsg = string.IsNullOrWhiteSpace(rejReason)
                    ? "Rejected by live pre-execution revalidation immediately prior to execution."
                    : rejReason;
                bool isAlready = rejMsg.Contains("already in its optimal", StringComparison.OrdinalIgnoreCase) ||
                                 rejMsg.Contains("already optimal", StringComparison.OrdinalIgnoreCase);
                bool isPending = rejMsg.Contains("pending removal", StringComparison.OrdinalIgnoreCase) ||
                                 rejMsg.Contains("pending restart", StringComparison.OrdinalIgnoreCase);
                bool isUnsup = rejMsg.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                               rejMsg.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                               rejMsg.Contains("not present", StringComparison.OrdinalIgnoreCase);
                bool isBlocked = !isAlready && !isPending && !isUnsup &&
                                 (rejMsg.Contains("protected", StringComparison.OrdinalIgnoreCase) ||
                                  rejMsg.Contains("blocked", StringComparison.OrdinalIgnoreCase) ||
                                  rejMsg.Contains("administrator", StringComparison.OrdinalIgnoreCase));

                string rejOutcome = isAlready
                    ? "ALREADY_OPTIMIZED"
                    : isPending
                        ? "REQUIRES_RESTART"
                        : isBlocked
                            ? "BLOCKED"
                            : "SKIPPED";

                _lastOutcomeById[rejId] = rejOutcome;
                var rejDto = new UnifiedDebloatOpResultDto
                {
                    Id = rejId,
                    Title = rejItem?.Name ?? rejId,
                    Category = rejItem?.Category ?? "Debloat",
                    Action = rejItem?.Action ?? string.Empty,
                    Outcome = rejOutcome,
                    Succeeded = isAlready,
                    Verified = isAlready,
                    AlreadyOptimized = isAlready,
                    RequiresRestart = isPending,
                    Unsupported = isUnsup,
                    Blocked = isBlocked,
                    Skipped = rejOutcome == "SKIPPED",
                    PreviousValue = rejItem?.CurrentValue ?? string.Empty,
                    TargetValue = rejItem?.TargetValue ?? string.Empty,
                    Message = rejMsg,
                    TargetPath = rejItem?.Target ?? string.Empty,
                    EligibilityReason = rejItem?.Reason ?? string.Empty,
                    ExecutionIdentity = execIdentity,
                    TargetSid = activeSidDiag,
                    ExecutionMethod = "LivePreExecutionRevalidation"
                };
                response.Operations.Add(rejDto);
                switch (rejOutcome)
                {
                    case "ALREADY_OPTIMIZED":
                        response.AlreadyOptimizedCount++;
                        break;
                    case "REQUIRES_RESTART":
                        response.RequiresRestartCount++;
                        break;
                    case "BLOCKED":
                        response.BlockedCount++;
                        break;
                    default:
                        if (isUnsup) response.UnsupportedCount++;
                        response.SkippedCount++;
                        break;
                }

                _appsService.RecordHistory(new DebloatHistoryEntryDto
                {
                    Kind = "UnifiedOptimization",
                    TargetId = rejDto.Id,
                    Title = rejDto.Title,
                    Mechanism = rejDto.Action,
                    Outcome = rejDto.Outcome,
                    Verified = rejDto.Verified,
                    Message = rejDto.Message
                });
            }

            // Execute optional High-Risk Windows Update Persistent Disable ONLY when explicitly checked AND confirmed
            if (includeWu)
            {
                if (!wuConfirmed)
                {
                    response.SkippedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId,
                        Title = "Disable Windows Automatic Updates (Persistent Control)",
                        Category = "Windows Update",
                        Action = "WindowsUpdateControl",
                        Outcome = "SKIPPED",
                        Skipped = true,
                        Message = "Explicit High-Risk confirmation required before modifying Windows Update control settings.",
                        ExecutionIdentity = execIdentity
                    });
                }
                else
                {
                    progress?.Invoke(85, "Applying confirmed High-Risk Windows Update control...");
                    var wuRes = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                        new WindowsUpdateControlRequestDto
                        {
                            Confirmed = true,
                            CallerIsElevated = request?.CallerIsElevated ?? true
                        });
                    response.UpdatedWindowsUpdateStatus = wuRes.UpdatedStatus;

                    bool wuAlready = string.Equals(wuRes.Outcome, "ALREADY_OPTIMIZED", StringComparison.OrdinalIgnoreCase);
                    bool wuVerified = wuRes.Success && wuRes.Verified && !wuAlready;
                    bool wuUnsup = string.Equals(wuRes.Outcome, "UNSUPPORTED", StringComparison.OrdinalIgnoreCase);
                    bool wuBlocked = string.Equals(wuRes.Outcome, "REQUIRES_ADMIN", StringComparison.OrdinalIgnoreCase);
                    bool wuFailed = !wuRes.Success && !wuUnsup && !wuBlocked && !string.Equals(wuRes.Outcome, "REQUIRES_CONFIRMATION", StringComparison.OrdinalIgnoreCase);

                    string wuOutcome = wuAlready
                        ? "ALREADY_OPTIMIZED"
                        : wuBlocked
                            ? "BLOCKED"
                            : wuFailed
                                ? "FAILED"
                                : wuVerified
                                    ? (wuRes.RequiresRestart ? "REQUIRES_RESTART" : "APPLIED_AND_VERIFIED")
                                    : "SKIPPED";

                    var wuOpDto = new UnifiedDebloatOpResultDto
                    {
                        Id = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.CandidateId,
                        Title = "Disable Windows Automatic Updates (Persistent Control)",
                        Category = "Windows Update",
                        Action = "WindowsUpdateControl",
                        Outcome = wuOutcome,
                        Succeeded = wuOutcome is "APPLIED_AND_VERIFIED" or "ALREADY_OPTIMIZED" or "REQUIRES_RESTART",
                        Verified = wuRes.Verified,
                        AlreadyOptimized = wuAlready,
                        Unsupported = wuUnsup,
                        Blocked = wuBlocked,
                        Skipped = wuOutcome == "SKIPPED",
                        RequiresRestart = wuRes.RequiresRestart || wuOutcome == "REQUIRES_RESTART",
                        TargetValue = "NoAutoUpdate=1, AUOptions=1, DODownloadMode=0, BITS/wuauserv/UsoSvc Disabled",
                        Message = wuRes.Message,
                        TargetPath = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU\NoAutoUpdate",
                        ExecutionIdentity = wuRes.ExecutionIdentity,
                        TargetSid = activeSidDiag,
                        ExecutionMethod = "WindowsUpdateControlCoordinator (Policy + SCM + 6 Task Folders + SoftwareDistribution)"
                    };

                    response.Operations.Add(wuOpDto);
                    switch (wuOutcome)
                    {
                        case "ALREADY_OPTIMIZED":
                            response.AlreadyOptimizedCount++;
                            break;
                        case "APPLIED_AND_VERIFIED":
                            response.AppliedCount++;
                            response.VerifiedCount++;
                            response.ExecutedCount++;
                            break;
                        case "REQUIRES_RESTART":
                            response.AppliedCount++;
                            response.RequiresRestartCount++;
                            response.ExecutedCount++;
                            break;
                        case "BLOCKED":
                            response.BlockedCount++;
                            break;
                        case "FAILED":
                            response.FailedCount++;
                            response.ExecutedCount++;
                            break;
                        default:
                            if (wuUnsup) response.UnsupportedCount++;
                            response.SkippedCount++;
                            break;
                    }

                    _appsService.RecordHistory(new DebloatHistoryEntryDto
                    {
                        Kind = "WindowsUpdateControl",
                        TargetId = wuOpDto.Id,
                        Title = wuOpDto.Title,
                        Mechanism = wuOpDto.ExecutionMethod,
                        Outcome = wuOpDto.Outcome,
                        Verified = wuOpDto.Verified,
                        Message = wuOpDto.Message
                    });
                }
            }
            else
            {
                response.UpdatedWindowsUpdateStatus = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus();
            }

            _lastRunFailedCount = response.FailedCount + response.BlockedCount;
            int totalNonSuccess = response.FailedCount + response.BlockedCount + response.SkippedCount;
            response.AggregateState = SharedAggregateStates.ComputeAggregateState(
                response.VerifiedCount,
                response.AlreadyOptimizedCount,
                response.FailedCount + response.BlockedCount,
                response.RequiresRestartCount,
                rejectedCount: response.SkippedCount,
                unverifiedCount: 0);
            response.Success = response.FailedCount == 0 && response.BlockedCount == 0 && response.AggregateState != SharedAggregateStates.Failed;
            response.Status = (response.FailedCount > 0 || response.BlockedCount > 0)
                ? ((response.VerifiedCount + response.RequiresRestartCount + response.AlreadyOptimizedCount) > 0 ? "PARTIAL" : "FAILED")
                : response.RequiresRestartCount > 0 && response.VerifiedCount == 0
                    ? "PENDING_REBOOT"
                    : totalNonSuccess > 0 && (response.VerifiedCount + response.AlreadyOptimizedCount) > 0
                        ? "PARTIAL"
                        : response.AggregateState == SharedAggregateStates.NoEligibleOperations
                            ? "NO_ELIGIBLE_OPERATIONS"
                            : "COMPLETED";
            response.Message =
                $"Selected {response.SelectedCount}: {response.ExecutedCount} executed " +
                $"({response.VerifiedCount} applied & verified, {response.RequiresRestartCount} restart required, " +
                $"{response.AlreadyOptimizedCount} already optimal, {response.SkippedCount} skipped, " +
                $"{response.BlockedCount} blocked, {response.FailedCount} failed).";
            progress?.Invoke(95, "Rescanning Windows state for readback verification...");
            response.UpdatedCatalog = GetUnifiedCatalog(clearTransientFailures: false);
            progress?.Invoke(100, response.Message);
            return response;
        }

        private static string ResolveAliasId(string id) => id.ToLowerInvariant() switch
        {
            "debloat.privacy.telemetry" => "debloat.privacy.telemetry_keys",
            "debloat.advanced.edge_background" => "debloat.feature.edge_background_extensions_disable",
            "debloat.privacy.tailored" => "debloat.privacy.advertising",
            "debloat.disable_cortana" => "debloat.feature.cortana",
            "debloat.disable_widgets_feed" => "debloat.feature.widgets",
            _ => id
        };

        private static string ResolveToolboxGroup(UniversalOptimizationItemDto raw)
        {
            if (ToolboxGroupMap.TryGetValue(raw.Id, out var g)) return g;
            if (raw.Action.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase)) return "BLOATWARE";
            if (raw.Category.Contains("Privacy", StringComparison.OrdinalIgnoreCase)) return "PRIVACY";
            if (raw.Category.Contains("Windows UI", StringComparison.OrdinalIgnoreCase)) return "WINDOWS UI";
            if (raw.Category.Contains("Feature", StringComparison.OrdinalIgnoreCase)) return "FEATURES";
            if (raw.Category.Contains("Registry", StringComparison.OrdinalIgnoreCase)) return "REGISTRY";
            return string.Empty;
        }

        private static string MapEligibilityString(EligibilityState state) => state switch
        {
            EligibilityState.ELIGIBLE => "ELIGIBLE",
            EligibilityState.ALREADY_OPTIMIZED or EligibilityState.ALREADY_OPTIMAL => "ALREADY_OPTIMIZED",
            EligibilityState.UNSUPPORTED or EligibilityState.UNSUPPORTED_HARDWARE or EligibilityState.UNSUPPORTED_OS or EligibilityState.DRIVER_REQUIREMENT_NOT_MET => "UNSUPPORTED",
            EligibilityState.NOT_APPLICABLE => "NOT_APPLICABLE",
            EligibilityState.REQUIRES_ADMIN or EligibilityState.REQUIRES_ELEVATION => "REQUIRES_ADMIN",
            EligibilityState.PENDING_REBOOT => "PENDING_REBOOT",
            EligibilityState.PROTECTED_BY_POLICY => "PROTECTED",
            EligibilityState.FAILED or EligibilityState.FAILED_VALIDATION => "EXECUTION_FAILED",
            _ => "INELIGIBLE"
        };

        private static int OrderRank(string state) => state switch
        {
            "ELIGIBLE" => 0,
            "ALREADY_OPTIMIZED" => 1,
            "PENDING_REBOOT" => 2,
            "EXECUTION_FAILED" => 3,
            "REQUIRES_ADMIN" => 4,
            "BLOCKED" => 5,
            "PROTECTED" => 6,
            "UNSUPPORTED" => 7,
            "NOT_APPLICABLE" => 8,
            _ => 9
        };
    }
}
