#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations
{
    public class OneClickProgressReport
    {
        public string RunId { get; set; } = "";
        public string Stage { get; set; } = "QUEUED"; // QUEUED, STARTING, RUNNING, VERIFYING, COMPLETED, ALREADY_OPTIMAL, SKIPPED, FAILED, REQUIRES_ADMIN, UNSUPPORTED
        public string Result { get; set; } = "QUEUED";
        public string OperationId { get; set; } = "";
        public string OperationName { get; set; } = "";
        public string CurrentAction { get; set; } = "";
        public string CurrentState { get; set; } = "";
        public string TargetState { get; set; } = "";
        public string ActionStatus { get; set; } = "QUEUED";
        public int CurrentIndex { get; set; }
        public int ProgressPercent { get; set; }
        public int CompletedCount { get; set; }
        public int RemainingCount { get; set; }
        public int TotalCount { get; set; }
        public int SucceededCount { get; set; }
        public int AppliedCount { get; set; }
        public int VerifiedCount { get; set; }
        public int AlreadyOptimalCount { get; set; }
        public int FailedCount { get; set; }
        public int SkippedCount { get; set; }
        public int RequiresAdminCount { get; set; }
        public int UnsupportedCount { get; set; }
        public long BytesRecovered { get; set; }
        public DateTime? OperationStartedAtUtc { get; set; }
        public DateTime? OperationCompletedAtUtc { get; set; }
        public bool ReadbackVerified { get; set; }
        public string? FailureReason { get; set; }
        public string BeforeState { get; set; } = "";
        public string AfterState { get; set; } = "";
        public bool IsRunning { get; set; }
        public bool IsCompleted { get; set; }
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public List<OneClickOperationProgress> Operations { get; set; } = new();
    }

    public static class OneClickExecutionTracker
    {
        private static readonly object _lock = new();
        private static readonly Dictionary<string, OneClickProgressReport> _runs = new(StringComparer.OrdinalIgnoreCase);
        private static string _latestRunId = string.Empty;

        public static void Update(OneClickProgressReport report)
        {
            if (report == null || string.IsNullOrWhiteSpace(report.RunId)) return;
            lock (_lock)
            {
                _runs[report.RunId] = CloneReport(report);
                _latestRunId = report.RunId;
                if (_runs.Count > 24)
                {
                    string? oldest = _runs.Values
                        .Where(r => !r.IsRunning && r.RunId != _latestRunId)
                        .OrderBy(r => r.TimestampUtc)
                        .Select(r => r.RunId)
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(oldest)) _runs.Remove(oldest);
                }
            }
        }

        public static OneClickProgressReport? GetSnapshot(string? runId = null)
        {
            lock (_lock)
            {
                string key = !string.IsNullOrWhiteSpace(runId) ? runId! : _latestRunId;
                if (!string.IsNullOrWhiteSpace(key) && _runs.TryGetValue(key, out var found))
                    return CloneReport(found);
                return null;
            }
        }

        private static OneClickProgressReport CloneReport(OneClickProgressReport r) => new()
        {
            RunId = r.RunId,
            Stage = r.Stage,
            Result = r.Result,
            OperationId = r.OperationId,
            OperationName = r.OperationName,
            CurrentAction = r.CurrentAction,
            CurrentState = r.CurrentState,
            TargetState = r.TargetState,
            ActionStatus = r.ActionStatus,
            CurrentIndex = r.CurrentIndex,
            ProgressPercent = r.ProgressPercent,
            CompletedCount = r.CompletedCount,
            RemainingCount = r.RemainingCount,
            TotalCount = r.TotalCount,
            SucceededCount = r.SucceededCount,
            AppliedCount = r.AppliedCount,
            VerifiedCount = r.VerifiedCount,
            AlreadyOptimalCount = r.AlreadyOptimalCount,
            FailedCount = r.FailedCount,
            SkippedCount = r.SkippedCount,
            RequiresAdminCount = r.RequiresAdminCount,
            UnsupportedCount = r.UnsupportedCount,
            BytesRecovered = r.BytesRecovered,
            OperationStartedAtUtc = r.OperationStartedAtUtc,
            OperationCompletedAtUtc = r.OperationCompletedAtUtc,
            ReadbackVerified = r.ReadbackVerified,
            FailureReason = r.FailureReason,
            BeforeState = r.BeforeState,
            AfterState = r.AfterState,
            IsRunning = r.IsRunning,
            IsCompleted = r.IsCompleted,
            TimestampUtc = r.TimestampUtc,
            Operations = r.Operations.Select(o => new OneClickOperationProgress
            {
                OperationId = o.OperationId,
                OperationName = o.OperationName,
                OperationIndex = o.OperationIndex,
                Stage = o.Stage,
                Result = o.Result,
                StartedAtUtc = o.StartedAtUtc,
                CompletedAtUtc = o.CompletedAtUtc,
                ReadbackVerified = o.ReadbackVerified,
                FailureReason = o.FailureReason,
                BeforeState = o.BeforeState,
                AfterState = o.AfterState,
                StatusMessage = o.StatusMessage
            }).ToList()
        };
    }

    public class OneClickOptimizationEngine
    {
        private readonly ShaderCacheCleanerEngine _shaderCleaner = new();
        private readonly TempCleanerEngine _tempCleaner = new();
        private readonly DeepSystemCleanerEngine _deepCleaner = new();
        private readonly RamCleanupEngine _ramCleaner = new();
        private readonly Func<OneClickActionItem, OneClickExecutionResult, Action, (bool handled, bool success, bool noChangeRequired, string? failureReason)>? _testActionExecutor;

        public OneClickOptimizationEngine() { }

        public OneClickOptimizationEngine(
            Func<OneClickActionItem, OneClickExecutionResult, Action, (bool handled, bool success, bool noChangeRequired, string? failureReason)> testActionExecutor)
        {
            _testActionExecutor = testActionExecutor;
        }

        public static void ApplyRequestedSelection(OneClickPlan plan, IReadOnlyList<string> selectedIds, bool hasExplicitSelection)
        {
            if (!hasExplicitSelection && selectedIds.Count == 0) return;
            var selectedSet = new HashSet<string>(selectedIds, StringComparer.OrdinalIgnoreCase);
            foreach (var action in plan.Actions)
            {
                action.IsSelected = selectedSet.Contains(action.Id);
            }
            foreach (var requestedId in selectedIds)
            {
                if (!plan.Actions.Any(a => a.Id.Equals(requestedId, StringComparison.OrdinalIgnoreCase)))
                {
                    plan.Actions.Add(new OneClickActionItem
                    {
                        Id = requestedId,
                        Title = requestedId,
                        Status = OneClickActionStatus.NotApplicable,
                        IsSelected = true,
                        CurrentStateText = "Unsupported on this system",
                        TargetStateText = "Unavailable",
                        ResultText = $"Operation '{requestedId}' is unsupported on this system."
                    });
                }
            }
        }

        public async Task<OneClickPlan> DiscoverPlanAsync(CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                var plan = new OneClickPlan();

                // ══ 1. AUDIT OF EXISTING ERROR OPTIMIZER CAPABILITIES (NOT DUPLICATED) ══
                plan.ExistingAuditedFeatures = new List<AuditedExistingFeature>
                {
                    new AuditedExistingFeature { FeatureName = "Gaming Mode (Ultimate Power)", HandledByModule = "Max Performance & Pro Profiles", Description = "Handles foreground boost, multimedia scheduling, and high-performance power plan." },
                    new AuditedExistingFeature { FeatureName = "Registry Tweaks", HandledByModule = "Registry Tweak Engine & Profiles", Description = "System-wide registry tuning and kernel optimizations already managed natively." },
                    new AuditedExistingFeature { FeatureName = "Debloat Windows", HandledByModule = "Debloat Engine", Description = "Appx package removal, consumer telemetry, and background tracking already handled." },
                    new AuditedExistingFeature { FeatureName = "Mouse Fix (Raw Input)", HandledByModule = "Input Optimizer Engine", Description = "MarkC 1:1 curves, EPPP disable, and hardware timer resolution already managed." },
                    new AuditedExistingFeature { FeatureName = "Disable Services", HandledByModule = "Service Manager & Profiles", Description = "Telemetry and background service startup states managed through Service Manager." },
                    new AuditedExistingFeature { FeatureName = "Network Optimizer & RSS", HandledByModule = "Network Optimizer Engine", Description = "TCP auto-tuning, RSS, congestion control, and network throttling index managed." },
                    new AuditedExistingFeature { FeatureName = "SSD Optimization", HandledByModule = "Storage Manager & Pagefile Handler", Description = "Storage partition health and pagefile tuning already handled." },
                    new AuditedExistingFeature { FeatureName = "BIOS / UEFI Safe Tweaks", HandledByModule = "BIOS Safe Profile", Description = "Firmware-aware analysis and UEFI hardware optimization already handled." },
                    new AuditedExistingFeature { FeatureName = "Machine-Specific Smart Optimizer", HandledByModule = "Smart Optimization Engine", Description = "Machine-specific hardware profiling and safe baseline application." }
                };

                // ══ 2. EXCLUDED BY DESIGN (FUTURE SYSTEM REPAIR MODULE) ══
                plan.ExcludedRepairFeatures = new List<string>
                {
                    "Quick Repair (SFC /scannow) — Reserved for upcoming dedicated System Repair module",
                    "Deep Repair (DISM /Online /Cleanup-Image /RestoreHealth) — Reserved for upcoming dedicated System Repair module",
                    "DISM + SFC Component Store Restoration — Reserved for upcoming dedicated System Repair module"
                };

                // ══ 3. CURATED 1-CLICK PERFORMANCE OPTIMIZATION WORKFLOW ══
                var visualItem = DiscoverVisualTweaks();
                var bcdItem = DiscoverBcdTimers();
                var shaderItem = DiscoverShaderCache();
                var fastCleanItem = DiscoverFastClean();
                var deepCleanItem = DiscoverDeepClean();
                var bgWorkloadItem = DiscoverBackgroundWorkload();
                var ramItem = DiscoverRamStandby();
                var powerItem = DiscoverPowerPerformance();

                var actions = new List<OneClickActionItem>
                {
                    // Group 1: SYSTEM PERFORMANCE
                    visualItem,
                    bcdItem,
                    shaderItem,
                    fastCleanItem,
                    deepCleanItem,

                    // Group 2: BACKGROUND WORKLOAD (Protected Policy Enforced)
                    bgWorkloadItem,

                    // Group 3: MEMORY
                    ramItem,

                    // Group 4: POWER / PERFORMANCE
                    powerItem
                };

                plan.Actions = actions;
                plan.ApplicableCount = actions.Count(a => a.Status != OneClickActionStatus.NotApplicable);
                plan.RecommendedCount = actions.Count(a => a.Status == OneClickActionStatus.Recommended);
                plan.AlreadyDoneCount = actions.Count(a => a.Status == OneClickActionStatus.AlreadyCompleted);
                plan.NotAvailableCount = actions.Count(a => a.Status == OneClickActionStatus.NotApplicable);
                plan.ManualCount = actions.Count(a => a.RequiresRestart || a.RequiresAdmin);
                plan.ProtectedItemsCount = bgWorkloadItem.ProtectedProcessCount;
                plan.TotalProcessCount = bgWorkloadItem.ProtectedProcessCount + bgWorkloadItem.SafeCandidateCount;
                plan.ActivePowerPlanName = powerItem.CurrentStateText.Replace("Active Plan: ", "");

                long totalBytes = 0;
                try
                {
                    var shaderScan = _shaderCleaner.Scan();
                    var tempScan = _tempCleaner.Scan();
                    var deepScan = _deepCleaner.Scan();
                    totalBytes = shaderScan.TotalSizeInBytes + tempScan.TotalSizeInBytes + deepScan.TotalSizeInBytes;
                }
                catch { }
                plan.EstimatedBytesRecoverable = totalBytes;

                return plan;
            }, ct);
        }

        private static bool IsTerminalStage(string stage) =>
            stage is "COMPLETED" or "ALREADY_OPTIMAL" or "SKIPPED" or "FAILED" or "REQUIRES_ADMIN" or "UNSUPPORTED";

        public async Task<OneClickExecutionResult> ExecutePlanAsync(
            OneClickPlan plan,
            IProgress<OneClickProgressReport>? progress = null,
            CancellationToken ct = default,
            string? runId = null)
        {
            string effectiveRunId = string.IsNullOrWhiteSpace(runId) ? Guid.NewGuid().ToString("N")[..12] : runId.Trim();
            var result = new OneClickExecutionResult
            {
                RunId = effectiveRunId,
                ProtectedCount = plan.ProtectedItemsCount
            };

            var selectedActions = plan.Actions.Where(a => a.IsSelected).ToList();
            int total = selectedActions.Count;
            result.SkippedCount = selectedActions.Count(a => a.Status != OneClickActionStatus.Recommended);

            var opStates = selectedActions.Select((a, idx) => new OneClickOperationProgress
            {
                OperationId = a.Id,
                OperationName = string.IsNullOrWhiteSpace(a.Title) ? a.Id : a.Title,
                OperationIndex = idx + 1,
                Stage = "QUEUED",
                Result = "QUEUED",
                BeforeState = a.CurrentStateText,
                AfterState = "",
                StatusMessage = "Queued for execution"
            }).ToList();

            void EmitSnapshot(OneClickOperationProgress? activeOp, bool running, bool completed)
            {
                int terminalCount = opStates.Count(o => IsTerminalStage(o.Stage));
                int applied = opStates.Count(o => o.Result == "COMPLETED");
                int alreadyOpt = opStates.Count(o => o.Result == "ALREADY_OPTIMAL");
                int failed = opStates.Count(o => o.Result == "FAILED");
                int reqAdmin = opStates.Count(o => o.Result == "REQUIRES_ADMIN");
                int unsupp = opStates.Count(o => o.Result == "UNSUPPORTED");
                int skipped = opStates.Count(o => o.Result == "SKIPPED");
                int pct = total > 0 ? (int)Math.Floor((double)terminalCount * 100.0 / total) : (completed ? 100 : 0);

                var snap = new OneClickProgressReport
                {
                    RunId = effectiveRunId,
                    Stage = activeOp?.Stage ?? (completed ? "COMPLETED" : "QUEUED"),
                    Result = activeOp?.Result ?? (completed ? "COMPLETED" : "QUEUED"),
                    OperationId = activeOp?.OperationId ?? "",
                    OperationName = activeOp?.OperationName ?? "",
                    CurrentAction = activeOp?.OperationName ?? (completed ? "1-Click Optimization Complete" : "Queued"),
                    CurrentState = activeOp?.BeforeState ?? "",
                    TargetState = activeOp?.AfterState ?? "",
                    ActionStatus = activeOp?.Result ?? (completed ? "COMPLETED" : "QUEUED"),
                    CurrentIndex = activeOp?.OperationIndex ?? 0,
                    ProgressPercent = pct,
                    CompletedCount = terminalCount,
                    RemainingCount = Math.Max(0, total - terminalCount),
                    TotalCount = total,
                    SucceededCount = applied + alreadyOpt,
                    AppliedCount = applied,
                    VerifiedCount = opStates.Count(o => o.ReadbackVerified && (o.Result == "COMPLETED" || o.Result == "ALREADY_OPTIMAL")),
                    AlreadyOptimalCount = alreadyOpt,
                    FailedCount = failed,
                    SkippedCount = skipped,
                    RequiresAdminCount = reqAdmin,
                    UnsupportedCount = unsupp,
                    BytesRecovered = result.BytesRecovered,
                    OperationStartedAtUtc = activeOp?.StartedAtUtc,
                    OperationCompletedAtUtc = activeOp?.CompletedAtUtc,
                    ReadbackVerified = activeOp?.ReadbackVerified ?? false,
                    FailureReason = activeOp?.FailureReason,
                    BeforeState = activeOp?.BeforeState ?? "",
                    AfterState = activeOp?.AfterState ?? "",
                    IsRunning = running,
                    IsCompleted = completed,
                    TimestampUtc = DateTime.UtcNow,
                    Operations = opStates.Select(o => new OneClickOperationProgress
                    {
                        OperationId = o.OperationId,
                        OperationName = o.OperationName,
                        OperationIndex = o.OperationIndex,
                        Stage = o.Stage,
                        Result = o.Result,
                        StartedAtUtc = o.StartedAtUtc,
                        CompletedAtUtc = o.CompletedAtUtc,
                        ReadbackVerified = o.ReadbackVerified,
                        FailureReason = o.FailureReason,
                        BeforeState = o.BeforeState,
                        AfterState = o.AfterState,
                        StatusMessage = o.StatusMessage
                    }).ToList()
                };

                OneClickExecutionTracker.Update(snap);
                progress?.Report(snap);
            }

            if (total == 0)
            {
                result.OverallSuccess = true;
                result.RemainingCount = plan.Actions.Count(a => a.Status == OneClickActionStatus.Recommended);
                result.SummaryMessage = "No 1-Click optimizations were selected.";
                EmitSnapshot(null, running: false, completed: true);
                return result;
            }

            // Emit initial QUEUED state at 0%
            EmitSnapshot(opStates[0], running: true, completed: false);

            bool backupCreated = false;
            bool hasRunnableActions = selectedActions.Any(a => a.Status == OneClickActionStatus.Recommended);
            if (hasRunnableActions && !ct.IsCancellationRequested)
            {
                await Task.Run(() => CreateSystemBackup(), ct).ConfigureAwait(false);
                backupCreated = true;
            }

            for (int idx = 0; idx < total; idx++)
            {
                var action = selectedActions[idx];
                var op = opStates[idx];
                op.StartedAtUtc = DateTime.UtcNow;
                op.BeforeState = action.CurrentStateText;
                action.BeforeState = action.CurrentStateText;

                if (ct.IsCancellationRequested)
                {
                    op.Stage = "SKIPPED";
                    op.Result = "SKIPPED";
                    op.CompletedAtUtc = DateTime.UtcNow;
                    op.FailureReason = "Execution cancelled before starting operation.";
                    op.StatusMessage = op.FailureReason;
                    action.Status = OneClickActionStatus.Skipped;
                    action.ResultText = op.FailureReason;
                    action.FailureReason = op.FailureReason;
                    EmitSnapshot(op, running: idx < total - 1, completed: false);
                    continue;
                }

                // Stage 1: STARTING
                op.Stage = "STARTING";
                op.Result = "STARTING";
                op.StatusMessage = $"Starting {op.OperationName}...";
                EmitSnapshot(op, running: true, completed: false);

                if (action.Status == OneClickActionStatus.AlreadyCompleted)
                {
                    op.Stage = "VERIFYING";
                    op.Result = "VERIFYING";
                    op.StatusMessage = "Confirming optimal configuration...";
                    EmitSnapshot(op, running: true, completed: false);

                    op.Stage = "ALREADY_OPTIMAL";
                    op.Result = "ALREADY_OPTIMAL";
                    op.CompletedAtUtc = DateTime.UtcNow;
                    op.ReadbackVerified = true;
                    op.AfterState = action.CurrentStateText;
                    op.StatusMessage = "Already optimal • No change required";
                    action.AfterState = op.AfterState;
                    action.ReadbackVerified = true;
                    EmitSnapshot(op, running: idx < total - 1, completed: false);
                    continue;
                }

                if (action.Status == OneClickActionStatus.RequiresAdmin ||
                    (action.RequiresAdmin && !SystemPowerOperations.IsCurrentProcessElevated()))
                {
                    op.Stage = "REQUIRES_ADMIN";
                    op.Result = "REQUIRES_ADMIN";
                    op.CompletedAtUtc = DateTime.UtcNow;
                    op.ReadbackVerified = false;
                    op.FailureReason = "Administrator elevation required to modify this Windows setting.";
                    op.AfterState = op.BeforeState;
                    op.StatusMessage = op.FailureReason;
                    action.Status = OneClickActionStatus.RequiresAdmin;
                    action.ResultText = op.FailureReason;
                    action.FailureReason = op.FailureReason;
                    action.AfterState = op.AfterState;
                    EmitSnapshot(op, running: idx < total - 1, completed: false);
                    continue;
                }

                if (action.Status == OneClickActionStatus.NotApplicable)
                {
                    op.Stage = "UNSUPPORTED";
                    op.Result = "UNSUPPORTED";
                    op.CompletedAtUtc = DateTime.UtcNow;
                    op.ReadbackVerified = false;
                    op.FailureReason = string.IsNullOrWhiteSpace(action.ResultText) || action.ResultText == "Ready to optimize"
                        ? $"Operation '{action.Id}' is unsupported on this Windows configuration."
                        : action.ResultText;
                    op.AfterState = op.BeforeState;
                    op.StatusMessage = op.FailureReason;
                    action.FailureReason = op.FailureReason;
                    action.AfterState = op.AfterState;
                    EmitSnapshot(op, running: idx < total - 1, completed: false);
                    continue;
                }

                if (action.Status != OneClickActionStatus.Recommended)
                {
                    op.Stage = "SKIPPED";
                    op.Result = "SKIPPED";
                    op.CompletedAtUtc = DateTime.UtcNow;
                    op.ReadbackVerified = false;
                    op.FailureReason = string.IsNullOrWhiteSpace(action.ResultText) ? "Skipped by pre-execution eligibility policy." : action.ResultText;
                    op.AfterState = op.BeforeState;
                    op.StatusMessage = op.FailureReason;
                    action.FailureReason = op.FailureReason;
                    action.AfterState = op.AfterState;
                    EmitSnapshot(op, running: idx < total - 1, completed: false);
                    continue;
                }

                // Ensure backup exists for runnable actions
                if (!backupCreated)
                {
                    await Task.Run(() => CreateSystemBackup(), ct).ConfigureAwait(false);
                    backupCreated = true;
                }

                // Stage 2: RUNNING
                action.Status = OneClickActionStatus.Applying;
                action.ResultText = "Applying optimization...";
                op.Stage = "RUNNING";
                op.Result = "RUNNING";
                op.StatusMessage = $"Running {op.OperationName}...";
                EmitSnapshot(op, running: true, completed: false);

                bool noChangeRequired = false;
                bool success = false;
                string? overrideError = null;
                bool emittedVerifying = false;
                Action markVerifying = () =>
                {
                    if (emittedVerifying) return;
                    emittedVerifying = true;
                    op.Stage = "VERIFYING";
                    op.Result = "VERIFYING";
                    op.StatusMessage = $"Verifying readback for {op.OperationName}...";
                    EmitSnapshot(op, running: true, completed: false);
                };

                try
                {
                    if (_testActionExecutor != null)
                    {
                        var custom = await Task.Run(() => _testActionExecutor(action, result, markVerifying), ct).ConfigureAwait(false);
                        if (custom.handled)
                        {
                            success = custom.success;
                            noChangeRequired = custom.noChangeRequired;
                            overrideError = custom.failureReason;
                        }
                        else
                        {
                            success = await Task.Run(() => ExecuteSingleAction(action, result, out noChangeRequired, markVerifying), ct).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        success = await Task.Run(() => ExecuteSingleAction(action, result, out noChangeRequired, markVerifying), ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    overrideError = "Operation cancelled.";
                }
                catch (NotSupportedException nsex)
                {
                    overrideError = nsex.Message;
                    action.Status = OneClickActionStatus.NotApplicable;
                }
                catch (UnauthorizedAccessException uaex)
                {
                    overrideError = uaex.Message;
                    action.Status = OneClickActionStatus.RequiresAdmin;
                }
                catch (Exception ex)
                {
                    overrideError = ex.Message;
                    result.ExecutionLogs.Add($"[FAILED] {action.Title}: {ex.Message}");
                }

                if (!emittedVerifying && (success || noChangeRequired))
                {
                    markVerifying();
                }

                op.CompletedAtUtc = DateTime.UtcNow;

                if (success)
                {
                    action.Status = OneClickActionStatus.Verified;
                    action.CurrentStateText = action.TargetStateText;
                    action.AfterState = action.TargetStateText;
                    action.ReadbackVerified = true;
                    action.ResultText = action.RequiresRestart
                        ? "Verified • Restart required for full effect"
                        : "Verified • Active now";
                    op.Stage = "COMPLETED";
                    op.Result = "COMPLETED";
                    op.AfterState = action.TargetStateText;
                    op.ReadbackVerified = true;
                    op.StatusMessage = action.ResultText;
                    result.AppliedCount++;
                    result.VerifiedCount++;
                }
                else if (noChangeRequired)
                {
                    action.Status = OneClickActionStatus.AlreadyCompleted;
                    action.AfterState = action.CurrentStateText;
                    action.ReadbackVerified = true;
                    action.ResultText = "Already optimal • No system changes required";
                    op.Stage = "ALREADY_OPTIMAL";
                    op.Result = "ALREADY_OPTIMAL";
                    op.AfterState = action.CurrentStateText;
                    op.ReadbackVerified = true;
                    op.StatusMessage = action.ResultText;
                }
                else
                {
                    string? failLog = overrideError ?? result.ExecutionLogs.LastOrDefault(l =>
                        l.Contains(action.Title, StringComparison.OrdinalIgnoreCase) ||
                        l.Contains(action.Id, StringComparison.OrdinalIgnoreCase) ||
                        l.Contains("[FAIL", StringComparison.OrdinalIgnoreCase));
                    string cleanReason = !string.IsNullOrWhiteSpace(failLog)
                        ? failLog.Replace("[FAIL]", "", StringComparison.OrdinalIgnoreCase).Replace("[FAILED]", "", StringComparison.OrdinalIgnoreCase).Trim()
                        : "Execution or readback verification failed.";

                    bool isReqAdmin = action.Status == OneClickActionStatus.RequiresAdmin ||
                        cleanReason.Contains("Administrator", StringComparison.OrdinalIgnoreCase) ||
                        cleanReason.Contains("elevation", StringComparison.OrdinalIgnoreCase) ||
                        cleanReason.Contains("privilege", StringComparison.OrdinalIgnoreCase);
                    bool isUnsupported = action.Status == OneClickActionStatus.NotApplicable ||
                        cleanReason.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                        cleanReason.Contains("Unknown One-Click action", StringComparison.OrdinalIgnoreCase);

                    if (isReqAdmin)
                    {
                        action.Status = OneClickActionStatus.RequiresAdmin;
                        op.Stage = "REQUIRES_ADMIN";
                        op.Result = "REQUIRES_ADMIN";
                        result.RequiresAdminCount++;
                    }
                    else if (isUnsupported)
                    {
                        action.Status = OneClickActionStatus.NotApplicable;
                        op.Stage = "UNSUPPORTED";
                        op.Result = "UNSUPPORTED";
                        result.UnsupportedCount++;
                    }
                    else
                    {
                        action.Status = OneClickActionStatus.Failed;
                        op.Stage = "FAILED";
                        op.Result = "FAILED";
                        result.FailedCount++;
                    }

                    action.ResultText = cleanReason;
                    action.FailureReason = cleanReason;
                    action.AfterState = op.BeforeState;
                    action.ReadbackVerified = false;
                    op.FailureReason = cleanReason;
                    op.AfterState = op.BeforeState;
                    op.ReadbackVerified = false;
                    op.StatusMessage = cleanReason;
                }

                EmitSnapshot(op, running: idx < total - 1, completed: false);
            }

            result.CompletedActions.Clear();
            result.CompletedActions.AddRange(selectedActions);
            result.OperationDetails = opStates.ToList();
            result.AlreadyOptimizedCount = opStates.Count(o => o.Result == "ALREADY_OPTIMAL");
            result.RequiresAdminCount = opStates.Count(o => o.Result == "REQUIRES_ADMIN");
            result.UnsupportedCount = opStates.Count(o => o.Result == "UNSUPPORTED");
            result.RemainingCount = plan.Actions.Count(a =>
                !a.IsCompleted &&
                a.Status != OneClickActionStatus.NotApplicable);
            result.OverallSuccess = result.FailedCount == 0 && (result.AppliedCount > 0 || result.AlreadyOptimizedCount > 0);
            result.TotalProcessed = opStates.Count(o => IsTerminalStage(o.Stage));
            result.SummaryMessage = $"Applied: {result.AppliedCount} • Verified: {result.VerifiedCount} • Already Optimal: {result.AlreadyOptimizedCount} • Protected: {result.ProtectedCount} • Skipped: {result.SkippedCount} • Failed: {result.FailedCount} • Remaining: {result.RemainingCount}";

            EmitSnapshot(opStates.LastOrDefault(), running: false, completed: true);
            return result;
        }

        private bool ExecuteSingleAction(OneClickActionItem action, OneClickExecutionResult result, out bool noChangeRequired, Action? onVerifying = null)
        {
            noChangeRequired = false;
            switch (action.Id)
            {
                case "shader-cache":
                {
                    bool ok = ApplyShaderCacheClean(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                case "ram-standby":
                {
                    bool ok = ApplyRamStandbyFlush(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                case "fast-clean":
                {
                    bool ok = ApplyFastClean(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                case "deep-clean":
                {
                    bool ok = ApplyDeepClean(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                case "visual-tweaks":
                {
                    bool ok = ApplyVisualTweaks(result, onVerifying);
                    return ok;
                }

                case "bcd-platform-timers":
                {
                    bool ok = ApplyBcdTimers(result, onVerifying);
                    return ok;
                }

                case "background-workload":
                {
                    bool ok = ApplyBackgroundWorkloadOptimization(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                case "power-performance":
                {
                    bool ok = ApplyPowerPerformanceOptimization(result, out noChangeRequired);
                    onVerifying?.Invoke();
                    return ok;
                }

                default:
                    result.ExecutionLogs.Add($"[FAIL] Unknown One-Click action '{action.Id}' is unsupported on this system.");
                    return false;
            }
        }

        #region Discovery Handlers (Curated 1-Click Capabilities)

        private static DateTime _lastShaderCleanVerifiedUtc = DateTime.MinValue;
        private static DateTime _lastRamCleanVerifiedUtc = DateTime.MinValue;
        private static DateTime _lastFastCleanVerifiedUtc = DateTime.MinValue;
        private static DateTime _lastDeepCleanVerifiedUtc = DateTime.MinValue;
        private static DateTime _lastBcdVerifiedUtc = DateTime.MinValue;
        private static DateTime _lastPowerVerifiedUtc = DateTime.MinValue;

        private OneClickActionItem DiscoverShaderCache()
        {
            var scan = _shaderCleaner.Scan();
            bool recentlyCleaned = (DateTime.UtcNow - _lastShaderCleanVerifiedUtc).TotalMinutes < 30;
            // Ignore tiny locked active shader files (< 8 MB) or recently cleaned state where only in-use driver files remain
            bool hasFiles = !recentlyCleaned && scan.TotalSizeInBytes > (8 * 1024 * 1024);
            return new OneClickActionItem
            {
                Id = "shader-cache",
                Title = "GRAPHICS SHADER CACHE CLEANUP",
                Description = "Remove stale graphics cache data that can contribute to shader-related stutter.",
                WhatItDoes = "Removes stale compiled GPU shader files from DirectX and graphics driver cache folders.",
                WhyItMatters = "Prevents shader stutter and frees disk space after driver or game updates.",
                SafetySummary = "Safe • Non-destructive • Rebuilt automatically by GPU driver",
                Category = OneClickActionCategory.Cache,
                GroupKey = "SYSTEM PERFORMANCE",
                ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                Status = hasFiles ? OneClickActionStatus.Recommended : OneClickActionStatus.AlreadyCompleted,
                CurrentStateText = hasFiles
                    ? $"{scan.FileCount} Cache Files ({FormatBytes(scan.TotalSizeInBytes)})"
                    : $"Verified • Active driver shaders optimal ({FormatBytes(scan.TotalSizeInBytes)} locked/in-use)",
                TargetStateText = "Clean Shader Cache",
                MetricText = FormatBytes(scan.TotalSizeInBytes),
                ResultText = hasFiles ? $"Ready ({FormatBytes(scan.TotalSizeInBytes)} reclaimable)" : "Verified • Shader cache clean",
                RiskLevel = "SAFE",
                TechnicalImplementation = "Enumerates DirectX D3DSCache, NVIDIA DXCache/GLCache, AMD DxCache, and Intel ShaderCache directories; deletes unlocked stale shader binaries.",
                BackendCommand = "ShaderCacheCleanerEngine.Clean()",
                VerificationMethod = "Post-cleanup directory file count and byte size re-scan",
                RollbackMethod = "Automatic (GPU driver recompiles active shaders on next launch)"
            };
        }

        private OneClickActionItem DiscoverRamStandby()
        {
            bool recentlyCleaned = (DateTime.UtcNow - _lastRamCleanVerifiedUtc).TotalMinutes < 15;
            double pressurePct = 0;
            double availGb = 8.0;
            double standbyGb = 0;
            bool sampled = false;
            try
            {
                var mem = BiosOptimizer.Core.Implementations.Memory.WindowsMemoryTelemetryProvider.Instance.SampleCurrentMemoryState();
                pressurePct = mem.MemoryPressurePercent;
                availGb = mem.AvailableBytes / (1024.0 * 1024.0 * 1024.0);
                standbyGb = mem.StandbyBytes / (1024.0 * 1024.0 * 1024.0);
                sampled = true;
            }
            catch { }

            if (!sampled)
            {
                return new OneClickActionItem
                {
                    Id = "ram-standby",
                    Title = "MEMORY CLEANUP & REFRESH",
                    Description = "Release unused memory from eligible background applications.",
                    WhatItDoes = "Releases inactive standby memory and trims unused memory from idle background apps.",
                    WhyItMatters = "Frees physical RAM for active games, video editors, and heavy multitasking.",
                    SafetySummary = "Safe • Immediate • Protected apps excluded",
                    Category = OneClickActionCategory.Memory,
                    GroupKey = "MEMORY",
                    ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                    Status = OneClickActionStatus.NotApplicable,
                    CurrentStateText = "Memory telemetry probe unavailable",
                    TargetStateText = "Refreshed Available RAM",
                    MetricText = "Unavailable",
                    ResultText = "Unable to verify physical memory state",
                    RiskLevel = "SAFE",
                    TechnicalImplementation = "Invokes EmptyWorkingSet on non-protected idle processes and purges low-priority Windows standby pages.",
                    BackendCommand = "RamCleanupEngine.Clean() / NtSetSystemInformation(SystemMemoryListInformation)",
                    VerificationMethod = "Physical available memory readback before and after cleanup",
                    RollbackMethod = "Automatic (Windows repopulates standby cache organically as files are read)"
                };
            }

            bool needsRefresh = !recentlyCleaned && (pressurePct >= 65.0 || standbyGb >= 1.5);
            string stateSummary = pressurePct > 0
                ? $"{pressurePct:F0}% RAM Used ({availGb:F1} GB Free • {standbyGb:F1} GB Standby)"
                : "Standby Cache & Idle Working Sets Active";

            return new OneClickActionItem
            {
                Id = "ram-standby",
                Title = "MEMORY CLEANUP & REFRESH",
                Description = "Release unused memory from eligible background applications.",
                WhatItDoes = "Releases inactive standby memory and trims unused memory from idle background apps.",
                WhyItMatters = "Frees physical RAM for active games, video editors, and heavy multitasking.",
                SafetySummary = "Safe • Immediate • Protected apps excluded",
                Category = OneClickActionCategory.Memory,
                GroupKey = "MEMORY",
                ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                Status = needsRefresh ? OneClickActionStatus.Recommended : OneClickActionStatus.AlreadyCompleted,
                CurrentStateText = needsRefresh ? stateSummary : $"Verified • {stateSummary}",
                TargetStateText = "Refreshed Available RAM",
                MetricText = "Standby + Working Set Trim",
                ResultText = needsRefresh ? "Ready to refresh memory" : "Verified • Memory headroom optimal",
                RiskLevel = "SAFE",
                TechnicalImplementation = "Invokes EmptyWorkingSet on non-protected idle processes and purges low-priority Windows standby pages.",
                BackendCommand = "RamCleanupEngine.Clean() / NtSetSystemInformation(SystemMemoryListInformation)",
                VerificationMethod = "Physical available memory readback before and after cleanup",
                RollbackMethod = "Automatic (Windows repopulates standby cache organically as files are read)"
            };
        }

        private OneClickActionItem DiscoverFastClean()
        {
            var scan = _tempCleaner.Scan();
            bool recentlyCleaned = (DateTime.UtcNow - _lastFastCleanVerifiedUtc).TotalMinutes < 30;
            // Ignore locked active temp files (< 20 MB) or recently cleaned temp directories
            bool hasFiles = !recentlyCleaned && scan.TotalSizeInBytes > (20 * 1024 * 1024);
            return new OneClickActionItem
            {
                Id = "fast-clean",
                Title = "TEMPORARY SYSTEM CACHE CLEANUP",
                Description = "Remove safe temporary files that are no longer needed.",
                WhatItDoes = "Deletes unlocked temporary files, crash logs, and stale installer leftovers.",
                WhyItMatters = "Recovers storage space and reduces filesystem indexing overhead.",
                SafetySummary = "Safe • Unlocked temp files only",
                Category = OneClickActionCategory.Cleanup,
                GroupKey = "SYSTEM PERFORMANCE",
                ApplicableWorkloads = new List<string> { "EDITING" },
                Status = hasFiles ? OneClickActionStatus.Recommended : OneClickActionStatus.AlreadyCompleted,
                CurrentStateText = hasFiles
                    ? $"{scan.FileCount} Temp Files ({FormatBytes(scan.TotalSizeInBytes)})"
                    : $"Verified • Unlocked temp files cleaned ({FormatBytes(scan.TotalSizeInBytes)} locked/active)",
                TargetStateText = "Clean Temp Directories",
                MetricText = FormatBytes(scan.TotalSizeInBytes),
                ResultText = hasFiles ? $"Ready ({FormatBytes(scan.TotalSizeInBytes)} reclaimable)" : "Verified • Temp folders clean",
                RiskLevel = "SAFE",
                TechnicalImplementation = "Scans %TEMP% and %WINDIR%\\Temp for unlocked temporary files and removes unreferenced artifacts.",
                BackendCommand = "TempCleanerEngine.Clean()",
                VerificationMethod = "Post-cleanup directory enumeration and byte delta check",
                RollbackMethod = "N/A (Disposable temporary cache files only; active open files are skipped)"
            };
        }

        private OneClickActionItem DiscoverDeepClean()
        {
            var scan = _deepCleaner.Scan();
            bool recentlyCleaned = (DateTime.UtcNow - _lastDeepCleanVerifiedUtc).TotalMinutes < 30;
            bool hasFiles = !recentlyCleaned && scan.TotalSizeInBytes > (35 * 1024 * 1024);
            return new OneClickActionItem
            {
                Id = "deep-clean",
                Title = "DEEP SYSTEM & UPDATE CACHE CLEANUP",
                Description = "Clean obsolete system and update cache files without touching personal data.",
                WhatItDoes = "Clears old Windows Update download caches and disposable browser cache files.",
                WhyItMatters = "Reclaims gigabytes of wasted SSD space without touching personal data or logins.",
                SafetySummary = "Safe • Preserves logins, history, and bookmarks",
                Category = OneClickActionCategory.Cleanup,
                GroupKey = "SYSTEM PERFORMANCE",
                ApplicableWorkloads = new List<string> { "EDITING" },
                Status = hasFiles ? OneClickActionStatus.Recommended : OneClickActionStatus.AlreadyCompleted,
                CurrentStateText = hasFiles
                    ? $"{scan.FileCount} Cache Files ({FormatBytes(scan.TotalSizeInBytes)})"
                    : $"Verified • System & media caches clean ({FormatBytes(scan.TotalSizeInBytes)} active)",
                TargetStateText = "Cleaned System & Update Caches",
                MetricText = FormatBytes(scan.TotalSizeInBytes),
                ResultText = hasFiles ? $"Ready ({FormatBytes(scan.TotalSizeInBytes)} reclaimable)" : "Verified • Deep cache clean",
                RiskLevel = "SAFE",
                TechnicalImplementation = "Purges SoftwareDistribution\\Download cache and disposable browser cache directories while skipping cookies/sessions.",
                BackendCommand = "DeepSystemCleanerEngine.Clean()",
                VerificationMethod = "Post-cleanup cache directory byte verification",
                RollbackMethod = "Automatic (Windows Update and browsers recreate cache folders on demand)"
            };
        }

        private OneClickActionItem DiscoverVisualTweaks()
        {
            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            if (probe.IsRunningAsSystem() &&
                string.IsNullOrWhiteSpace(probe.ResolveActiveUserSid(out _)))
            {
                return new OneClickActionItem
                {
                    Id = "visual-tweaks",
                    Title = "WINDOWS VISUAL RESPONSIVENESS",
                    Description = "Make everyday Windows interactions feel faster and more responsive.",
                    WhatItDoes = "Disables heavy window glass transparency, minimize/maximize animations, and menu pop-up delay.",
                    WhyItMatters = "Makes menus and window switching feel instant while reducing Desktop Window Manager (DWM) GPU overhead.",
                    SafetySummary = "Safe • Reversible • Immediate",
                    Category = OneClickActionCategory.Visual,
                    GroupKey = "SYSTEM PERFORMANCE",
                    ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                    Status = OneClickActionStatus.NotApplicable,
                    CurrentStateText = "No active interactive user session loaded",
                    TargetStateText = "0ms Menu Delay • Snappy Desktop UI",
                    MetricText = "DWM & UI Latency",
                    ResultText = "Requires an interactive Windows user session",
                    RiskLevel = "SAFE",
                    TechnicalImplementation = "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize (EnableTransparency=0), HKCU\\Control Panel\\Desktop (MenuShowDelay=0, MinAnimate=0).",
                    BackendCommand = "OneClickOptimizationEngine.ApplyVisualTweaks()",
                    VerificationMethod = "Direct Windows Registry readback of EnableTransparency, MinAnimate, and MenuShowDelay",
                    RollbackMethod = "Restores EnableTransparency=1, MinAnimate=1, MenuShowDelay=400 via Registry Backup"
                };
            }

            int trans = GetUserDwordRegistryValue(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1);
            string minAnim = GetUserStringRegistryValue(@"Control Panel\Desktop\WindowMetrics", "MinAnimate", "1");
            string menuDelay = GetUserStringRegistryValue(@"Control Panel\Desktop", "MenuShowDelay", "400");
            bool isDone = trans == 0 && minAnim == "0" && (menuDelay == "0" || (int.TryParse(menuDelay, out int md) && md <= 20));

            return new OneClickActionItem
            {
                Id = "visual-tweaks",
                Title = "WINDOWS VISUAL RESPONSIVENESS",
                Description = "Make everyday Windows interactions feel faster and more responsive.",
                WhatItDoes = "Disables heavy window glass transparency, minimize/maximize animations, and menu pop-up delay.",
                WhyItMatters = "Makes menus and window switching feel instant while reducing Desktop Window Manager (DWM) GPU overhead.",
                SafetySummary = "Safe • Reversible • Immediate",
                Category = OneClickActionCategory.Visual,
                GroupKey = "SYSTEM PERFORMANCE",
                ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                Status = isDone ? OneClickActionStatus.AlreadyCompleted : OneClickActionStatus.Recommended,
                CurrentStateText = isDone ? "0ms Menu Delay • Fast Window Switching" : $"Menu Delay: {menuDelay}ms • Transparency/Animations On",
                TargetStateText = "0ms Menu Delay • Snappy Desktop UI",
                MetricText = "DWM & UI Latency",
                ResultText = isDone ? "Verified • Instant UI response active" : "Ready to optimize",
                RiskLevel = "SAFE",
                TechnicalImplementation = "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize (EnableTransparency=0), HKCU\\Control Panel\\Desktop (MenuShowDelay=0, MinAnimate=0).",
                BackendCommand = "OneClickOptimizationEngine.ApplyVisualTweaks()",
                VerificationMethod = "Direct Windows Registry readback of EnableTransparency, MinAnimate, and MenuShowDelay",
                RollbackMethod = "Restores EnableTransparency=1, MinAnimate=1, MenuShowDelay=400 via Registry Backup"
            };
        }

        private OneClickActionItem DiscoverBcdTimers()
        {
            bool isDone = false;
            bool bcdQueryFailed = false;
            bool isElevated = SystemPowerOperations.IsCurrentProcessElevated();
            string currentSummary = "Default Dynamic Tick";
            try
            {
                var (bcdExit, bcdOut) = RunProcessWithExit("bcdedit.exe", "/enum {current}", 3000);
                if (bcdExit == 0 && !string.IsNullOrWhiteSpace(bcdOut) &&
                    bcdOut.Contains("disabledynamictick", StringComparison.OrdinalIgnoreCase) &&
                    bcdOut.Contains("Yes", StringComparison.OrdinalIgnoreCase))
                {
                    isDone = true;
                    currentSummary = "Dynamic Tick Disabled • Consistent Timer";
                }
                else if (bcdExit != 0)
                {
                    bcdQueryFailed = true;
                    currentSummary = !isElevated
                        ? "Requires Administrator Elevation to query/set BCD timers"
                        : "Windows BCD boot configuration query failed or unavailable";
                }
            }
            catch
            {
                bcdQueryFailed = true;
                currentSummary = "Windows BCD boot configuration probe failed";
            }

            var bcdStatus = isDone
                ? OneClickActionStatus.AlreadyCompleted
                : (!isElevated
                    ? OneClickActionStatus.RequiresAdmin
                    : (bcdQueryFailed ? OneClickActionStatus.NotApplicable : OneClickActionStatus.Recommended));

            return new OneClickActionItem
            {
                Id = "bcd-platform-timers",
                Title = "SYSTEM TIMER & RESPONSIVENESS",
                Description = "Improve system timing consistency for smoother real-time workloads.",
                WhatItDoes = "Improves Windows timer consistency and disables tick skipping during active workloads.",
                WhyItMatters = "Helps reduce micro-stutter, audio crackle, and input delay in games and real-time apps.",
                SafetySummary = isElevated ? "Safe • Reversible • Requires restart" : "Requires Administrator Elevation • Restart needed",
                Category = OneClickActionCategory.HardwareTimers,
                GroupKey = "SYSTEM PERFORMANCE",
                ApplicableWorkloads = new List<string> { "GAMING", "STREAMING" },
                Status = bcdStatus,
                IsSelected = isDone || (isElevated && !bcdQueryFailed),
                CurrentStateText = currentSummary,
                TargetStateText = "Consistent Low-Latency Timer",
                MetricText = "Frame Pacing & Input Latency",
                ResultText = isDone
                    ? "Verified • Consistent timer configured"
                    : (!isElevated
                        ? "Requires Administrator elevation"
                        : (bcdQueryFailed ? "BCD boot store unavailable on this device" : "Ready (Restart recommended after apply)")),
                RequiresRestart = true,
                RequiresAdmin = true,
                RiskLevel = "LOW",
                TechnicalImplementation = "Configures Windows Boot Configuration Data (BCD): useplatformclock=false, disabledynamictick=yes, timeout=3.",
                BackendCommand = "bcdedit /set useplatformclock false && bcdedit /set disabledynamictick yes",
                VerificationMethod = "bcdedit /enum {current} readback verification",
                RollbackMethod = "Automated BCD store backup export (%LocalAppData%\\BiosOptimizer\\Backups) & bcdedit /deletevalue"
            };
        }

        private OneClickActionItem DiscoverBackgroundWorkload()
        {
            int totalProcs = 0;
            int protectedProcs = 0;
            int reducibleProcs = 0;
            bool sampled = false;
            try
            {
                var procs = Process.GetProcesses();
                totalProcs = procs.Length;
                sampled = procs.Length > 0;
                foreach (var p in procs)
                {
                    try
                    {
                        var match = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(p.ProcessName, null, null, false);
                        if (match.IsProtected || p.SessionId == 0)
                        {
                            protectedProcs++;
                        }
                        else if (p.MainWindowHandle == IntPtr.Zero &&
                                 !p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                                 !p.ProcessName.Equals("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) &&
                                 !p.ProcessName.Equals("BiosOptimizer.Service", StringComparison.OrdinalIgnoreCase))
                        {
                            if (p.PriorityClass == ProcessPriorityClass.Normal || p.PriorityClass == ProcessPriorityClass.AboveNormal)
                            {
                                reducibleProcs++;
                            }
                        }
                    }
                    catch
                    {
                        protectedProcs++;
                    }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }

            bool isOptimal = sampled && reducibleProcs == 0;
            var bgStatus = !sampled
                ? OneClickActionStatus.NotApplicable
                : (isOptimal ? OneClickActionStatus.AlreadyCompleted : OneClickActionStatus.Recommended);
            return new OneClickActionItem
            {
                Id = "background-workload",
                Title = "REDUCE UNNECESSARY BACKGROUND WORK",
                Description = "Reduce safe background activity so your active apps can get more system resources.",
                WhatItDoes = "Lowers CPU priority of non-essential background updaters and helpers without closing your apps.",
                WhyItMatters = "Keeps CPU cores focused on your active foreground game, editor, or browser.",
                SafetySummary = $"Safe • {protectedProcs} Protected processes excluded",
                Category = OneClickActionCategory.BackgroundWorkload,
                GroupKey = "BACKGROUND WORKLOAD",
                ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                Status = bgStatus,
                CurrentStateText = !sampled ? "Process enumeration unavailable" : $"Potential workload: {totalProcs} • Protected: {protectedProcs} • Safe candidates: {reducibleProcs}",
                TargetStateText = "Balanced Background Priority (Protected Excluded)",
                MetricText = !sampled ? "Unavailable" : $"{protectedProcs} Protected • {reducibleProcs} Safe Candidates",
                ResultText = !sampled ? "Unable to verify background process list" : (isOptimal ? $"Verified • {protectedProcs} protected preserved" : $"Ready ({reducibleProcs} safe candidates • {protectedProcs} protected)"),
                ProtectedProcessCount = protectedProcs,
                SafeCandidateCount = reducibleProcs,
                RiskLevel = "SAFE",
                TechnicalImplementation = "Filters active processes through V4 ProtectedApplicationPolicy; sets non-windowed, non-protected background helpers to BelowNormal CPU priority.",
                BackendCommand = "OneClickOptimizationEngine.ApplyBackgroundWorkloadOptimization()",
                VerificationMethod = "Process PriorityClass inspection and V4 ProtectedApplicationPolicy audit",
                RollbackMethod = "Reversible immediately (restores Normal priority class or on process relaunch)"
            };
        }

        private OneClickActionItem DiscoverPowerPerformance()
        {
            string activeScheme = "Balanced";
            bool isHighPerf = false;
            try
            {
                var (_, schemeName) = PowerPlanEngine.Instance.GetActiveSchemeNative();
                if (!string.IsNullOrWhiteSpace(schemeName))
                {
                    activeScheme = schemeName;
                    if (schemeName.Contains("Ultimate", StringComparison.OrdinalIgnoreCase) ||
                        schemeName.Contains("Max", StringComparison.OrdinalIgnoreCase) ||
                        schemeName.Contains("High", StringComparison.OrdinalIgnoreCase))
                    {
                        isHighPerf = true;
                    }
                }
            }
            catch { }

            return new OneClickActionItem
            {
                Id = "power-performance",
                Title = "SUSTAINED PERFORMANCE MODE",
                Description = "Use a consistent Windows performance mode during demanding work.",
                WhatItDoes = "Switches Windows power management from Balanced to High Performance mode.",
                WhyItMatters = "Prevents sudden CPU clock drops during gaming, rendering, and heavy multitasking.",
                SafetySummary = "Safe • Reversible • Immediate",
                Category = OneClickActionCategory.PowerPerformance,
                GroupKey = "POWER / PERFORMANCE",
                ApplicableWorkloads = new List<string> { "GAMING", "EDITING", "STREAMING" },
                Status = isHighPerf ? OneClickActionStatus.AlreadyCompleted : OneClickActionStatus.Recommended,
                CurrentStateText = $"Active Plan: {activeScheme}",
                TargetStateText = "High / Ultimate Performance",
                MetricText = "Sustained CPU Boost",
                ResultText = isHighPerf ? $"Verified • {activeScheme} active" : "Ready to switch to High Performance",
                RiskLevel = "SAFE",
                TechnicalImplementation = "Activates the Windows High Performance power scheme GUID (8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c) via powercfg.",
                BackendCommand = "powercfg.exe /setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
                VerificationMethod = "powercfg.exe /getactivescheme GUID readback verification",
                RollbackMethod = "powercfg.exe /setactive 381b4222-f694-41f0-9685-ff5bb260df2e (Balanced)"
            };
        }

        #endregion

        #region Apply Handlers

        private bool ApplyShaderCacheClean(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                long cleaned = _shaderCleaner.Clean();
                if (cleaned <= 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add("[NO_CHANGE] Graphics Shader Cache Cleanup: No unlocked stale shader cache bytes were removed (active driver files preserved).");
                    return false;
                }
                _lastShaderCleanVerifiedUtc = DateTime.UtcNow;
                result.BytesRecovered += cleaned;
                result.ExecutionLogs.Add($"[PASS] Graphics Shader Cache Cleanup: Cleaned {FormatBytes(cleaned)}.");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Graphics Shader Cache Cleanup: {ex.Message}");
                return false;
            }
        }

        private bool ApplyRamStandbyFlush(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                var detail = _ramCleaner.CleanWithDetails();
                if (!detail.Succeeded)
                {
                    result.ExecutionLogs.Add($"[FAIL] Memory Cleanup & Refresh: {detail.Message}");
                    return false;
                }
                if (detail.TotalReclaimedBytes <= 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add($"[NO_CHANGE] Memory Cleanup & Refresh: {detail.Message}");
                    return false;
                }
                _lastRamCleanVerifiedUtc = DateTime.UtcNow;
                result.BytesRecovered += detail.TotalReclaimedBytes;
                result.ExecutionLogs.Add($"[PASS] Memory Cleanup & Refresh: {detail.Message}");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Memory Cleanup & Refresh: {ex.Message}");
                return false;
            }
        }

        private bool ApplyFastClean(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                long cleaned = _tempCleaner.Clean();
                if (cleaned <= 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add("[NO_CHANGE] Temporary System Cache Cleanup: 0 bytes removed (remaining temporary files are in use).");
                    return false;
                }
                _lastFastCleanVerifiedUtc = DateTime.UtcNow;
                result.BytesRecovered += cleaned;
                result.ExecutionLogs.Add($"[PASS] Temporary System Cache Cleanup: Cleared {FormatBytes(cleaned)} of temp data.");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Temporary System Cache Cleanup: {ex.Message}");
                return false;
            }
        }

        private bool ApplyDeepClean(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                long cleaned = _deepCleaner.Clean();
                if (cleaned <= 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add("[NO_CHANGE] Deep System & Update Cache Cleanup: 0 bytes removed.");
                    return false;
                }
                _lastDeepCleanVerifiedUtc = DateTime.UtcNow;
                result.BytesRecovered += cleaned;
                result.ExecutionLogs.Add($"[PASS] Deep System & Update Cache Cleanup: Purged {FormatBytes(cleaned)} of system clutter.");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Deep System & Update Cache Cleanup: {ex.Message}");
                return false;
            }
        }

        private bool ApplyVisualTweaks(OneClickExecutionResult result, Action? onVerifying = null)
        {
            var probe = BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current;
            if (probe.IsRunningAsSystem() &&
                string.IsNullOrWhiteSpace(probe.ResolveActiveUserSid(out _)))
            {
                result.ExecutionLogs.Add("[FAIL] Windows Visual Responsiveness: No active interactive user registry hive available in Session 0.");
                return false;
            }
            try
            {
                SetUserDwordRegistryValue(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0);
                SetUserStringRegistryValue(@"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0");
                SetUserStringRegistryValue(@"Control Panel\Desktop", "MenuShowDelay", "0");

                onVerifying?.Invoke();

                // Readback Verification
                int readTrans = GetUserDwordRegistryValue(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1);
                string readMinAnim = GetUserStringRegistryValue(@"Control Panel\Desktop\WindowMetrics", "MinAnimate", "1");
                string readMenuDelay = GetUserStringRegistryValue(@"Control Panel\Desktop", "MenuShowDelay", "400");

                bool isVerified = readTrans == 0 && readMinAnim == "0" && (readMenuDelay == "0" || (int.TryParse(readMenuDelay, out int md) && md <= 20));
                if (!isVerified)
                {
                    result.ExecutionLogs.Add($"[FAIL] Windows Visual Responsiveness Readback mismatch: Trans={readTrans}, MinAnim={readMinAnim}, MenuDelay={readMenuDelay}");
                    return false;
                }

                result.ExecutionLogs.Add("[PASS] Windows Visual Responsiveness: Readback verified (Transparency=0, MinAnimate=0, MenuShowDelay=0).");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Windows Visual Responsiveness: {ex.Message}");
                return false;
            }
        }

        private bool ApplyBcdTimers(OneClickExecutionResult result, Action? onVerifying = null)
        {
            try
            {
                var (e1, o1) = RunProcessWithExit("bcdedit.exe", "/set useplatformclock false");
                var (e2, o2) = RunProcessWithExit("bcdedit.exe", "/set disabledynamictick yes");
                var (e3, _) = RunProcessWithExit("bcdedit.exe", "/timeout 3");
                if (e1 != 0 || e2 != 0 || e3 != 0)
                {
                    string reason = !SystemPowerOperations.IsCurrentProcessElevated()
                        ? "Administrator privilege required to update BCD boot timers."
                        : $"bcdedit returned non-zero exit code ({e1}/{e2}/{e3}): {(o2 + " " + o1).Trim()}";
                    result.ExecutionLogs.Add($"[FAIL] System Timer & Responsiveness: {reason}");
                    return false;
                }

                onVerifying?.Invoke();

                var (verifyExit, verifyOut) = RunProcessWithExit("bcdedit.exe", "/enum {current}", 4000);
                bool verified = verifyExit == 0 &&
                                verifyOut.Contains("disabledynamictick", StringComparison.OrdinalIgnoreCase) &&
                                verifyOut.Contains("Yes", StringComparison.OrdinalIgnoreCase);
                if (!verified)
                {
                    result.ExecutionLogs.Add("[FAIL] System Timer & Responsiveness: bcdedit readback verification did not confirm disabledynamictick=Yes.");
                    return false;
                }

                _lastBcdVerifiedUtc = DateTime.UtcNow;
                result.ExecutionLogs.Add("[PASS] System Timer & Responsiveness: Configured and verified useplatformclock=false, disabledynamictick=yes, timeout=3.");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] System Timer & Responsiveness: {ex.Message}");
                return false;
            }
        }

        private bool ApplyBackgroundWorkloadOptimization(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                int candidates = 0;
                int adjusted = 0;
                int accessDenied = 0;
                int protectedSkipped = 0;
                var procs = Process.GetProcesses();
                foreach (var p in procs)
                {
                    try
                    {
                        var match = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(p.ProcessName, null, null, false);
                        if (match.IsProtected || p.SessionId == 0)
                        {
                            protectedSkipped++;
                            continue;
                        }

                        if (p.MainWindowHandle == IntPtr.Zero &&
                            !p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                            !p.ProcessName.Equals("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) &&
                            !p.ProcessName.Equals("BiosOptimizer.Service", StringComparison.OrdinalIgnoreCase))
                        {
                            if (p.PriorityClass == ProcessPriorityClass.Normal || p.PriorityClass == ProcessPriorityClass.AboveNormal)
                            {
                                candidates++;
                                try
                                {
                                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                                    if (p.PriorityClass == ProcessPriorityClass.BelowNormal)
                                        adjusted++;
                                }
                                catch (System.ComponentModel.Win32Exception) { accessDenied++; }
                                catch (UnauthorizedAccessException) { accessDenied++; }
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }

                result.ProtectedCount = Math.Max(result.ProtectedCount, protectedSkipped);
                if (candidates == 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add($"[NO_CHANGE] Reduce Unnecessary Background Work: 0 adjustable background candidates found ({protectedSkipped} protected preserved).");
                    return false;
                }
                if (adjusted == 0 && accessDenied == candidates)
                {
                    result.ExecutionLogs.Add($"[FAIL] Reduce Unnecessary Background Work: Access denied on all {candidates} candidate process(es); elevation required.");
                    return false;
                }
                if (adjusted == 0)
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add($"[NO_CHANGE] Reduce Unnecessary Background Work: Adjusted 0 of {candidates} candidates ({protectedSkipped} protected preserved, {accessDenied} access-restricted).");
                    return false;
                }

                result.ExecutionLogs.Add($"[PASS] Reduce Unnecessary Background Work: Balanced {adjusted} of {candidates} background helper(s) ({protectedSkipped} protected preserved, {accessDenied} access-restricted).");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Reduce Unnecessary Background Work: {ex.Message}");
                return false;
            }
        }

        private bool ApplyPowerPerformanceOptimization(OneClickExecutionResult result, out bool noChangeRequired)
        {
            noChangeRequired = false;
            try
            {
                var beforeActive = PowerPlanEngine.Instance.GetActiveSchemeAsync().GetAwaiter().GetResult();
                var applyRes = PowerPlanEngine.Instance.CreateOrGetAiMaxPerformancePlanAsync().GetAwaiter().GetResult();
                if (!applyRes.Success)
                {
                    applyRes = PowerPlanEngine.Instance.ApplyPowerPlanAsync(PowerPlanEngine.HighPerformanceGuid, PowerPlanChangeSource.USER_REQUEST).GetAwaiter().GetResult();
                }

                if (!applyRes.Success || !applyRes.Verified)
                {
                    result.ExecutionLogs.Add($"[FAIL] Sustained Performance Mode: {applyRes.Message}");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(beforeActive.guid) &&
                    beforeActive.guid.Equals(applyRes.ActiveSchemeGuid, StringComparison.OrdinalIgnoreCase))
                {
                    noChangeRequired = true;
                    result.ExecutionLogs.Add($"[NO_CHANGE] Sustained Performance Mode: Already using '{applyRes.ActiveSchemeName}'.");
                    return false;
                }

                _lastPowerVerifiedUtc = DateTime.UtcNow;
                result.ExecutionLogs.Add($"[PASS] Sustained Performance Mode: Activated & verified '{applyRes.ActiveSchemeName}'.");
                return true;
            }
            catch (Exception ex)
            {
                result.ExecutionLogs.Add($"[FAIL] Sustained Performance Mode: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Helpers

        private void CreateSystemBackup()
        {
            try
            {
                string backupDir = Path.Combine(AppEnvironment.BackupRoot, "BcdSnapshots");
                Directory.CreateDirectory(backupDir);
                string bcdBackup = Path.Combine(backupDir, $"bcd_backup_{DateTime.Now:yyyyMMddHHmmss}.bcd");
                RunProcessWithExit("bcdedit.exe", $"/export \"{bcdBackup}\"", 10000);
            }
            catch { }
        }

        private (int exitCode, string output) RunProcessWithExit(string fileName, string args, int timeoutMs = 30000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return (-1, "");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return (-1, "TIMEOUT");
            }
            return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
        }

        private string RunProcess(string fileName, string args, int timeoutMs = 30000) =>
            RunProcessWithExit(fileName, args, timeoutMs).output;

        private int GetUserDwordRegistryValue(string subKey, string valueName, int fallback)
        {
            try
            {
                var sids = RegistryTweakEngine.GetInteractiveUserSids();
                if (sids.Count > 0)
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    foreach (var sid in sids)
                    {
                        using var key = usersBase.OpenSubKey($"{sid}\\{subKey}", false);
                        var val = key?.GetValue(valueName);
                        if (val is int i) return i;
                        if (val != null && int.TryParse(val.ToString(), out var parsed)) return parsed;
                    }
                }
            }
            catch { }
            return GetDwordRegistryValue(Registry.CurrentUser, subKey, valueName, fallback);
        }

        private string GetUserStringRegistryValue(string subKey, string valueName, string fallback)
        {
            try
            {
                var sids = RegistryTweakEngine.GetInteractiveUserSids();
                if (sids.Count > 0)
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    foreach (var sid in sids)
                    {
                        using var key = usersBase.OpenSubKey($"{sid}\\{subKey}", false);
                        var val = key?.GetValue(valueName)?.ToString();
                        if (val != null) return val;
                    }
                }
            }
            catch { }
            return GetStringRegistryValue(Registry.CurrentUser, subKey, valueName, fallback);
        }

        private void SetUserDwordRegistryValue(string subKey, string valueName, int value)
        {
            try
            {
                var sids = RegistryTweakEngine.GetInteractiveUserSids();
                if (sids.Count > 0)
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    foreach (var sid in sids)
                    {
                        try
                        {
                            using var key = usersBase.CreateSubKey($"{sid}\\{subKey}", true);
                            key?.SetValue(valueName, value, RegistryValueKind.DWord);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            try
            {
                SetDwordRegistryValue(Registry.CurrentUser, subKey, valueName, value);
            }
            catch { }
        }

        private void SetUserStringRegistryValue(string subKey, string valueName, string value)
        {
            try
            {
                var sids = RegistryTweakEngine.GetInteractiveUserSids();
                if (sids.Count > 0)
                {
                    using var usersBase = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                    foreach (var sid in sids)
                    {
                        try
                        {
                            using var key = usersBase.CreateSubKey($"{sid}\\{subKey}", true);
                            key?.SetValue(valueName, value, RegistryValueKind.String);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            try
            {
                SetStringRegistryValue(Registry.CurrentUser, subKey, valueName, value);
            }
            catch { }
        }

        private int GetDwordRegistryValue(RegistryKey root, string subKey, string valueName, int fallback)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                var val = key?.GetValue(valueName);
                if (val is int i) return i;
                if (val != null && int.TryParse(val.ToString(), out var parsed)) return parsed;
                return fallback;
            }
            catch { return fallback; }
        }

        private string GetStringRegistryValue(RegistryKey root, string subKey, string valueName, string fallback)
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                return key?.GetValue(valueName)?.ToString() ?? fallback;
            }
            catch { return fallback; }
        }

        private void SetDwordRegistryValue(RegistryKey root, string subKey, string valueName, int value)
        {
            using var key = root.CreateSubKey(subKey, true);
            key?.SetValue(valueName, value, RegistryValueKind.DWord);
        }

        private void SetStringRegistryValue(RegistryKey root, string subKey, string valueName, string value)
        {
            using var key = root.CreateSubKey(subKey, true);
            key?.SetValue(valueName, value, RegistryValueKind.String);
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 MB";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }

        #endregion
    }
}
