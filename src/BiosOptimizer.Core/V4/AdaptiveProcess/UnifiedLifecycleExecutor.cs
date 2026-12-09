#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Services;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Verification;
using BiosOptimizer.Core.V4.Workload;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed class ServiceActionExecutionDetail
    {
        public string ServiceName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Classification { get; set; } = string.Empty;
        public string PreviousRunningState { get; set; } = string.Empty;
        public string FinalRunningState { get; set; } = string.Empty;
        public string PreviousStartupType { get; set; } = string.Empty;
        public string TargetStartupType { get; set; } = string.Empty;
        public string FinalStartupType { get; set; } = string.Empty;
        public bool DelayedAutoStart { get; set; }
        public bool TriggerStart { get; set; }
        public bool SharedHost { get; set; }
        public string ActionApplied { get; set; } = string.Empty;
        public string FinalStatus { get; set; } = string.Empty;
        public string TransactionId { get; set; } = string.Empty;
        public string BatchId { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
        public bool RollbackAttempted { get; set; }
        public bool RollbackVerified { get; set; }
    }

    public sealed class PipelineExecutionSummary
    {
        public bool EngineEnabled { get; init; }
        public AutonomousOperationMode EffectiveMode { get; init; }
        public int EvaluatedProcessesCount { get; init; }
        public int EvaluatedServicesCount { get; init; }
        public int EvaluatedStartupCount { get; init; }
        public int ProtectedCount { get; init; }
        public int ActiveCount { get; init; }
        public int UnknownProtectedCount { get; init; }
        public int IneligibleCount { get; init; }
        public int UnwantedBackgroundCount { get; init; }
        public int TerminatedProcessesCount { get; init; }
        public int StoppedServicesCount { get; init; }
        public int StartupModifiedCount { get; init; }
        public int ServicesStartupDisabledCount { get; init; }
        public int ServicesAlreadyOptimizedCount { get; init; }
        public int ServicesConditionalSkippedCount { get; init; }
        public int ServicesProtectedSkippedCount { get; init; }
        public int ServicesUnknownSkippedCount { get; init; }
        public int ServicesBlockedCount { get; init; }
        public int ServicesFailedCount { get; init; }
        public long ServiceDiscoveryMs { get; init; }
        public long ServiceEligibilityMs { get; init; }
        public long ServiceRuntimeCleanupMs { get; init; }
        public long ServiceStartupOptimizationMs { get; init; }
        public long ServiceVerificationMs { get; init; }
        public long TotalPipelineDurationMs { get; init; }
        public string BatchId { get; init; } = string.Empty;
        public StartupLedgerReconcileSummary? StartupLedgerSummary { get; init; }
        public List<ProcessClassificationResult> ProcessResults { get; } = new();
        public List<ServiceClassificationResult> ServiceResults { get; } = new();
        public List<ServiceActionExecutionDetail> ServiceActionDetails { get; } = new();
        public List<StartupClassificationResult> StartupResults { get; } = new();
        public List<string> Messages { get; } = new();
    }

    /// <summary>
    /// THE SINGLE AUTHORITATIVE EXECUTION PIPELINE for AI Process Killer:
    /// Discovery -> Identity Verification -> Hardware/Driver/Audio Protection ->
    /// Application Lifecycle Detection -> Service Dependency Analysis -> Eligibility Decision ->
    /// SafetyKernel Validation -> User Policy Validation -> Execution ->
    /// Actual Windows State Verification -> Audit & StateJournal Rollback Record.
    ///
    /// No process termination or service stop calls occur outside this class.
    /// </summary>
    public sealed class UnifiedLifecycleExecutor
    {
        private static readonly Lazy<UnifiedLifecycleExecutor> _instance =
            new(() => new UnifiedLifecycleExecutor());
        public static UnifiedLifecycleExecutor Instance => _instance.Value;

        private readonly UnifiedDiscoveryAndIdentityEngine _discovery;
        private readonly BackgroundClassificationEngine _classifier;
        private readonly AudioAndHardwareProtectionEngine _protection;
        private readonly ApplicationSessionDetector _sessionDetector;
        private readonly SafetyKernelAdapter _safetyKernel;
        private readonly StateJournal _journal;
        private readonly LifecycleAuditLogger _audit;
        private readonly StartupGovernanceLedger _ledger;
        private readonly V4RollbackEngine _rollbackEngine;
        private readonly IServiceManager _serviceManager;
        private readonly GlobalAppliedStateManager _appliedStateManager;
        private readonly OptimizationVerificationEngine _verifier;
        private readonly SemaphoreSlim _executionLock = new(1, 1);
        private readonly object _leaseLock = new();
        private readonly Dictionary<string, HashSet<string>> _activeServiceConsumers = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _onDemandActivatedServices = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RestartCooldownState> _restartCooldowns = new(StringComparer.OrdinalIgnoreCase);

        private sealed class RestartCooldownState
        {
            public List<DateTime> TerminationTimestampsUtc { get; } = new();
            public DateTime? CooldownUntilUtc { get; set; }
        }

        public TimeSpan RestartDetectionWindow { get; set; } = TimeSpan.FromMinutes(10);
        public TimeSpan RestartCooldownDuration { get; set; } = TimeSpan.FromMinutes(15);
        public int MaxTerminationsBeforeCooldown { get; set; } = 2;

        internal bool EvaluateRestartCooldown(string? executablePath, string processName, DateTime? nowUtc, out TimeSpan remaining)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            string key = BuildCooldownKey(executablePath, processName);
            remaining = TimeSpan.Zero;
            if (!_restartCooldowns.TryGetValue(key, out var state)) return false;

            lock (state)
            {
                if (state.CooldownUntilUtc.HasValue && state.CooldownUntilUtc.Value > now)
                {
                    remaining = state.CooldownUntilUtc.Value - now;
                    return true;
                }
                state.CooldownUntilUtc = null;
                state.TerminationTimestampsUtc.RemoveAll(t => now - t > RestartDetectionWindow);
                return false;
            }
        }

        internal void RecordProcessTerminationForCooldown(string? executablePath, string processName, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            string key = BuildCooldownKey(executablePath, processName);
            var state = _restartCooldowns.GetOrAdd(key, _ => new RestartCooldownState());
            lock (state)
            {
                state.TerminationTimestampsUtc.RemoveAll(t => now - t > RestartDetectionWindow);
                state.TerminationTimestampsUtc.Add(now);
                if (state.TerminationTimestampsUtc.Count >= Math.Max(2, MaxTerminationsBeforeCooldown))
                {
                    state.CooldownUntilUtc = now + RestartCooldownDuration;
                }
            }
        }

        private static string BuildCooldownKey(string? executablePath, string processName) =>
            !string.IsNullOrWhiteSpace(executablePath)
                ? UnifiedDiscoveryAndIdentityEngine.NormalizeExecutablePath(executablePath)
                : (processName ?? string.Empty).Trim().ToLowerInvariant();

        public Func<UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot>? SnapshotOverrideForTests { get; set; }
        public Func<string, (bool Found, uint ServiceType, uint ControlsAccepted, uint StartType, bool DelayedAutoStart, bool TriggerStart, int HostingPid, ServiceRunningState RunningState, List<string> RunningDependents)>? LiveScmQueryOverrideForTests { get; set; }
        public Func<string, string, (bool Ok, string Message)>? VerifyServiceOverrideForTests { get; set; }
        public Func<IReadOnlyList<DiscoveredProcessInfo>>? LiveHostProbeOverrideForTests { get; set; }
        public TimeSpan ServiceStopTimeout { get; set; } = TimeSpan.FromSeconds(10);

        public UnifiedLifecycleExecutor(
            UnifiedDiscoveryAndIdentityEngine? discovery = null,
            BackgroundClassificationEngine? classifier = null,
            AudioAndHardwareProtectionEngine? protection = null,
            ApplicationSessionDetector? sessionDetector = null,
            SafetyKernelAdapter? safetyKernel = null,
            StateJournal? journal = null,
            LifecycleAuditLogger? audit = null,
            StartupGovernanceLedger? ledger = null,
            V4RollbackEngine? rollbackEngine = null,
            IServiceManager? serviceManager = null,
            GlobalAppliedStateManager? appliedStateManager = null,
            OptimizationVerificationEngine? verifier = null)
        {
            _discovery = discovery ?? UnifiedDiscoveryAndIdentityEngine.Instance;
            _protection = protection ?? AudioAndHardwareProtectionEngine.Instance;
            _sessionDetector = sessionDetector ?? ApplicationSessionDetector.Instance;
            _appliedStateManager = appliedStateManager ?? GlobalAppliedStateManager.Instance;
            _classifier = classifier ?? new BackgroundClassificationEngine(
                _protection,
                _sessionDetector,
                new ServiceDependencyEngine(_discovery),
                _appliedStateManager);
            _safetyKernel = safetyKernel ?? SafetyKernelAdapter.Instance;
            _journal = journal ?? StateJournal.Instance;
            _audit = audit ?? LifecycleAuditLogger.Instance;
            _ledger = ledger ?? StartupGovernanceLedger.Instance;
            _rollbackEngine = rollbackEngine ?? new V4RollbackEngine();
            _serviceManager = serviceManager ?? new WindowsServiceManager();
            _verifier = verifier ?? new OptimizationVerificationEngine();
        }

        public static bool IsProcessKillerEnabledInSettings(AdaptiveProcessManagerConfig? runtimeConfig = null)
        {
            try
            {
                var unified = UnifiedSettingsStore.LoadSafe();
                if (!unified.AiOptimizationEnabled || !unified.AiFeatures.ProcessKiller || (!unified.AiProcessKillerEnabled && !unified.Policies.ProcessKiller))
                    return false;
            }
            catch { }

            return runtimeConfig == null || runtimeConfig.IsEnabled;
        }

        /// <summary>
        /// Executes the full 11-stage pipeline across processes, services, and optional startup sources.
        /// If dryRun is true or settings are disabled, performs classification only with zero mutations.
        /// </summary>
        public async Task<PipelineExecutionSummary> ExecutePipelineAsync(
            AdaptiveProcessManagerConfig config,
            bool forceDryRun = false,
            bool ignoreSettingsOverride = false)
        {
            var swTotal = Stopwatch.StartNew();
            await _executionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                bool enabled = ignoreSettingsOverride
                    ? config.IsEnabled
                    : IsProcessKillerEnabledInSettings(config);

                AutonomousOperationMode effectiveMode = forceDryRun ? AutonomousOperationMode.DRY_RUN : config.AutonomousMode;

                // Refresh live hardware audio inventory and live active user sessions together
                _protection.EnsureLiveAudioHardwareInventory();
                _sessionDetector.EnsureSnapshot(forceRefresh: true);
                var activeSessions = _sessionDetector.GetActiveSessionsSnapshot();

                var swDisc = Stopwatch.StartNew();
                var snapshot = SnapshotOverrideForTests != null
                    ? SnapshotOverrideForTests()
                    : _discovery.CaptureLiveSnapshot();
                swDisc.Stop();
                long serviceDiscoveryMs = swDisc.ElapsedMilliseconds;

                int protectedCount = 0, activeCount = 0, unknownCount = 0, ineligibleCount = 0, unwantedCount = 0;
                int terminatedProcs = 0, stoppedServices = 0, startupModified = 0, govFailures = 0;
                int svcStartupDisabled = 0, svcAlreadyOptimized = 0, svcConditionalSkipped = 0;
                int svcProtectedSkipped = 0, svcUnknownSkipped = 0, svcBlocked = 0, svcFailed = 0;

                var procResults = new List<ProcessClassificationResult>(snapshot.Processes.Count);
                foreach (var proc in snapshot.Processes)
                {
                    var cls = _classifier.ClassifyProcess(proc, snapshot, config, activeSessions);
                    procResults.Add(cls);

                    switch (cls.LifecycleClass)
                    {
                        case CandidateLifecycleClass.Protected: protectedCount++; break;
                        case CandidateLifecycleClass.Active: activeCount++; break;
                        case CandidateLifecycleClass.Unknown: unknownCount++; break;
                        case CandidateLifecycleClass.Ineligible: ineligibleCount++; break;
                        case CandidateLifecycleClass.UnwantedBackground: unwantedCount++; break;
                    }
                }

                var swElig = Stopwatch.StartNew();
                var svcResults = new List<ServiceClassificationResult>(snapshot.Services.Count);
                // Stop dependents before prerequisites (reverse topological order)
                var orderedCleanup = snapshot.Services
                    .OrderByDescending(s => s.DependsOnServices.Count)
                    .ThenBy(s => s.DependentServices.Count);

                foreach (var svc in orderedCleanup)
                {
                    var cls = _classifier.ClassifyService(svc, snapshot, config, activeSessions);
                    svcResults.Add(cls);

                    switch (cls.LifecycleClass)
                    {
                        case CandidateLifecycleClass.Protected: protectedCount++; break;
                        case CandidateLifecycleClass.Active: activeCount++; break;
                        case CandidateLifecycleClass.Unknown: unknownCount++; break;
                        case CandidateLifecycleClass.Ineligible: ineligibleCount++; break;
                        case CandidateLifecycleClass.UnwantedBackground:
                            if (svc.RunningState == ServiceRunningState.Running ||
                                cls.SafeToModifyStartup)
                                unwantedCount++;
                            break;
                    }

                    switch (cls.AiServiceState)
                    {
                        case ServiceAiLifecycleState.ALREADY_OPTIMIZED: svcAlreadyOptimized++; break;
                        case ServiceAiLifecycleState.CONDITIONAL: svcConditionalSkipped++; break;
                        case ServiceAiLifecycleState.KEEP_ENABLED: svcProtectedSkipped++; break;
                        case ServiceAiLifecycleState.UNKNOWN: svcUnknownSkipped++; break;
                        case ServiceAiLifecycleState.BLOCKED: svcBlocked++; break;
                    }
                }
                swElig.Stop();
                long serviceEligibilityMs = swElig.ElapsedMilliseconds;

                var startupResults = new List<StartupClassificationResult>(snapshot.StartupCandidates.Count);
                foreach (var st in snapshot.StartupCandidates)
                {
                    var cls = _classifier.ClassifyStartupCandidate(st, snapshot, config, activeSessions);
                    startupResults.Add(cls);

                    switch (cls.LifecycleClass)
                    {
                        case CandidateLifecycleClass.Protected: protectedCount++; break;
                        case CandidateLifecycleClass.Active: activeCount++; break;
                        case CandidateLifecycleClass.Unknown: unknownCount++; break;
                        case CandidateLifecycleClass.Ineligible: ineligibleCount++; break;
                        case CandidateLifecycleClass.UnwantedBackground:
                            if (st.OriginalEnabledState) unwantedCount++;
                            break;
                    }
                }

                var messages = new List<string>();
                if (!enabled || effectiveMode != AutonomousOperationMode.PROTECTED_AUTONOMOUS)
                {
                    var (_, _, _, dryNextUtc, dryNextStatus) = _ledger.GetSnapshotCounters();
                    var dryLedger = _ledger.RecordEvaluation(
                        startupResults, svcResults, isDryRun: true,
                        governedSuccessDelta: 0, governedFailureDelta: 0,
                        nextReconciliationDueUtc: dryNextUtc,
                        nextReconciliationStatus: !enabled
                            ? "Standing by (AI Process Killer disabled)"
                            : (string.IsNullOrWhiteSpace(dryNextStatus) ? $"Preview ({effectiveMode})" : dryNextStatus));

                    messages.Add(!enabled
                        ? "AI Process Killer is disabled in settings. Zero processes or services modified."
                        : $"Pipeline ran in {effectiveMode} mode. Zero processes or services modified.");
                    swTotal.Stop();
                    return BuildSummary(enabled, !enabled ? AutonomousOperationMode.OBSERVE : effectiveMode, procResults, svcResults, startupResults,
                        protectedCount, activeCount, unknownCount, ineligibleCount, unwantedCount,
                        0, 0, 0, messages, dryLedger,
                        svcStartupDisabled, svcAlreadyOptimized, svcConditionalSkipped, svcProtectedSkipped,
                        svcUnknownSkipped, svcBlocked, 0,
                        serviceDiscoveryMs, serviceEligibilityMs, 0, 0, 0, swTotal.ElapsedMilliseconds, string.Empty);
                }

                string batchId = $"AI-PK-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

                messages.AddRange(RestoreDependenciesForActiveHosts(snapshot.Services, snapshot.Processes));

                // Stage 7-11: Execute ONLY verified UnwantedBackground processes passing SafetyKernel + Live Revalidation
                foreach (var pCls in procResults.Where(r => r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground))
                {
                    var outcome = TerminateSingleProcessInternal(pCls.Process.Identity, pCls, "UnifiedPipeline");
                    if (outcome.Success)
                    {
                        terminatedProcs++;
                        messages.Add($"Terminated verified unwanted background process: {pCls.Process.Identity.ProcessName} (PID {pCls.Process.Identity.ProcessId})");
                    }
                }

                // Runtime service stop + persistent startup optimization for verified safe services (§3, §4, §5, §10)
                bool allowStartupGovernance = config.ModifyPermanentStartupConfig && config.AutoCleanupEnabled;
                long runtimeCleanupMs = 0, startupOptMs = 0, verificationMs = 0;
                var svcDetails = new List<ServiceActionExecutionDetail>();

                foreach (var sCls in svcResults.Where(r =>
                    r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground &&
                    r.IsEligibleToManage &&
                    (r.AiServiceState == ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE ||
                     r.AiServiceState == ServiceAiLifecycleState.SAFE_TO_STOP_ONLY)))
                {
                    bool wantsRuntimeStop = sCls.Service.RunningState == ServiceRunningState.Running && sCls.SafeToStopRuntime;
                    bool wantsStartupChange = allowStartupGovernance &&
                                              sCls.AiServiceState == ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE &&
                                              sCls.SafeToModifyStartup &&
                                              sCls.TargetStartupType != ServiceStartupType.Unknown &&
                                              sCls.TargetStartupType != sCls.Service.StartupType;

                    if (!wantsRuntimeStop && !wantsStartupChange)
                        continue;

                    string svcTargetId = $"svc:{sCls.Service.ServiceName}";
                    if (_ledger.IsUserRestoredPinned(svcTargetId))
                    {
                        svcBlocked++;
                        svcDetails.Add(new ServiceActionExecutionDetail
                        {
                            ServiceName = sCls.Service.ServiceName,
                            DisplayName = sCls.Service.DisplayName,
                            Classification = sCls.AiServiceState.ToString(),
                            FinalStatus = "BLOCKED",
                            Reason = "Pinned restored by user; skipped automatic service cleanup."
                        });
                        continue;
                    }

                    var execResult = await StopAndOptimizeServiceInternalAsync(
                        sCls,
                        allowStartupModify: allowStartupGovernance,
                        batchId: batchId).ConfigureAwait(false);

                    runtimeCleanupMs += execResult.RuntimeCleanupMs;
                    startupOptMs += execResult.StartupOptMs;
                    verificationMs += execResult.VerificationMs;
                    svcDetails.Add(execResult.Detail);

                    if (execResult.AlreadyOptimal)
                    {
                        svcAlreadyOptimized++;
                        messages.Add(execResult.Message);
                    }
                    else if (execResult.Blocked)
                    {
                        svcBlocked++;
                        messages.Add(execResult.Message);
                    }
                    else if (execResult.Success)
                    {
                        if (execResult.StoppedRuntime) stoppedServices++;
                        if (execResult.StartupChanged)
                        {
                            startupModified++;
                            svcStartupDisabled++;
                            _ledger.MarkTargetOutcome(svcTargetId, true, "GovernedDisabled", execResult.Message);
                        }
                        messages.Add(execResult.Message);
                    }
                    else
                    {
                        svcFailed++;
                        govFailures++;
                        _ledger.MarkTargetOutcome(svcTargetId, false, "Failed", execResult.Message);
                        messages.Add(execResult.Message);
                    }
                }

                // Windows Startup entries (Run, RunOnce, folders, tasks, MSIX) are the user's preference:
                // automatic passes only report them. They change solely through SetStartupGovernanceAsync,
                // which the user invokes for one named entry.

                var (_, _, _, nextDueUtc, nextStatusStr) = _ledger.GetSnapshotCounters();
                var ledgerSummary = _ledger.RecordEvaluation(
                    startupResults, svcResults, isDryRun: false,
                    governedSuccessDelta: 0, governedFailureDelta: 0,
                    nextReconciliationDueUtc: nextDueUtc ?? DateTime.UtcNow.AddSeconds(30),
                    nextReconciliationStatus: string.IsNullOrWhiteSpace(nextStatusStr)
                        ? "Event-driven watcher active · 30s reconciliation"
                        : nextStatusStr);

                foreach (var newly in ledgerSummary.NewlyDetectedThisPass)
                {
                    _audit.LogEvent(new LifecycleAuditEvent
                    {
                        TargetType = "StartupDiscovery",
                        TargetName = newly.DisplayName,
                        Action = "StartupDiscovered",
                        Classification = UniversalLifecycleClassification.UnauthorizedBackground,
                        Reason = newly.Reason,
                        Success = true,
                        OwningAppId = newly.TargetId
                    });
                }

                swTotal.Stop();
                return BuildSummary(true, effectiveMode, procResults, svcResults, startupResults,
                    protectedCount, activeCount, unknownCount, ineligibleCount, unwantedCount,
                    terminatedProcs, stoppedServices, startupModified, messages, ledgerSummary,
                    svcStartupDisabled, svcAlreadyOptimized, svcConditionalSkipped, svcProtectedSkipped,
                    svcUnknownSkipped, svcBlocked, svcFailed,
                    serviceDiscoveryMs, serviceEligibilityMs, runtimeCleanupMs, startupOptMs, verificationMs,
                    swTotal.ElapsedMilliseconds, batchId, svcDetails);
            }
            finally
            {
                _executionLock.Release();
            }
        }

        /// <summary>
        /// Authoritative single-process termination entry point passing through the full 11-stage gate.
        /// Rejects protected, active, audio, driver, or unknown targets deterministically.
        /// </summary>
        public ProcessExecutionOutcome TerminateProcessSafely(
            ProcessStableIdentity identity,
            AdaptiveProcessManagerConfig config,
            string trigger = "Explicit",
            bool bypassEnabledCheckForExplicitUserAction = false)
        {
            if (identity == null || identity.ProcessId <= 4)
            {
                return new ProcessExecutionOutcome(
                    identity ?? new ProcessStableIdentity(0, DateTime.MinValue, "", "", 0, 0, ""),
                    false,
                    "Invalid process identity.",
                    DeterministicProcessState.TERMINATION_BLOCKED,
                    DateTime.UtcNow);
            }

            if (!bypassEnabledCheckForExplicitUserAction && !IsProcessKillerEnabledInSettings(config))
            {
                return new ProcessExecutionOutcome(
                    identity,
                    false,
                    "AI Process Killer is disabled in user settings.",
                    DeterministicProcessState.TERMINATION_CANCELLED,
                    DateTime.UtcNow);
            }

            var snapshot = _discovery.CaptureLiveSnapshot();
            if (!snapshot.ProcessByPid.TryGetValue(identity.ProcessId, out var procInfo))
            {
                return new ProcessExecutionOutcome(
                    identity,
                    false,
                    $"Process {identity.ProcessName} (PID {identity.ProcessId}) is no longer running.",
                    DeterministicProcessState.TERMINATION_CANCELLED,
                    DateTime.UtcNow);
            }

            // Re-verify StartTimeUtc prevents PID reuse (fail closed if identity lacks verified start time)
            if (identity.StartTimeUtc == DateTime.MinValue ||
                !procInfo.ProcessStartTimeKnown ||
                Math.Abs((procInfo.Identity.StartTimeUtc - identity.StartTimeUtc).TotalSeconds) > 2.0)
            {
                return new ProcessExecutionOutcome(
                    identity,
                    false,
                    $"PID {identity.ProcessId} start time missing or mismatch (possible PID recycling). Cancelled.",
                    DeterministicProcessState.TERMINATION_CANCELLED,
                    DateTime.UtcNow);
            }

            var cls = _classifier.ClassifyProcess(procInfo, snapshot, config);
            if (cls.IsProtected)
            {
                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = "Process",
                    TargetName = procInfo.Identity.ProcessName,
                    ProcessId = procInfo.Identity.ProcessId,
                    Action = "Blocked",
                    Classification = cls.UniversalClass,
                    Reason = cls.Reason,
                    Success = false,
                    OwningAppId = cls.OwningApplication
                });

                return new ProcessExecutionOutcome(
                    identity,
                    false,
                    $"Blocked ({cls.LifecycleClass}): {cls.Reason}",
                    cls.DeterministicState,
                    DateTime.UtcNow);
            }

            return TerminateSingleProcessInternal(procInfo.Identity, cls, trigger);
        }

        /// <summary>
        /// Stops a service through Audio/Hardware Protection, Active Session check, SCM Dependency check,
        /// SafetyKernel S01-S07 validation, StateJournal persistence, and actual Windows State verification.
        /// </summary>
        public async Task<(bool Success, string Message)> StopServiceSafelyAsync(
            string serviceName,
            AdaptiveProcessManagerConfig config,
            bool allowStartupModify = false,
            bool bypassEnabledCheck = false,
            string reason = "Lifecycle policy")
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return (false, "Empty service name.");

            if (!bypassEnabledCheck && !IsProcessKillerEnabledInSettings(config))
                return (false, "AI Process Killer is disabled in user settings.");

            var snapshot = _discovery.CaptureLiveSnapshot();
            var svc = snapshot.Services.FirstOrDefault(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
            if (svc == null)
                return (false, $"Service '{serviceName}' was not found.");

            var cls = _classifier.ClassifyService(svc, snapshot, config);
            if (cls.LifecycleClass != CandidateLifecycleClass.UnwantedBackground)
            {
                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = "Service",
                    TargetName = svc.ServiceName,
                    Action = "Blocked",
                    Classification = cls.UniversalClass,
                    Reason = cls.Reason,
                    Success = false,
                    OwningAppId = cls.OwningApplication
                });
                return (false, $"Protected/Ineligible ({cls.LifecycleClass}): {cls.Reason}");
            }

            var (ok, _, msg) = await StopAndOptionallySetManualServiceInternalAsync(
                svc,
                allowStartupModify,
                reason).ConfigureAwait(false);
            return (ok, msg);
        }

        /// <summary>
        /// Restores all unreverted service startup/running states &amp; disabled Run entries via authoritative V4RollbackEngine and StateJournal.
        /// </summary>
        public async Task<(int Total, int Restored, List<string> Messages)> RestoreAllTrackedAsync()
        {
            var file = _journal.Load();
            var unreverted = file.Entries
                .Where(e => !e.IsReverted && e.Success)
                .OrderByDescending(e => e.Timestamp)
                .ToList();

            var handledTxIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeServiceTxs = _rollbackEngine.GetTransactions()
                .Where(t => !t.Restored &&
                            t.Applied &&
                            t.TargetType.Equals("Service", StringComparison.OrdinalIgnoreCase) &&
                            t.BatchId.StartsWith("AI-PK-", StringComparison.OrdinalIgnoreCase))
                .ToList();

            int totalCount = unreverted.Count;
            int restored = 0;
            var messages = new List<string>();

            foreach (var entry in unreverted)
            {
                try
                {
                    if (entry.ComponentType == AppComponentType.WindowsService)
                    {
                        var tx = activeServiceTxs.FirstOrDefault(t =>
                                     t.TransactionId.Equals(entry.TransactionId, StringComparison.OrdinalIgnoreCase))
                                 ?? _rollbackEngine.GetActiveServiceTransaction(entry.ComponentName)
                                 ?? new V4TransactionRecord
                                 {
                                     TransactionId = entry.TransactionId,
                                     BatchId = string.IsNullOrWhiteSpace(entry.BatchId) ? "AI-PK-RESTORE" : entry.BatchId,
                                     TargetType = "Service",
                                     TargetIdentifier = entry.ComponentName,
                                     PreviousState = entry.OriginalDelayedAutoStart && entry.OriginalStartupType == ServiceStartupType.Automatic
                                         ? "AutomaticDelayedStart"
                                         : entry.OriginalStartupType.ToString(),
                                     NewState = entry.RequestedStartupType.ToString(),
                                     PreviousRunningState = entry.OriginalRunningState.ToString(),
                                     PreviousDelayedAutoStart = entry.OriginalDelayedAutoStart,
                                     PreviousTriggerStart = entry.OriginalTriggerStart,
                                     Applied = true
                                 };

                        handledTxIds.Add(tx.TransactionId);
                        bool rbOk = _rollbackEngine.TryRollbackTransaction(
                            tx,
                            _serviceManager,
                            serviceReadbackForTx);
                        if (rbOk)
                        {
                            _journal.MarkReverted(entry.Id);
                            try
                            {
                                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", entry.ComponentName);
                                _appliedStateManager.RecordRollback(canTarget, tx.PreviousState);
                            }
                            catch { }
                            restored++;
                            messages.Add($"Restored & verified service '{entry.ComponentName}': {tx.RestorationResult}");
                        }
                        else
                        {
                            messages.Add($"Failed to restore service '{entry.ComponentName}': {tx.RestorationResult}");
                        }
                    }
                    else if (entry.ComponentType is AppComponentType.StartupEntry or AppComponentType.ScheduledTask)
                    {
                        if (RestoreTrackedJournalStartupEntry(entry))
                        {
                            _journal.MarkReverted(entry.Id);
                            restored++;
                            messages.Add($"Restored startup entry '{entry.ComponentName}' ({entry.OriginalLocationPath}).");
                        }
                        else
                        {
                            messages.Add($"Failed to restore startup entry '{entry.ComponentName}' ({entry.OriginalLocationPath}).");
                        }
                    }
                }
                catch (Exception ex)
                {
                    messages.Add($"Failed to restore '{entry.ComponentName}': {ex.Message}");
                }
            }

            foreach (var extraTx in activeServiceTxs.Where(t => !handledTxIds.Contains(t.TransactionId)))
            {
                totalCount++;
                try
                {
                    bool rbOk = _rollbackEngine.TryRollbackTransaction(extraTx, _serviceManager, serviceReadbackForTx);
                    if (rbOk)
                    {
                        try
                        {
                            string canTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", extraTx.TargetIdentifier);
                            _appliedStateManager.RecordRollback(canTarget, extraTx.PreviousState);
                        }
                        catch { }
                        restored++;
                        messages.Add($"Restored & verified service '{extraTx.TargetIdentifier}': {extraTx.RestorationResult}");
                    }
                    else
                    {
                        messages.Add($"Failed to restore service '{extraTx.TargetIdentifier}': {extraTx.RestorationResult}");
                    }
                }
                catch (Exception ex)
                {
                    messages.Add($"Failed to restore '{extraTx.TargetIdentifier}': {ex.Message}");
                }
            }

            if (restored > 0 && restored >= totalCount)
            {
                _ledger.SetAllRestoredPins();
            }

            await Task.CompletedTask.ConfigureAwait(false);
            return (totalCount, restored, messages);

            (bool Exists, int StartValue, bool DelayedAutoStart) serviceReadbackForTx(string svcName)
            {
                if (LiveScmQueryOverrideForTests != null)
                {
                    var q = LiveScmQueryOverrideForTests(svcName);
                    return (q.Found, (int)q.StartType, q.DelayedAutoStart);
                }

                bool ok = UnifiedDiscoveryAndIdentityEngine.TryQuerySingleServiceStartupDetails(
                    svcName, out _, out bool delayed, out _, out _, out _, out _, out uint rawStart, out _, out _);
                return (ok, (int)rawStart, delayed);
            }
        }

        private ProcessExecutionOutcome TerminateSingleProcessInternal(
            ProcessStableIdentity identity,
            ProcessClassificationResult cls,
            string trigger)
        {
            // Live re-check of Audio/Hardware just prior to termination
            if (_protection.EvaluateProcess(
                identity.ProcessId, identity.ProcessName, identity.ExecutablePath,
                cls.Process.Publisher, cls.Process.FileDescription, cls.Process.CommandLine,
                cls.Process.HostedServiceName, cls.Process.HostedServiceType, cls.Process.IsSignedOrHasPublisher).IsProtected)
            {
                return new ProcessExecutionOutcome(identity, false, "Pre-termination Audio/Hardware re-check blocked kill.", DeterministicProcessState.TERMINATION_BLOCKED, DateTime.UtcNow);
            }

            // Live re-check for newly opened/minimized/tray windows right before Kill
            if (_sessionDetector.RevalidateLiveProcessIsUserActive(identity.ProcessId, identity.ProcessName, identity.ExecutablePath, out string activeReason))
            {
                return new ProcessExecutionOutcome(identity, false, $"Live revalidation aborted termination: {activeReason}", DeterministicProcessState.USER_LAUNCHED_PROTECTED, DateTime.UtcNow);
            }

            // Live re-check: a host application may have started since classification
            string? hostDependency = FindLiveHostDependency(HostDependencySubject.From(cls.Process));
            if (hostDependency != null)
            {
                return new ProcessExecutionOutcome(identity, false, $"Live revalidation aborted termination: required by active host application {hostDependency}.", DeterministicProcessState.REQUIRED_CHILD_PROCESS, DateTime.UtcNow);
            }

            // Live re-check of Windows/driver, startup and running-application ownership
            var owned = FindLiveOwnershipProtection(live =>
                live.ProcessByPid.TryGetValue(identity.ProcessId, out var current)
                    ? HostDependencySubject.From(current)
                    : HostDependencySubject.From(cls.Process));
            if (owned != null)
            {
                return new ProcessExecutionOutcome(identity, false, $"Live revalidation aborted termination: {owned.Reason}", owned.State, DateTime.UtcNow);
            }

            // SafetyKernel R01-R28 validation
            bool isGaming = false, isEditing = false;
            try
            {
                var wl = WorkloadDetector.Instance.DetectWorkloads().ActiveWorkloads;
                isGaming = wl.Contains(ActiveWorkload.Game);
                isEditing = wl.Contains(ActiveWorkload.VideoEditing) ||
                            wl.Contains(ActiveWorkload.AudioEditing) ||
                            wl.Contains(ActiveWorkload.ThreeDEditing) ||
                            wl.Contains(ActiveWorkload.Rendering);
            }
            catch { isGaming = true; isEditing = true; } // unknown workload: apply the strictest rules

            if (!_safetyKernel.ValidateProcessKill(identity, isGaming, isEditing, out string ruleCode, out string skReason))
            {
                return new ProcessExecutionOutcome(identity, false, skReason, DeterministicProcessState.TERMINATION_BLOCKED, DateTime.UtcNow);
            }

            if (EvaluateRestartCooldown(identity.ExecutablePath, identity.ProcessName, DateTime.UtcNow, out TimeSpan cooldownRemaining))
            {
                return new ProcessExecutionOutcome(
                    identity,
                    false,
                    $"Restart cooldown active ({Math.Ceiling(cooldownRemaining.TotalMinutes)}m remaining): skipped repeated termination for auto-restarting '{identity.ProcessName}'.",
                    DeterministicProcessState.TERMINATION_BLOCKED,
                    DateTime.UtcNow);
            }

            try
            {
                using var proc = Process.GetProcessById(identity.ProcessId);
                if (proc.HasExited)
                {
                    return new ProcessExecutionOutcome(identity, false, "Process already exited naturally prior to termination (skipped).", DeterministicProcessState.TERMINATION_CANCELLED, DateTime.UtcNow);
                }

                // PID recycling guard: never fall back to DateTime.UtcNow on StartTime failure
                if (identity.StartTimeUtc == DateTime.MinValue ||
                    !UnifiedDiscoveryAndIdentityEngine.TryGetProcessStartTimeUtc(proc, out DateTime actualStart) ||
                    Math.Abs((actualStart - identity.StartTimeUtc).TotalSeconds) > 2.0)
                {
                    return new ProcessExecutionOutcome(identity, false, "PID recycled or StartTime unverifiable prior to execution; aborted.", DeterministicProcessState.TERMINATION_CANCELLED, DateTime.UtcNow);
                }

                BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"terminate process {identity.ProcessName}");

                // Attempt graceful shutdown first before force kill
                bool exited = false;
                string terminationMethod = "ForceKill";
                try
                {
                    if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
                    {
                        if (proc.WaitForExit(1500))
                        {
                            exited = true;
                            terminationMethod = "GracefulClose";
                        }
                    }
                }
                catch { }

                if (!exited && !proc.HasExited)
                {
                    proc.Kill(entireProcessTree: false);
                    exited = proc.WaitForExit(3500);
                    terminationMethod = "ForceKillAfterGracefulTimeout";
                }
                else if (proc.HasExited)
                {
                    exited = true;
                }

                // Stage 10: Actual Windows State Verification
                if (!exited)
                {
                    return new ProcessExecutionOutcome(identity, false, $"Process {identity.ProcessName} (PID {identity.ProcessId}) did not exit within timeout.", DeterministicProcessState.TERMINATION_BLOCKED, DateTime.UtcNow);
                }

                RecordProcessTerminationForCooldown(identity.ExecutablePath, identity.ProcessName);

                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = "Process",
                    TargetName = identity.ProcessName,
                    ProcessId = identity.ProcessId,
                    Action = "Terminate",
                    Classification = cls.UniversalClass,
                    Reason = $"[{trigger}/{terminationMethod}] {cls.Reason}",
                    Success = true,
                    OwningAppId = cls.OwningApplication
                });

                return new ProcessExecutionOutcome(
                    identity,
                    true,
                    $"Terminated ({terminationMethod}) and verified exit for {identity.ProcessName} (PID {identity.ProcessId}).",
                    DeterministicProcessState.TERMINATION_VERIFIED,
                    DateTime.UtcNow);
            }
            catch (ArgumentException)
            {
                // Process already gone before GetProcessById -> natural exit, not an optimizer termination
                return new ProcessExecutionOutcome(identity, false, "Process already exited naturally prior to termination (skipped).", DeterministicProcessState.TERMINATION_CANCELLED, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                return new ProcessExecutionOutcome(identity, false, $"Termination failed: {ex.Message}", DeterministicProcessState.TERMINATION_BLOCKED, DateTime.UtcNow);
            }
        }

        private sealed class ServiceExecOutcome
        {
            public bool Success { get; set; }
            public bool AlreadyOptimal { get; set; }
            public bool Blocked { get; set; }
            public bool StoppedRuntime { get; set; }
            public bool StartupChanged { get; set; }
            public long RuntimeCleanupMs { get; set; }
            public long StartupOptMs { get; set; }
            public long VerificationMs { get; set; }
            public string Message { get; set; } = string.Empty;
            public ServiceActionExecutionDetail Detail { get; set; } = new();
        }

        private async Task<(bool Success, bool StartupChanged, string Message)> StopAndOptionallySetManualServiceInternalAsync(
            DiscoveredServiceInfo svc,
            bool allowStartupModify,
            string reason)
        {
            var syntheticCls = new ServiceClassificationResult(
                svc,
                CandidateLifecycleClass.UnwantedBackground,
                UniversalLifecycleClassification.UnauthorizedBackground,
                svc.DisplayName,
                reason,
                IsEligibleToManage: true,
                CanonicalCategory: CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE,
                AiServiceState: svc.IsTriggerStart ? ServiceAiLifecycleState.SAFE_TO_STOP_ONLY : ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE,
                TargetStartupType: allowStartupModify && !svc.IsTriggerStart
                    ? (svc.StartupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart ? ServiceStartupType.Manual : svc.StartupType)
                    : svc.StartupType,
                SafeToStopRuntime: true,
                SafeToModifyStartup: allowStartupModify && !svc.IsTriggerStart);

            if (_classifier.IsPluginDependencyComponent(HostDependencySubject.From(svc)))
                syntheticCls = syntheticCls with { SafeToModifyStartup = false, TargetStartupType = svc.StartupType };

            var r = await StopAndOptimizeServiceInternalAsync(syntheticCls, allowStartupModify, $"AI-PK-SINGLE-{DateTime.UtcNow:yyyyMMddHHmmss}").ConfigureAwait(false);
            return (r.Success || r.AlreadyOptimal, r.StartupChanged, r.Message);
        }

        private async Task<ServiceExecOutcome> StopAndOptimizeServiceInternalAsync(
            ServiceClassificationResult cls,
            bool allowStartupModify,
            string batchId)
        {
            var svc = cls.Service;
            string canonicalTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", svc.ServiceName);
            using var targetLease = TargetExecutionCoordinator.Instance.TryAcquire(canonicalTarget, TimeSpan.FromSeconds(5));
            if (targetLease == null)
            {
                string lockMsg = $"Blocked: Service '{svc.ServiceName}' is currently locked by another optimization engine.";
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = lockMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.BLOCKED.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = lockMsg
                    }
                };
            }

            // Hard Windows Update ownership exclusion (§9) — never automatically stop or disable WU services
            if (ServiceDependencyEngine.IsWindowsUpdateOwnedService(svc.ServiceName))
            {
                string wuMsg = $"Blocked: Windows Update service '{svc.ServiceName}' is owned exclusively by Debloat Windows Update Control.";
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = wuMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.KEEP_ENABLED.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = wuMsg
                    }
                };
            }

            // Live SCM + Registry revalidation immediately prior to mutation (§8, §11)
            var live = QueryLiveServiceState(svc);
            if (!live.Found)
            {
                string missMsg = $"Skipped/Failed: Service '{svc.ServiceName}' no longer exists on host.";
                return new ServiceExecOutcome
                {
                    Success = false,
                    Message = missMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.FAILED.ToString(),
                        FinalStatus = "FAILED",
                        BatchId = batchId,
                        ErrorMessage = missMsg
                    }
                };
            }

            if (live.RunningDependents.Count > 0)
            {
                string depMsg = $"Blocked: Service '{svc.ServiceName}' gained active running dependents ({string.Join(", ", live.RunningDependents)}).";
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = depMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.BLOCKED.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = depMsg
                    }
                };
            }

            bool isGaming = false, isEditing = false;
            try
            {
                var wl = WorkloadDetector.Instance.DetectWorkloads().ActiveWorkloads;
                isGaming = wl.Contains(ActiveWorkload.Game);
                isEditing = wl.Contains(ActiveWorkload.VideoEditing) ||
                            wl.Contains(ActiveWorkload.AudioEditing) ||
                            wl.Contains(ActiveWorkload.ThreeDEditing) ||
                            wl.Contains(ActiveWorkload.Rendering);
            }
            catch { }

            if (!_safetyKernel.ValidateServiceStop(
                svc.ServiceName,
                live.ServiceType,
                live.ControlsAccepted,
                live.StartType,
                hasRunningDependents: live.RunningDependents.Count > 0,
                isGaming,
                isEditing,
                allowClosedAppServiceGovernance: true,
                out _,
                out string skReason,
                svc.DisplayName,
                svc.BinaryPath,
                svc.Publisher))
            {
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = skReason,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.BLOCKED.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = skReason
                    }
                };
            }

            ServiceStartupType currentStartup = live.StartType switch
            {
                2 => live.DelayedAutoStart ? ServiceStartupType.AutomaticDelayedStart : ServiceStartupType.Automatic,
                3 => ServiceStartupType.Manual,
                4 => ServiceStartupType.Disabled,
                _ => svc.StartupType
            };

            bool modifyStartup = allowStartupModify &&
                                 cls.AiServiceState == ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE &&
                                 cls.SafeToModifyStartup &&
                                 cls.TargetStartupType != ServiceStartupType.Unknown;

            ServiceStartupType requestedStartup = modifyStartup ? cls.TargetStartupType : currentStartup;

            // Trigger-start safety invariant (§3B): never force Disabled onto a trigger-start service
            if (live.TriggerStart && requestedStartup == ServiceStartupType.Disabled)
            {
                if (live.RunningState == ServiceRunningState.Running && cls.SafeToStopRuntime)
                {
                    modifyStartup = false;
                    requestedStartup = currentStartup;
                }
                else
                {
                    string trigMsg = $"Trigger-start service '{svc.ServiceName}' preserved; startup not forced to Disabled.";
                    return new ServiceExecOutcome
                    {
                        Blocked = true,
                        Message = trigMsg,
                        Detail = new ServiceActionExecutionDetail
                        {
                            ServiceName = svc.ServiceName,
                            DisplayName = svc.DisplayName,
                            Classification = ServiceAiLifecycleState.CONDITIONAL.ToString(),
                            PreviousStartupType = currentStartup.ToString(),
                            FinalStartupType = currentStartup.ToString(),
                            TriggerStart = live.TriggerStart,
                            FinalStatus = "SKIPPED",
                            BatchId = batchId,
                            Reason = trigMsg
                        }
                    };
                }
            }

            bool needsRuntimeStop = live.RunningState == ServiceRunningState.Running && cls.SafeToStopRuntime;
            bool needsStartupChange = modifyStartup && requestedStartup != currentStartup;

            // Live Idempotency Check (§11): if runtime and startup already match desired state, do NOT create duplicate tx or overwrite backup
            if (!needsRuntimeStop && !needsStartupChange)
            {
                string optMsg = $"Service '{svc.ServiceName}' already optimal ({currentStartup}/{live.RunningState}).";
                return new ServiceExecOutcome
                {
                    Success = true,
                    AlreadyOptimal = true,
                    Message = optMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.ALREADY_OPTIMIZED.ToString(),
                        PreviousRunningState = live.RunningState.ToString(),
                        FinalRunningState = live.RunningState.ToString(),
                        PreviousStartupType = currentStartup.ToString(),
                        TargetStartupType = requestedStartup.ToString(),
                        FinalStartupType = currentStartup.ToString(),
                        DelayedAutoStart = live.DelayedAutoStart,
                        TriggerStart = live.TriggerStart,
                        SharedHost = (live.ServiceType & 0x20u) != 0,
                        FinalStatus = "ALREADY_OPTIMAL",
                        BatchId = batchId,
                        Reason = optMsg
                    }
                };
            }

            // Never kill a running service that cannot be safely stopped cleanly via SCM (§8, §10)
            if (live.RunningState == ServiceRunningState.Running && !cls.SafeToStopRuntime)
            {
                string unsafeStopMsg = $"Blocked: Service '{svc.ServiceName}' is active/running and not marked safe to stop at runtime.";
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = unsafeStopMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.CONDITIONAL.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = unsafeStopMsg
                    }
                };
            }

            // Live re-check immediately before mutation: a host application may have started since classification
            var hostSubject = HostDependencySubject.From(svc);
            string? hostDependency = FindLiveHostDependency(hostSubject);
            HostDependencySubject LiveServiceSubject(UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot s) =>
                HostDependencySubject.From(s.Services.FirstOrDefault(x =>
                    x.ServiceName.Equals(svc.ServiceName, StringComparison.OrdinalIgnoreCase)) ?? svc);
            string? blockReason = hostDependency != null
                ? $"required by active host application {hostDependency}."
                : FindLiveOwnershipProtection(LiveServiceSubject)?.Reason;
            if (blockReason != null)
            {
                string hostMsg = $"Blocked: Service '{svc.ServiceName}': {blockReason}";
                return new ServiceExecOutcome
                {
                    Blocked = true,
                    Message = hostMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.BLOCKED.ToString(),
                        FinalStatus = "BLOCKED",
                        BatchId = batchId,
                        Reason = hostMsg
                    }
                };
            }

            // Preserve any existing active transaction baseline (cross-engine backup non-overwrite guarantee)
            var existingV4Tx = _rollbackEngine.GetActiveServiceTransaction(svc.ServiceName);
            string basePreviousStartup = existingV4Tx != null
                ? existingV4Tx.PreviousState
                : currentStartup.ToString();
            string basePreviousRunning = existingV4Tx != null
                ? (existingV4Tx.PreviousRunningState ?? live.RunningState.ToString())
                : live.RunningState.ToString();
            bool baseDelayed = existingV4Tx?.PreviousDelayedAutoStart ?? live.DelayedAutoStart;
            bool baseTrigger = existingV4Tx?.PreviousTriggerStart ?? live.TriggerStart;

            var v4Tx = new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "Service",
                TargetIdentifier = svc.ServiceName,
                PreviousState = basePreviousStartup,
                NewState = requestedStartup.ToString(),
                PreviousRunningState = basePreviousRunning,
                PreviousDelayedAutoStart = baseDelayed,
                PreviousTriggerStart = baseTrigger,
                Reason = $"AI Process Killer: {cls.Reason}",
                Applied = false
            };

            if (existingV4Tx == null)
            {
                _rollbackEngine.RecordTransaction(v4Tx);
            }

            var jEntry = _journal.RecordPreModification(
                $"svc:{svc.ServiceName}",
                svc.ServiceName,
                AppComponentType.WindowsService,
                svc.DisplayName,
                currentStartup,
                live.RunningState,
                requestedStartup,
                needsRuntimeStop ? ServiceRunningState.Stopped : live.RunningState,
                needsRuntimeStop && needsStartupChange ? $"StopAndSet{requestedStartup}" : (needsRuntimeStop ? "StopService" : $"SetStartup{requestedStartup}"),
                cls.Reason,
                OwnershipConfidence.High,
                transactionId: existingV4Tx?.TransactionId ?? v4Tx.TransactionId,
                originalDelayedAutoStart: baseDelayed,
                originalTriggerStart: baseTrigger,
                batchId: batchId);

            bool stoppedNow = false;
            bool startupChangedNow = false;
            long rtMs = 0, stMs = 0, verMs = 0;

            try
            {
                // Phase A: Runtime Service Cleanup (§3A) — SCM stop only, never kill shared svchost.exe
                if (needsRuntimeStop)
                {
                    if (live.ControlsAccepted != 0 && (live.ControlsAccepted & 0x00000001u) == 0)
                    {
                        if (existingV4Tx == null) _rollbackEngine.DiscardUnappliedTransaction(v4Tx);
                        _journal.RecordPostModification(jEntry.Id, false, "Service does not accept SERVICE_CONTROL_STOP.");
                        return new ServiceExecOutcome
                        {
                            Success = false,
                            Message = $"Service '{svc.ServiceName}' does not support Stop.",
                            Detail = new ServiceActionExecutionDetail
                            {
                                ServiceName = svc.ServiceName,
                                DisplayName = svc.DisplayName,
                                Classification = ServiceAiLifecycleState.FAILED.ToString(),
                                FinalStatus = "FAILED",
                                BatchId = batchId,
                                ErrorMessage = "Service does not accept SERVICE_CONTROL_STOP."
                            }
                        };
                    }

                    var swRt = Stopwatch.StartNew();
                    bool stopCallOk = _serviceManager.Stop(svc.ServiceName);
                    await Task.Yield();
                    var postStopLive = QueryLiveServiceState(svc);
                    swRt.Stop();
                    rtMs = swRt.ElapsedMilliseconds;

                    if (!stopCallOk || !postStopLive.Found || postStopLive.RunningState != ServiceRunningState.Stopped)
                    {
                        if (existingV4Tx == null) _rollbackEngine.DiscardUnappliedTransaction(v4Tx);
                        string stopErr = $"Service '{svc.ServiceName}' stop failed or timed out (State={postStopLive.RunningState}); startup modification aborted.";
                        _journal.RecordPostModification(jEntry.Id, false, stopErr);
                        return new ServiceExecOutcome
                        {
                            Success = false,
                            RuntimeCleanupMs = rtMs,
                            Message = stopErr,
                            Detail = new ServiceActionExecutionDetail
                            {
                                ServiceName = svc.ServiceName,
                                DisplayName = svc.DisplayName,
                                Classification = ServiceAiLifecycleState.FAILED.ToString(),
                                PreviousRunningState = live.RunningState.ToString(),
                                FinalRunningState = postStopLive.RunningState.ToString(),
                                PreviousStartupType = currentStartup.ToString(),
                                TargetStartupType = requestedStartup.ToString(),
                                FinalStartupType = currentStartup.ToString(),
                                FinalStatus = "FAILED",
                                BatchId = batchId,
                                ErrorMessage = stopErr
                            }
                        };
                    }

                    stoppedNow = true;
                }

                // Phase B: Persistent Windows Startup Optimization (§3B)
                if (needsStartupChange)
                {
                    var swSt = Stopwatch.StartNew();
                    bool setOk;
                    var interfaceTarget = ToInterfaceStartupType(requestedStartup);
                    string? lateDependency = FindLiveHostDependency(hostSubject)
                        ?? FindLiveOwnershipProtection(LiveServiceSubject)?.Reason;
                    if (lateDependency != null)
                    {
                        setOk = false; // falls into the rollback path below
                    }
                    else if (_serviceManager is WindowsServiceManager winSvcMgr)
                    {
                        setOk = winSvcMgr.SetStartupTypeDetailed(svc.ServiceName, interfaceTarget, out _);
                    }
                    else
                    {
                        setOk = _serviceManager.SetStartupType(svc.ServiceName, interfaceTarget);
                    }
                    swSt.Stop();
                    stMs = swSt.ElapsedMilliseconds;

                    var swVer = Stopwatch.StartNew();
                    var (verified, verMsg) = VerifyServiceStateForLifecycle(svc.ServiceName, requestedStartup.ToString(), cls.TargetStartupType);
                    swVer.Stop();
                    verMs = swVer.ElapsedMilliseconds;

                    if (!setOk || !verified)
                    {
                        string failStatus = setOk && !verified ? "FAILED_VERIFICATION" : "FAILED";
                        string failMsg = lateDependency != null
                            ? $"Startup change of '{svc.ServiceName}' aborted; still required: {lateDependency}"
                            : !setOk
                            ?$"Failed to change startup type of service '{svc.ServiceName}' to {requestedStartup}."
                            : $"Readback verification failed for '{svc.ServiceName}': {verMsg}";

                        bool rbAttempted = false, rbVerified = false;
                        if (stoppedNow || setOk)
                        {
                            rbAttempted = true;
                            rbVerified = _rollbackEngine.TryRollbackTransaction(
                                v4Tx,
                                _serviceManager,
                                s =>
                                {
                                    var q = QueryLiveServiceState(new DiscoveredServiceInfo { ServiceName = s });
                                    return (q.Found, (int)q.StartType, q.DelayedAutoStart);
                                });
                        }
                        if (!rbAttempted && existingV4Tx == null)
                        {
                            _rollbackEngine.DiscardUnappliedTransaction(v4Tx);
                        }

                        _journal.RecordPostModification(jEntry.Id, false, failMsg);
                        return new ServiceExecOutcome
                        {
                            Success = false,
                            RuntimeCleanupMs = rtMs,
                            StartupOptMs = stMs,
                            VerificationMs = verMs,
                            Message = failMsg,
                            Detail = new ServiceActionExecutionDetail
                            {
                                ServiceName = svc.ServiceName,
                                DisplayName = svc.DisplayName,
                                Classification = ServiceAiLifecycleState.FAILED.ToString(),
                                PreviousRunningState = live.RunningState.ToString(),
                                FinalRunningState = QueryLiveServiceState(svc).RunningState.ToString(),
                                PreviousStartupType = currentStartup.ToString(),
                                TargetStartupType = requestedStartup.ToString(),
                                FinalStartupType = currentStartup.ToString(),
                                DelayedAutoStart = live.DelayedAutoStart,
                                TriggerStart = live.TriggerStart,
                                SharedHost = (live.ServiceType & 0x20u) != 0,
                                FinalStatus = failStatus,
                                BatchId = batchId,
                                ErrorMessage = failMsg,
                                RollbackAttempted = rbAttempted,
                                RollbackVerified = rbVerified
                            }
                        };
                    }

                    startupChangedNow = true;
                }
                else if (stoppedNow)
                {
                    var swVer = Stopwatch.StartNew();
                    var postLive = QueryLiveServiceState(svc);
                    swVer.Stop();
                    verMs = swVer.ElapsedMilliseconds;

                    if (postLive.RunningState != ServiceRunningState.Stopped)
                    {
                        if (existingV4Tx == null) _rollbackEngine.DiscardUnappliedTransaction(v4Tx);
                        _journal.RecordPostModification(jEntry.Id, false, "Service failed post-stop state readback.");
                        return new ServiceExecOutcome
                        {
                            Success = false,
                            RuntimeCleanupMs = rtMs,
                            VerificationMs = verMs,
                            Message = $"Service '{svc.ServiceName}' post-stop readback failed (State={postLive.RunningState}).",
                            Detail = new ServiceActionExecutionDetail
                            {
                                ServiceName = svc.ServiceName,
                                DisplayName = svc.DisplayName,
                                Classification = ServiceAiLifecycleState.FAILED.ToString(),
                                FinalStatus = "FAILED_VERIFICATION",
                                BatchId = batchId,
                                ErrorMessage = $"Expected Stopped, got {postLive.RunningState}"
                            }
                        };
                    }
                }

                // Mark applied ONLY after independent verification succeeds
                if (existingV4Tx == null)
                {
                    v4Tx.Applied = true;
                    _rollbackEngine.RecordTransaction(v4Tx);
                }

                _journal.RecordPostModification(jEntry.Id, true);

                // Preserve cross-engine ownership/baseline if already recorded by Core Optimization
                try
                {
                    if (!_appliedStateManager.TryGetRecord(canonicalTarget, out var prevApp) || prevApp == null || prevApp.StateClassification != "AppliedAndVerified")
                    {
                        _appliedStateManager.RecordApplied(
                            canonicalTarget,
                            $"SVC_{svc.ServiceName}",
                            "AiProcessKiller",
                            "AiProcessKiller",
                            basePreviousStartup,
                            requestedStartup.ToString(),
                            verified: true,
                            rollbackAvailable: true,
                            batchId,
                            "Service");
                    }
                }
                catch { }

                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = "Service",
                    TargetName = svc.ServiceName,
                    Action = stoppedNow && startupChangedNow ? $"StopAnd{requestedStartup}" : (stoppedNow ? "StopService" : $"Set{requestedStartup}"),
                    Classification = UniversalLifecycleClassification.UnauthorizedBackground,
                    Reason = cls.Reason,
                    Success = true,
                    OwningAppId = svc.DisplayName
                });

                var finalLive = QueryLiveServiceState(svc);
                string actionLabel = stoppedNow && startupChangedNow
                    ? $"Stopped & set {requestedStartup}"
                    : (stoppedNow ? "Stopped runtime (startup preserved)" : $"Set startup {requestedStartup}");
                string okMsg = $"Verified service '{svc.ServiceName}': {actionLabel}.";

                return new ServiceExecOutcome
                {
                    Success = true,
                    StoppedRuntime = stoppedNow,
                    StartupChanged = startupChangedNow,
                    RuntimeCleanupMs = rtMs,
                    StartupOptMs = stMs,
                    VerificationMs = verMs,
                    Message = okMsg,
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = cls.AiServiceState.ToString(),
                        PreviousRunningState = live.RunningState.ToString(),
                        FinalRunningState = finalLive.RunningState.ToString(),
                        PreviousStartupType = currentStartup.ToString(),
                        TargetStartupType = requestedStartup.ToString(),
                        FinalStartupType = requestedStartup.ToString(),
                        DelayedAutoStart = live.DelayedAutoStart,
                        TriggerStart = live.TriggerStart,
                        SharedHost = (live.ServiceType & 0x20u) != 0,
                        ActionApplied = actionLabel,
                        FinalStatus = "VERIFIED",
                        TransactionId = existingV4Tx?.TransactionId ?? v4Tx.TransactionId,
                        BatchId = batchId,
                        Reason = cls.Reason
                    }
                };
            }
            catch (Exception ex)
            {
                if (existingV4Tx == null && !stoppedNow && !startupChangedNow)
                    _rollbackEngine.DiscardUnappliedTransaction(v4Tx);
                _journal.RecordPostModification(jEntry.Id, false, ex.Message);
                return new ServiceExecOutcome
                {
                    Success = false,
                    RuntimeCleanupMs = rtMs,
                    StartupOptMs = stMs,
                    VerificationMs = verMs,
                    Message = $"Service '{svc.ServiceName}' error: {ex.Message}",
                    Detail = new ServiceActionExecutionDetail
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        Classification = ServiceAiLifecycleState.FAILED.ToString(),
                        FinalStatus = "FAILED",
                        BatchId = batchId,
                        ErrorMessage = ex.Message
                    }
                };
            }
        }

        private string? FindLiveHostDependency(HostDependencySubject subject)
        {
            try
            {
                return _classifier.FindActiveHostDependency(subject, ProbeLiveHostProcesses());
            }
            catch (Exception ex)
            {
                return $"(host detection failed: {ex.Message}; kept fail-safe)";
            }
        }

        private OwnershipProtection? FindLiveOwnershipProtection(
            Func<UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot, HostDependencySubject> subjectFrom)
        {
            try
            {
                var live = SnapshotOverrideForTests != null
                    ? SnapshotOverrideForTests()
                    : _discovery.GetOrCaptureSnapshot();
                return _classifier.FindOwnershipProtection(subjectFrom(live), live, _sessionDetector.GetActiveSessionsSnapshot());
            }
            catch (Exception ex)
            {
                return new OwnershipProtection(DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED,
                    $"Ownership check failed ({ex.Message}); kept fail-safe.");
            }
        }

        /// <summary>Lightweight live enumeration of running creative, game/launcher, streaming, voice and emulator hosts.</summary>
        private IReadOnlyList<DiscoveredProcessInfo> ProbeLiveHostProcesses()
        {
            if (LiveHostProbeOverrideForTests != null) return LiveHostProbeOverrideForTests();
            if (SnapshotOverrideForTests != null) return SnapshotOverrideForTests().Processes;

            var hosts = new List<DiscoveredProcessInfo>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id <= 4 || p.SessionId <= 0) continue;

                        bool isKnownHostName =
                            BackgroundClassificationEngine.TryGetCreativeHost(p.ProcessName, out _, out _) ||
                            BackgroundClassificationEngine.TryGetGeneralHost(p.ProcessName, null, out _, out _);

                        string path = string.Empty;
                        if (ProcessIdentitySafety.TryResolveExecutablePath(p.Id, p, out string resolved, out _, out _))
                            path = UnifiedDiscoveryAndIdentityEngine.NormalizeExecutablePath(resolved);

                        if (!isKnownHostName &&
                            !BackgroundClassificationEngine.TryGetGeneralHost(p.ProcessName, path, out _, out _))
                        {
                            continue;
                        }

                        DateTime startUtc = UnifiedDiscoveryAndIdentityEngine.TryGetProcessStartTimeUtc(p, out DateTime parsedStart)
                            ? parsedStart
                            : DateTime.MinValue;

                        hosts.Add(new DiscoveredProcessInfo
                        {
                            Identity = new ProcessStableIdentity(p.Id, startUtc, p.ProcessName, path, p.SessionId, 0, string.Empty)
                        });
                    }
                    catch { }
                }
            }
            return hosts;
        }

        /// <summary>
        /// When a host application is running, undoes this engine's own earlier stop/startup change on services
        /// that host needs, through the existing rollback transaction. A service whose startup type was changed
        /// by anyone else since is left alone.
        /// </summary>
        private List<string> RestoreDependenciesForActiveHosts(
            IReadOnlyList<DiscoveredServiceInfo> services,
            IReadOnlyList<DiscoveredProcessInfo> processes)
        {
            var messages = new List<string>();
            if (!processes.Any(p =>
                    BackgroundClassificationEngine.TryGetCreativeHost(p.Identity.ProcessName, out _, out _) ||
                    BackgroundClassificationEngine.TryGetGeneralHost(p.Identity.ProcessName, p.Identity.ExecutablePath, out _, out _)))
                return messages;

            var tracked = _journal.Load().Entries
                .Where(e => !e.IsReverted && e.Success && e.ComponentType == AppComponentType.WindowsService)
                .GroupBy(e => e.ComponentName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var entries in tracked)
            {
                var svc = services.FirstOrDefault(s => s.ServiceName.Equals(entries.Key, StringComparison.OrdinalIgnoreCase));
                if (svc == null) continue;

                string? dependency = _classifier.FindActiveHostDependency(HostDependencySubject.From(svc), processes);
                if (dependency == null) continue;

                var latest = entries.OrderByDescending(e => e.Timestamp).First();
                var oldest = entries.OrderBy(e => e.Timestamp).First();
                var live = QueryLiveServiceState(svc);
                if (!live.Found) continue;

                uint leftByEngine = latest.RequestedStartupType switch
                {
                    ServiceStartupType.Disabled => 4u,
                    ServiceStartupType.Manual => 3u,
                    _ => 2u
                };
                if (live.StartType != leftByEngine) continue;

                string canonicalTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", svc.ServiceName);
                using var lease = TargetExecutionCoordinator.Instance.TryAcquire(canonicalTarget, TimeSpan.FromSeconds(5));
                if (lease == null) continue;

                var tx = _rollbackEngine.GetActiveServiceTransaction(svc.ServiceName) ?? new V4TransactionRecord
                {
                    TransactionId = oldest.TransactionId,
                    BatchId = string.IsNullOrWhiteSpace(oldest.BatchId) ? "AI-PK-HOST-RESTORE" : oldest.BatchId,
                    TargetType = "Service",
                    TargetIdentifier = svc.ServiceName,
                    PreviousState = oldest.OriginalDelayedAutoStart && oldest.OriginalStartupType == ServiceStartupType.Automatic
                        ? "AutomaticDelayedStart"
                        : oldest.OriginalStartupType.ToString(),
                    NewState = latest.RequestedStartupType.ToString(),
                    PreviousRunningState = oldest.OriginalRunningState.ToString(),
                    PreviousDelayedAutoStart = oldest.OriginalDelayedAutoStart,
                    PreviousTriggerStart = oldest.OriginalTriggerStart,
                    Applied = true
                };

                // Nothing to undo when the service already matches its original state
                bool wasRunning = string.Equals(tx.PreviousRunningState, nameof(ServiceRunningState.Running), StringComparison.OrdinalIgnoreCase);
                bool startupChanged = !string.Equals(tx.PreviousState, latest.RequestedStartupType.ToString(), StringComparison.OrdinalIgnoreCase);
                if (!startupChanged && (!wasRunning || live.RunningState == ServiceRunningState.Running)) continue;

                bool ok = _rollbackEngine.TryRollbackTransaction(tx, _serviceManager, name =>
                {
                    var q = QueryLiveServiceState(new DiscoveredServiceInfo { ServiceName = name });
                    return (q.Found, (int)q.StartType, q.DelayedAutoStart);
                });

                if (ok)
                {
                    foreach (var entry in entries) _journal.MarkReverted(entry.Id);
                    try { _appliedStateManager.RecordRollback(canonicalTarget, tx.PreviousState); } catch { }
                }

                string message = ok
                    ? $"Restored service '{svc.ServiceName}' for {dependency}: {tx.RestorationResult}"
                    : $"Could not restore service '{svc.ServiceName}' for {dependency}: {tx.RestorationResult}";
                messages.Add(message);
                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = "Service",
                    TargetName = svc.ServiceName,
                    Action = "RestoreForActiveHost",
                    Classification = UniversalLifecycleClassification.ActiveSessionDependency,
                    Reason = message,
                    Success = ok,
                    OwningAppId = svc.DisplayName
                });
            }

            return messages;
        }

        private (bool Found, uint ServiceType, uint ControlsAccepted, uint StartType, bool DelayedAutoStart, bool TriggerStart, int HostingPid, ServiceRunningState RunningState, List<string> RunningDependents) QueryLiveServiceState(DiscoveredServiceInfo svc)
        {
            if (LiveScmQueryOverrideForTests != null)
            {
                return LiveScmQueryOverrideForTests(svc.ServiceName);
            }

            bool found = UnifiedDiscoveryAndIdentityEngine.TryQuerySingleServiceStartupDetails(
                svc.ServiceName,
                out _,
                out bool delayed,
                out bool trigger,
                out var runState,
                out uint svcType,
                out uint ctrls,
                out uint startType,
                out int hostPid,
                out var runningDeps);

            return (found, svcType, ctrls, startType, delayed, trigger, hostPid, runState, runningDeps);
        }

        private (bool Verified, string Message) VerifyServiceStateForLifecycle(string serviceName, string expectedStateStr, ServiceStartupType expectedStartup)
        {
            if (VerifyServiceOverrideForTests != null)
                return VerifyServiceOverrideForTests(serviceName, expectedStateStr);

            if (LiveScmQueryOverrideForTests != null)
            {
                var q = LiveScmQueryOverrideForTests(serviceName);
                uint expectedRaw = expectedStartup switch
                {
                    ServiceStartupType.Disabled => 4u,
                    ServiceStartupType.Manual => 3u,
                    _ => 2u
                };
                bool ok = q.Found && q.StartType == expectedRaw;
                return (ok, ok ? $"Verified {expectedStateStr} (Start={q.StartType})" : $"Expected Start={expectedRaw}, got Start={q.StartType}");
            }

            var cand = new OptimizationCandidateDto
            {
                CandidateId = $"SVC_{serviceName}",
                TargetType = "Service",
                TargetIdentifier = serviceName,
                TargetState = expectedStateStr
            };
            bool verified = _verifier.VerifyAction(cand, out string msg);
            return (verified, msg);
        }

        public bool TryDisableStartupEntrySafely(StartupSourceCandidate cand, AdaptiveProcessManagerConfig config, bool bypassEnabledCheck = false)
        {
            if (cand == null || (!bypassEnabledCheck && !IsProcessKillerEnabledInSettings(config))) return false;
            if (!IsStartupEntrySafeToDisable(cand, config)) return false;
            return TryDisableStartupEntryInternal(cand);
        }

        public async Task<(bool Success, string OperationId, string TargetId, string CanonicalCategory, string FinalState, string ErrorCode, string ReadBackResult, bool RequiresAdmin, bool RollbackAvailable, string Message)> SetStartupGovernanceAsync(
            string targetId,
            bool disable,
            AdaptiveProcessManagerConfig config,
            string reason = "Third-party startup governance")
        {
            string opId = $"pk-gov-{Guid.NewGuid():N}";
            if (string.IsNullOrWhiteSpace(targetId))
                return (false, opId, targetId, nameof(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW), "FAILED", "INVALID_TARGET", string.Empty, false, false, "Target identifier is required.");

            _protection.EnsureLiveAudioHardwareInventory();
            _sessionDetector.EnsureSnapshot(forceRefresh: true);
            var activeSessions = _sessionDetector.GetActiveSessionsSnapshot();
            var snapshot = _discovery.CaptureLiveSnapshot();

            // Service startup target: "svc:<ServiceName>" or exact service name
            string svcName = targetId.StartsWith("svc:", StringComparison.OrdinalIgnoreCase) ? targetId[4..] : targetId;
            var svc = snapshot.Services.FirstOrDefault(s => s.ServiceName.Equals(svcName, StringComparison.OrdinalIgnoreCase));
            if (svc != null)
            {
                string canonicalSvcId = $"svc:{svc.ServiceName}";
                // Explicit user disable stays possible for plugin services while no host application needs them
                var svcCls = _classifier.ClassifyService(svc, snapshot, config, activeSessions, preservePluginStartup: !disable);
                if (!disable)
                {
                    var activeTx = _rollbackEngine.GetActiveServiceTransaction(svc.ServiceName);
                    var jEntry = _journal.GetActiveEntryForComponent(svc.ServiceName);
                    var targetStartup = (jEntry != null && jEntry.OriginalStartupType != ServiceStartupType.Unknown)
                        ? jEntry.OriginalStartupType
                        : ServiceStartupType.Manual;
                    var tx = activeTx ?? new V4TransactionRecord
                    {
                        TransactionId = jEntry?.TransactionId ?? Guid.NewGuid().ToString("N"),
                        BatchId = jEntry?.BatchId ?? "AI-PK-GOV-RESTORE",
                        TargetType = "Service",
                        TargetIdentifier = svc.ServiceName,
                        PreviousState = (jEntry?.OriginalDelayedAutoStart ?? false) && targetStartup == ServiceStartupType.Automatic
                            ? "AutomaticDelayedStart"
                            : targetStartup.ToString(),
                        PreviousRunningState = (jEntry?.OriginalRunningState ?? ServiceRunningState.Unknown).ToString(),
                        PreviousDelayedAutoStart = jEntry?.OriginalDelayedAutoStart ?? svc.IsDelayedAutoStart,
                        PreviousTriggerStart = jEntry?.OriginalTriggerStart ?? svc.IsTriggerStart,
                        Applied = true
                    };

                    if (!_rollbackEngine.TryRollbackTransaction(tx, _serviceManager))
                    {
                        bool adminErr = tx.RestorationResult.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
                                        tx.RestorationResult.Contains("Failed", StringComparison.OrdinalIgnoreCase);
                        return (false, opId, targetId, svcCls.CanonicalCategory.ToString(), adminErr ? "REQUIRES_ADMIN" : "FAILED", adminErr ? "REQUIRES_ADMIN" : "EXECUTION_FAILED", svc.StartupType.ToString(), adminErr, true, tx.RestorationResult);
                    }

                    UnifiedDiscoveryAndIdentityEngine.TryQuerySingleServiceScm(
                        svc.ServiceName, out _, out _, out uint liveStart, out _, out var liveRunning, out _);
                    string liveReadback = $"{(liveStart == 2 ? tx.PreviousState : (liveStart == 3 ? "Manual" : "Disabled"))}/{liveRunning}";
                    if (jEntry != null) _journal.MarkReverted(jEntry.Id);
                    try
                    {
                        string canTarget = GlobalOptimizationRegistry.NormalizeTarget("Service", svc.ServiceName);
                        _appliedStateManager.RecordRollback(canTarget, tx.PreviousState);
                    }
                    catch { }
                    string restoreMsg = $"Restored service '{svc.ServiceName}' ({tx.RestorationResult}) and verified Windows readback.";
                    _ledger.MarkTargetOutcome(canonicalSvcId, true, "RestoredByUser", restoreMsg, userRestoredPin: true);
                    return (true, opId, targetId, svcCls.CanonicalCategory.ToString(), "STARTUP_ENABLED", "NONE", liveReadback, false, false, restoreMsg);
                }

                if (svcCls.LifecycleClass != CandidateLifecycleClass.UnwantedBackground ||
                    svcCls.CanonicalCategory != CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE)
                {
                    return (false, opId, targetId, svcCls.CanonicalCategory.ToString(), "PROTECTED", "PROTECTED_TARGET", svc.StartupType.ToString(), false, false, svcCls.Reason);
                }

                var govOutcome = await StopAndOptimizeServiceInternalAsync(svcCls, allowStartupModify: true, $"AI-PK-GOV-{DateTime.UtcNow:yyyyMMddHHmmss}").ConfigureAwait(false);
                bool ok = govOutcome.Success || govOutcome.AlreadyOptimal;
                string msg = govOutcome.Message;
                bool adminReq = !ok && (msg.Contains("administrator", StringComparison.OrdinalIgnoreCase) || msg.Contains("Failed", StringComparison.OrdinalIgnoreCase));
                _ledger.MarkTargetOutcome(canonicalSvcId, ok, ok ? "GovernedDisabled" : "Failed", msg, userRestoredPin: ok ? false : null);
                return (ok, opId, targetId, svcCls.CanonicalCategory.ToString(),
                    ok ? "STARTUP_DISABLED" : (adminReq ? "REQUIRES_ADMIN" : "FAILED"),
                    ok ? "NONE" : (adminReq ? "REQUIRES_ADMIN" : "EXECUTION_FAILED"),
                    ok ? $"{svcCls.TargetStartupType}/{govOutcome.Detail.FinalRunningState}" : svc.StartupType.ToString(),
                    adminReq, ok, msg);
            }

            // StartupEntry / RunOnce / Folder / ScheduledTask / MSIX target
            var cand = snapshot.StartupCandidates.FirstOrDefault(c =>
                StartupGovernanceLedger.BuildStartupTargetId(c).Equals(targetId, StringComparison.OrdinalIgnoreCase) ||
                $"{c.LocationPath}|{c.ValueOrTaskName}".Equals(targetId, StringComparison.OrdinalIgnoreCase) ||
                c.ValueOrTaskName.Equals(targetId, StringComparison.OrdinalIgnoreCase));
            if (cand == null)
                return (false, opId, targetId, nameof(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW), "FAILED", "NOT_FOUND", string.Empty, false, false, $"Startup target '{targetId}' not found.");

            string canonicalStId = StartupGovernanceLedger.BuildStartupTargetId(cand);
            var stCls = _classifier.ClassifyStartupCandidate(cand, snapshot, config, activeSessions);
            if (!disable)
            {
                var jEntry = _journal.GetActiveEntryForComponent(cand.ValueOrTaskName) ??
                             _journal.GetActiveEntryForComponent($"{cand.LocationPath}|{cand.ValueOrTaskName}");
                bool restored = RestoreStartupEntryInternal(cand, jEntry);
                if (restored && jEntry != null) _journal.MarkReverted(jEntry.Id);
                string rMsg = restored ? $"Restored startup entry '{cand.ValueOrTaskName}' and verified Windows readback." : $"Failed to restore startup entry '{cand.ValueOrTaskName}'.";
                _ledger.MarkTargetOutcome(canonicalStId, restored, restored ? "RestoredByUser" : "Failed", rMsg, userRestoredPin: restored ? true : null);
                return (restored, opId, targetId, stCls.CanonicalCategory.ToString(),
                    restored ? "STARTUP_ENABLED" : "FAILED",
                    restored ? "NONE" : "EXECUTION_FAILED",
                    restored ? "Enabled" : "Disabled",
                    !restored && (cand.UserScope.Contains("LocalMachine", StringComparison.OrdinalIgnoreCase) || cand.SourceType == StartupSourceType.ScheduledTask),
                    restored,
                    rMsg);
            }

            if (stCls.CanonicalCategory != CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE || !stCls.IsEligibleToManage)
            {
                return (false, opId, targetId, stCls.CanonicalCategory.ToString(), "PROTECTED", "PROTECTED_TARGET",
                    cand.OriginalEnabledState ? "Enabled" : "Disabled", false, false, stCls.Reason);
            }

            bool okSt = TryDisableStartupEntryInternal(cand);
            bool needsAdmin = cand.UserScope.Contains("LocalMachine", StringComparison.OrdinalIgnoreCase) || cand.SourceType == StartupSourceType.ScheduledTask;
            string govMsg = okSt
                ? $"Disabled unwanted auto-start '{cand.ValueOrTaskName}' ({cand.SourceType}) and verified Windows readback."
                : $"Could not disable startup entry '{cand.ValueOrTaskName}'{(needsAdmin ? " (administrator privileges may be required)" : "")}.";
            _ledger.MarkTargetOutcome(canonicalStId, okSt, okSt ? "GovernedDisabled" : "Failed", govMsg, userRestoredPin: okSt ? false : null);
            return (okSt, opId, targetId, stCls.CanonicalCategory.ToString(),
                okSt ? "STARTUP_DISABLED" : (needsAdmin ? "REQUIRES_ADMIN" : "FAILED"),
                okSt ? "NONE" : (needsAdmin ? "REQUIRES_ADMIN" : "EXECUTION_FAILED"),
                okSt ? "Disabled" : (cand.OriginalEnabledState ? "Enabled" : "Disabled"),
                !okSt && needsAdmin, okSt, govMsg);
        }

        private bool IsStartupEntrySafeToDisable(StartupSourceCandidate cand, AdaptiveProcessManagerConfig config)
        {
            _protection.EnsureLiveAudioHardwareInventory();
            _sessionDetector.EnsureSnapshot(forceRefresh: true);
            var activeSessions = _sessionDetector.GetActiveSessionsSnapshot();
            var snapshot = _discovery.CaptureLiveSnapshot();
            var cls = _classifier.ClassifyStartupCandidate(cand, snapshot, config, activeSessions);
            return cls.LifecycleClass == CandidateLifecycleClass.UnwantedBackground &&
                   cls.CanonicalCategory == CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE &&
                   cls.IsEligibleToManage;
        }

        private bool TryDisableStartupEntryInternal(StartupSourceCandidate cand)
        {
            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"disable startup entry {cand.ValueOrTaskName}");
            string keyId = $"{cand.LocationPath}|{cand.ValueOrTaskName}";
            var compType = cand.SourceType == StartupSourceType.ScheduledTask
                ? AppComponentType.ScheduledTask
                : AppComponentType.StartupEntry;

            string rawBackup = cand.SourceType switch
            {
                StartupSourceType.MsixStartupTask => (cand.RawOriginalDword ?? 2).ToString(),
                StartupSourceType.MsixBackgroundTask => (cand.RawOriginalDword ?? 0).ToString(),
                StartupSourceType.RegistryRunOnce or StartupSourceType.PoliciesRun => cand.OriginalConfiguration,
                _ => cand.RawOriginalBytesHex
            };

            var entry = _journal.RecordPreModification(
                keyId,
                cand.ValueOrTaskName,
                compType,
                cand.OwningAppId,
                ServiceStartupType.Automatic,
                ServiceRunningState.Unknown,
                ServiceStartupType.Disabled,
                ServiceRunningState.Stopped,
                cand.SourceType switch
                {
                    StartupSourceType.ScheduledTask => "DisableScheduledTask",
                    StartupSourceType.MsixStartupTask => "DisableMsixStartupTask",
                    StartupSourceType.MsixBackgroundTask => "DisableMsixBackgroundTask",
                    StartupSourceType.RegistryRunOnce or StartupSourceType.PoliciesRun => "DisableRegistryAutoRun",
                    _ => "DisableStartupApproved"
                },
                $"Verified non-essential third-party startup registration ({cand.SourceType}).",
                OwnershipConfidence.High);

            // Persist exact metadata for crash-safe / service-restart exact rollback
            _journal.RecordOriginalMetadata(entry.Id, cand.OwnerUserSid, cand.LocationPath, cand.ValueOrTaskName, rawBackup);

            bool ok = cand.SourceType switch
            {
                StartupSourceType.ScheduledTask => SetScheduledTaskEnabled(cand.ValueOrTaskName, enabled: false),
                StartupSourceType.MsixStartupTask => SetMsixStartupTaskState(cand, enabled: false, restoreDword: null),
                StartupSourceType.MsixBackgroundTask => SetMsixBackgroundTaskState(cand, enabled: false, restorePackedState: null),
                StartupSourceType.RegistryRunOnce or StartupSourceType.PoliciesRun => SetDirectRegistryAutoRunState(cand, enabled: false, rawBackup),
                StartupSourceType.StartupFolder => SetStartupApprovedFolderState(cand.LocationPath, cand.ValueOrTaskName, enabled: false, ResolveTargetUserSid(cand), restoreHex: null),
                _ => SetClassicRunApprovedState(cand, enabled: false, restoreHex: null)
            };

            _journal.RecordPostModification(entry.Id, ok, ok ? null : "Failed to update Windows startup state or readback verification failed.");
            if (ok)
            {
                _audit.LogEvent(new LifecycleAuditEvent
                {
                    TargetType = compType.ToString(),
                    TargetName = cand.ValueOrTaskName,
                    Action = "DisableAutoStart",
                    Classification = UniversalLifecycleClassification.UnauthorizedBackground,
                    Reason = $"Disabled unwanted auto-start '{cand.ValueOrTaskName}' ({cand.SourceType}) with backup.",
                    Success = true,
                    OwningAppId = cand.OwningAppId
                });
            }
            return ok;
        }

        private static bool RestoreStartupEntryInternal(StartupSourceCandidate cand, StateJournalEntry? jEntry)
        {
            string? origRaw = jEntry?.OriginalRawValue;
            string? sid = !string.IsNullOrWhiteSpace(cand.OwnerUserSid) ? cand.OwnerUserSid : jEntry?.OwnerUserSid;

            return cand.SourceType switch
            {
                StartupSourceType.ScheduledTask => SetScheduledTaskEnabled(cand.ValueOrTaskName, enabled: true),
                StartupSourceType.MsixStartupTask => SetMsixStartupTaskState(cand, enabled: true, restoreDword: int.TryParse(origRaw, out int d) ? d : (cand.RawOriginalDword ?? 2)),
                StartupSourceType.MsixBackgroundTask => SetMsixBackgroundTaskState(cand, enabled: true, restorePackedState: int.TryParse(origRaw, out int b) ? b : cand.RawOriginalDword),
                StartupSourceType.RegistryRunOnce or StartupSourceType.PoliciesRun => SetDirectRegistryAutoRunState(cand, enabled: true, !string.IsNullOrWhiteSpace(origRaw) ? origRaw : cand.OriginalConfiguration),
                StartupSourceType.StartupFolder => SetStartupApprovedFolderState(cand.LocationPath, cand.ValueOrTaskName, enabled: true, sid, origRaw),
                _ => SetClassicRunApprovedState(cand, enabled: true, origRaw, sid)
            };
        }

        private static bool RestoreTrackedJournalStartupEntry(StateJournalEntry entry)
        {
            if (entry.Action == "DisableScheduledTask" ||
                entry.OriginalLocationPath.Equals("TaskScheduler", StringComparison.OrdinalIgnoreCase))
            {
                return SetScheduledTaskEnabled(entry.ComponentName, enabled: true);
            }

            if (entry.Action == "DisableMsixBackgroundTask" ||
                entry.OriginalLocationPath.StartsWith(@"BackgroundAccessApplications\", StringComparison.OrdinalIgnoreCase))
            {
                string pkgFamily = entry.OriginalLocationPath.StartsWith(@"BackgroundAccessApplications\", StringComparison.OrdinalIgnoreCase)
                    ? entry.OriginalLocationPath[@"BackgroundAccessApplications\".Length..]
                    : entry.ComponentName;
                var fake = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.MsixBackgroundTask,
                    LocationPath = entry.OriginalLocationPath,
                    PackageFamilyName = pkgFamily,
                    ValueOrTaskName = pkgFamily,
                    OwnerUserSid = entry.OwnerUserSid,
                    ApprovedRegistryPath = $@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{pkgFamily}"
                };
                int? packed = int.TryParse(entry.OriginalRawValue, out int b) ? b : null;
                return SetMsixBackgroundTaskState(fake, enabled: true, packed);
            }

            if (entry.Action == "DisableMsixStartupTask" ||
                entry.OriginalLocationPath.StartsWith(@"AppModel\", StringComparison.OrdinalIgnoreCase))
            {
                string pkgFamily = entry.OriginalLocationPath.StartsWith(@"AppModel\", StringComparison.OrdinalIgnoreCase)
                    ? entry.OriginalLocationPath[@"AppModel\".Length..]
                    : string.Empty;
                var fake = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.MsixStartupTask,
                    LocationPath = entry.OriginalLocationPath,
                    PackageFamilyName = pkgFamily,
                    ValueOrTaskName = entry.ComponentName,
                    OwnerUserSid = entry.OwnerUserSid,
                    ApprovedRegistryPath = !string.IsNullOrEmpty(pkgFamily)
                        ? $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{pkgFamily}\{entry.ComponentName}"
                        : string.Empty
                };
                int restoreDword = int.TryParse(entry.OriginalRawValue, out int d) ? d : 2;
                return SetMsixStartupTaskState(fake, enabled: true, restoreDword);
            }

            if (entry.Action == "DisableRegistryAutoRun" &&
                !string.IsNullOrEmpty(entry.OriginalLocationPath) &&
                !string.IsNullOrEmpty(entry.OriginalRawValue))
            {
                var fake = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRunOnce,
                    LocationPath = entry.OriginalLocationPath,
                    ValueOrTaskName = entry.ComponentName,
                    OwnerUserSid = entry.OwnerUserSid,
                    OriginalConfiguration = entry.OriginalRawValue
                };
                return SetDirectRegistryAutoRunState(fake, enabled: true, entry.OriginalRawValue);
            }

            return RestoreStartupApprovedState(entry.ComponentId, enabled: true, entry.OwnerUserSid, entry.OriginalRawValue);
        }

        private static string? ResolveTargetUserSid(StartupSourceCandidate cand)
        {
            if (!string.IsNullOrWhiteSpace(cand.OwnerUserSid))
                return cand.OwnerUserSid;
            if (!WindowsStartupRegistrar.IsRunningAsSystem())
                return null;
            var sids = WindowsStartupRegistrar.GetInteractiveUserSids();
            if (sids.Count == 1) return sids[0];
            string console = WindowsStartupRegistrar.GetActiveConsoleSessionSid();
            return !string.IsNullOrWhiteSpace(console) ? console : sids.FirstOrDefault();
        }

        private static bool SetClassicRunApprovedState(StartupSourceCandidate cand, bool enabled, string? restoreHex = null, string? sidOverride = null)
        {
            string fullLocation = cand.LocationPath;
            string valName = cand.ValueOrTaskName;
            string? sid = !string.IsNullOrWhiteSpace(sidOverride) ? sidOverride : ResolveTargetUserSid(cand);
            return RestoreStartupApprovedState($"{fullLocation}|{valName}", enabled, sid, restoreHex);
        }

        private static bool SetMsixStartupTaskState(StartupSourceCandidate cand, bool enabled, int? restoreDword)
        {
            try
            {
                int targetDword = enabled ? (restoreDword is 2 or 4 ? restoreDword.Value : 2) : 1;
                string subKey = !string.IsNullOrWhiteSpace(cand.ApprovedRegistryPath)
                    ? cand.ApprovedRegistryPath
                    : $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{cand.PackageFamilyName}\{cand.ValueOrTaskName}";

                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                string? sid = ResolveTargetUserSid(cand);
                if (isSystem && string.IsNullOrWhiteSpace(sid))
                    return false;

                RegistryKey hive = isSystem ? Registry.Users : Registry.CurrentUser;
                string effectiveKey = isSystem ? $@"{sid}\{subKey}" : subKey;

                using var key = hive.OpenSubKey(effectiveKey, writable: true);
                if (key == null) return false;

                key.SetValue("State", targetDword, RegistryValueKind.DWord);
                int readBack = Convert.ToInt32(key.GetValue("State", -1));
                bool ok = enabled ? (readBack == 2 || readBack == 4) : (readBack == 1 || readBack == 0 || readBack == 3);

                // Synchronize StartupApproved\StartupApp so Task Manager displays matching state
                try
                {
                    string saSub = isSystem
                        ? $@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp"
                        : @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupApp";
                    using var saKey = hive.CreateSubKey(saSub, writable: true);
                    if (saKey != null)
                    {
                        byte[] saBytes = new byte[12];
                        saBytes[0] = enabled ? (byte)0x02 : (byte)0x03;
                        Buffer.BlockCopy(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, saBytes, 4, 8);
                        saKey.SetValue(cand.ValueOrTaskName, saBytes, RegistryValueKind.Binary);
                    }
                }
                catch { }

                return ok;
            }
            catch
            {
                return false;
            }
        }

        private static bool SetMsixBackgroundTaskState(StartupSourceCandidate cand, bool enabled, int? restorePackedState)
        {
            try
            {
                string pkg = !string.IsNullOrWhiteSpace(cand.PackageFamilyName) ? cand.PackageFamilyName : cand.ValueOrTaskName;
                if (string.IsNullOrWhiteSpace(pkg)) return false;

                string subKey = !string.IsNullOrWhiteSpace(cand.ApprovedRegistryPath)
                    ? cand.ApprovedRegistryPath
                    : $@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{pkg}";

                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                string? sid = ResolveTargetUserSid(cand);
                if (isSystem && string.IsNullOrWhiteSpace(sid))
                    return false;

                RegistryKey hive = isSystem ? Registry.Users : Registry.CurrentUser;
                string effectiveKey = isSystem ? $@"{sid}\{subKey}" : subKey;

                using var key = hive.CreateSubKey(effectiveKey, writable: true);
                if (key == null) return false;

                if (!enabled)
                {
                    key.SetValue("Disabled", 1, RegistryValueKind.DWord);
                    key.SetValue("DisabledByUser", 1, RegistryValueKind.DWord);
                    int rDis = Convert.ToInt32(key.GetValue("Disabled", 0));
                    int rUsr = Convert.ToInt32(key.GetValue("DisabledByUser", 0));
                    return rDis == 1 && rUsr == 1;
                }
                else
                {
                    int packed = restorePackedState ?? 0;
                    int origDisabled = packed & 1;
                    int origByUser = (packed >> 1) & 1;
                    if (origDisabled == 0)
                        key.DeleteValue("Disabled", throwOnMissingValue: false);
                    else
                        key.SetValue("Disabled", origDisabled, RegistryValueKind.DWord);

                    if (origByUser == 0)
                        key.DeleteValue("DisabledByUser", throwOnMissingValue: false);
                    else
                        key.SetValue("DisabledByUser", origByUser, RegistryValueKind.DWord);

                    int rDis = Convert.ToInt32(key.GetValue("Disabled", 0) ?? 0);
                    int rUsr = Convert.ToInt32(key.GetValue("DisabledByUser", 0) ?? 0);
                    return rDis == origDisabled && rUsr == origByUser;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool SetDirectRegistryAutoRunState(StartupSourceCandidate cand, bool enabled, string? originalCommand)
        {
            try
            {
                int sep = cand.LocationPath.IndexOf('\\');
                if (sep <= 0) return false;
                string hivePrefix = cand.LocationPath[..sep];
                string subPath = cand.LocationPath[(sep + 1)..];

                bool isUser = hivePrefix.Equals("HKCU", StringComparison.OrdinalIgnoreCase);
                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                RegistryKey hive = (!isUser)
                    ? Registry.LocalMachine
                    : (isSystem ? Registry.Users : Registry.CurrentUser);

                string? sid = isUser ? ResolveTargetUserSid(cand) : null;
                if (isUser && isSystem && string.IsNullOrWhiteSpace(sid))
                    return false;

                string effectiveSub = (isUser && isSystem) ? $@"{sid}\{subPath}" : subPath;
                using var key = enabled ? hive.CreateSubKey(effectiveSub, writable: true) : hive.OpenSubKey(effectiveSub, writable: true);
                if (key == null) return false;

                if (enabled)
                {
                    if (string.IsNullOrEmpty(originalCommand)) return false;
                    key.SetValue(cand.ValueOrTaskName, originalCommand, RegistryValueKind.String);
                    return string.Equals(key.GetValue(cand.ValueOrTaskName) as string, originalCommand, StringComparison.Ordinal);
                }
                else
                {
                    key.DeleteValue(cand.ValueOrTaskName, throwOnMissingValue: false);
                    return key.GetValue(cand.ValueOrTaskName) == null;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool SetStartupApprovedFolderState(string locationPath, string itemName, bool enabled, string? ownerSid = null, string? restoreHex = null)
        {
            try
            {
                bool isCommon = locationPath.Contains("Common", StringComparison.OrdinalIgnoreCase);
                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                RegistryKey root = isCommon
                    ? Registry.LocalMachine
                    : (isSystem ? Registry.Users : Registry.CurrentUser);

                string sid = ownerSid ?? (isSystem && !isCommon ? (WindowsStartupRegistrar.GetActiveConsoleSessionSid() is { Length: > 0 } c ? c : WindowsStartupRegistrar.GetInteractiveUserSids().FirstOrDefault() ?? string.Empty) : string.Empty);
                if (!isCommon && isSystem && string.IsNullOrWhiteSpace(sid))
                    return false;

                string approvedSub = isCommon || !isSystem
                    ? @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder"
                    : $@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

                using var key = root.CreateSubKey(approvedSub, writable: true);
                if (key == null) return false;

                byte[] payload = BuildStartupApprovedPayload(enabled, restoreHex);
                key.SetValue(itemName, payload, RegistryValueKind.Binary);

                var readBack = key.GetValue(itemName) as byte[];
                return readBack != null && readBack.Length >= 1 && (enabled ? (readBack[0] & 1) == 0 : (readBack[0] & 1) == 1);
            }
            catch
            {
                return false;
            }
        }

        private static byte[] BuildStartupApprovedPayload(bool enabled, string? restoreHex)
        {
            if (enabled && !string.IsNullOrWhiteSpace(restoreHex))
            {
                try
                {
                    byte[] orig = Convert.FromHexString(restoreHex);
                    if (orig.Length >= 4 && (orig[0] & 1) == 0)
                        return orig;
                }
                catch { }
            }

            byte[] payload = new byte[12];
            payload[0] = enabled ? (byte)0x02 : (byte)0x03;
            Buffer.BlockCopy(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()), 0, payload, 4, 8);
            return payload;
        }

        private static bool SetScheduledTaskEnabled(string taskName, bool enabled)
        {
            try
            {
                string schtasksExe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
                if (!File.Exists(schtasksExe)) schtasksExe = "schtasks.exe";
                var psi = new ProcessStartInfo
                {
                    FileName = schtasksExe,
                    Arguments = $"/Change /TN \"{taskName}\" {(enabled ? "/ENABLE" : "/DISABLE")}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"scheduled task {taskName}");
                using var p = Process.Start(psi);
                if (p == null) return false;
                p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                if (!p.WaitForExit(6000) || p.ExitCode != 0) return false;

                // Readback check via XML file under System32\Tasks
                string cleanRel = taskName.TrimStart('\\');
                string taskFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks", cleanRel);
                if (!File.Exists(taskFile)) return true;
                string xml = File.ReadAllText(taskFile);
                bool hasDisabledTag = xml.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase);
                return enabled ? !hasDisabledTag : hasDisabledTag;
            }
            catch
            {
                return false;
            }
        }

        private static bool RestoreStartupApprovedState(string compoundId, bool enabled, string? ownerSid = null, string? restoreHex = null)
        {
            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"startup approval {compoundId}");
            try
            {
                int sep = compoundId.IndexOf('|');
                if (sep <= 0) return false;

                string fullLocation = compoundId[..sep];
                string valName = compoundId[(sep + 1)..];

                if (fullLocation.StartsWith("StartupFolder", StringComparison.OrdinalIgnoreCase))
                    return SetStartupApprovedFolderState(fullLocation, valName, enabled, ownerSid, restoreHex);
                if (fullLocation.Equals("TaskScheduler", StringComparison.OrdinalIgnoreCase))
                    return SetScheduledTaskEnabled(valName, enabled);

                bool isHkcu = fullLocation.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase);
                bool isSystem = WindowsStartupRegistrar.IsRunningAsSystem();
                RegistryKey root = !isHkcu
                    ? Registry.LocalMachine
                    : (isSystem ? Registry.Users : Registry.CurrentUser);

                string sid = ownerSid ?? (isHkcu && isSystem ? (WindowsStartupRegistrar.GetActiveConsoleSessionSid() is { Length: > 0 } c ? c : WindowsStartupRegistrar.GetInteractiveUserSids().FirstOrDefault() ?? string.Empty) : string.Empty);
                if (isHkcu && isSystem && string.IsNullOrWhiteSpace(sid))
                    return false;

                string subPath = fullLocation[(fullLocation.IndexOf('\\') + 1)..];
                string approvedSub;
                if (subPath.StartsWith(@"SOFTWARE\WOW6432Node\", StringComparison.OrdinalIgnoreCase))
                {
                    approvedSub = subPath.EndsWith(@"\RunOnce", StringComparison.OrdinalIgnoreCase)
                        ? @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\RunOnce32"
                        : @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
                }
                else if (subPath.EndsWith(@"\Policies\Explorer\Run", StringComparison.OrdinalIgnoreCase))
                {
                    approvedSub = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
                }
                else
                {
                    approvedSub = subPath.EndsWith(@"\RunOnce", StringComparison.OrdinalIgnoreCase)
                        ? subPath[..^8] + @"\Explorer\StartupApproved\RunOnce"
                        : subPath.Replace(@"\CurrentVersion\Run", @"\CurrentVersion\Explorer\StartupApproved\Run", StringComparison.OrdinalIgnoreCase);
                }

                string effectiveSub = (isHkcu && isSystem) ? $@"{sid}\{approvedSub}" : approvedSub;

                using var key = root.CreateSubKey(effectiveSub, writable: true);
                if (key == null) return false;

                byte[] payload = BuildStartupApprovedPayload(enabled, restoreHex);
                key.SetValue(valName, payload, RegistryValueKind.Binary);
                var readBack = key.GetValue(valName) as byte[];
                return readBack != null && readBack.Length >= 1 && (enabled ? (readBack[0] & 1) == 0 : (readBack[0] & 1) == 1);
            }
            catch
            {
                return false;
            }
        }

        private static BiosOptimizer.Core.Interfaces.ServiceStartupType ToInterfaceStartupType(ServiceStartupType targetType) => targetType switch
        {
            ServiceStartupType.Automatic => BiosOptimizer.Core.Interfaces.ServiceStartupType.Automatic,
            ServiceStartupType.AutomaticDelayedStart => BiosOptimizer.Core.Interfaces.ServiceStartupType.AutomaticDelayedStart,
            ServiceStartupType.Manual => BiosOptimizer.Core.Interfaces.ServiceStartupType.Manual,
            ServiceStartupType.Disabled => BiosOptimizer.Core.Interfaces.ServiceStartupType.Disabled,
            _ => BiosOptimizer.Core.Interfaces.ServiceStartupType.Unknown
        };

        private bool SetServiceStartupType(string serviceName, ServiceStartupType targetType)
        {
            var mapped = ToInterfaceStartupType(targetType);
            if (_serviceManager is WindowsServiceManager winSvcMgr)
                return winSvcMgr.SetStartupTypeDetailed(serviceName, mapped, out _);
            return _serviceManager.SetStartupType(serviceName, mapped);
        }

        /// <summary>
        /// Resolves exclusively owned and shared runtime services required by an application in
        /// topological dependency order (prerequisites before dependents), excluding updaters/maintenance.
        /// </summary>
        public List<DiscoveredServiceInfo> ResolveRequiredServicesInTopologicalOrder(
            string appId,
            string? appExecutablePath,
            string? appInstallDir,
            string? publisher,
            IReadOnlyList<DiscoveredServiceInfo> allServices)
        {
            var byName = new Dictionary<string, DiscoveredServiceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in allServices)
            {
                if (!string.IsNullOrWhiteSpace(s.ServiceName))
                    byName[s.ServiceName] = s;
            }

            string cleanApp = Path.GetFileNameWithoutExtension(appId ?? string.Empty).Trim();
            string normDir = !string.IsNullOrWhiteSpace(appInstallDir)
                ? appInstallDir.TrimEnd('\\')
                : (!string.IsNullOrWhiteSpace(appExecutablePath) ? Path.GetDirectoryName(appExecutablePath)?.TrimEnd('\\') ?? string.Empty : string.Empty);

            bool IsSharedRootDir(string? dir)
            {
                if (string.IsNullOrWhiteSpace(dir)) return true;
                string t = dir.TrimEnd('\\');
                return t.EndsWith(@"\Program Files", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith(@"\Program Files (x86)", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith(@"\Windows", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith(@"\Windows\System32", StringComparison.OrdinalIgnoreCase) ||
                       t.EndsWith(@"\Windows\SysWOW64", StringComparison.OrdinalIgnoreCase);
            }

            bool IsUpdaterOrMaintenanceService(DiscoveredServiceInfo s)
            {
                string combined = $"{s.ServiceName} {s.DisplayName} {s.BinaryPath}";
                return combined.Contains("update", StringComparison.OrdinalIgnoreCase) ||
                       combined.Contains("updater", StringComparison.OrdinalIgnoreCase) ||
                       combined.Contains("telemetry", StringComparison.OrdinalIgnoreCase) ||
                       combined.Contains("crash", StringComparison.OrdinalIgnoreCase);
            }

            bool MatchesAppSuite(DiscoveredServiceInfo s)
            {
                if (ServiceDependencyEngine.IsWindowsUpdateOwnedService(s.ServiceName))
                    return false;
                if (IsUpdaterOrMaintenanceService(s))
                    return false;
                if (_protection.EvaluateService(s.ServiceName, s.DisplayName, s.BinaryPath, s.Description, s.Publisher, s.ServiceType, s.ServiceGroup, s.DependsOnServices, s.DependentServices).IsProtected)
                    return false;

                if (!IsSharedRootDir(normDir) &&
                    !IsSharedRootDir(s.InstallDirectory) &&
                    (s.InstallDirectory.Equals(normDir, StringComparison.OrdinalIgnoreCase) ||
                     s.InstallDirectory.StartsWith(normDir + "\\", StringComparison.OrdinalIgnoreCase) ||
                     normDir.StartsWith(s.InstallDirectory + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                if (cleanApp.Length >= 4 &&
                    (s.ServiceName.Contains(cleanApp, StringComparison.OrdinalIgnoreCase) ||
                     s.DisplayName.Contains(cleanApp, StringComparison.OrdinalIgnoreCase) ||
                     s.ProductName.Contains(cleanApp, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                return false;
            }

            var ordered = new List<DiscoveredServiceInfo>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Visit(DiscoveredServiceInfo svc)
            {
                if (!visited.Add(svc.ServiceName)) return;
                foreach (string depName in svc.DependsOnServices)
                {
                    if (byName.TryGetValue(depName, out var depSvc))
                    {
                        Visit(depSvc);
                    }
                }
                ordered.Add(svc);
            }

            foreach (var svc in allServices)
            {
                if (MatchesAppSuite(svc))
                {
                    Visit(svc);
                }
            }

            return ordered;
        }

        /// <summary>
        /// Activates stopped non-Disabled required services for a user-launched application in dependency order
        /// and registers active consumer leases without altering shared service startup types.
        /// </summary>
        public async Task<(int ActivatedCount, List<string> ActivatedServices, List<string> Messages)> ActivateRequiredServicesForLaunchAsync(
            string consumerKey,
            string appId,
            string? appExecutablePath,
            string? appInstallDir,
            string? publisher,
            AdaptiveProcessManagerConfig config,
            bool ignoreSettingsCheck = false)
        {
            var activated = new List<string>();
            var msgs = new List<string>();

            if (!ignoreSettingsCheck && (!config.AutoActivationEnabled || !IsProcessKillerEnabledInSettings(config)))
                return (0, activated, msgs);

            await _executionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var snapshot = SnapshotOverrideForTests != null
                    ? SnapshotOverrideForTests()
                    : _discovery.GetOrCaptureSnapshot(forceRefresh: false);

                if (BackgroundClassificationEngine.TryGetCreativeHost(appId, out _, out _) && IsProcessKillerEnabledInSettings(config))
                {
                    // The launched host may be newer than the cached snapshot
                    var launched = new DiscoveredProcessInfo
                    {
                        Identity = new ProcessStableIdentity(0, DateTime.UtcNow, appId, appExecutablePath ?? string.Empty, 1, 0, string.Empty)
                    };
                    msgs.AddRange(RestoreDependenciesForActiveHosts(snapshot.Services, snapshot.Processes.Append(launched).ToList()));
                }

                var required = ResolveRequiredServicesInTopologicalOrder(appId, appExecutablePath, appInstallDir, publisher, snapshot.Services);
                foreach (var svc in required)
                {
                    // Record consumer lease for both exclusive and shared dependencies
                    lock (_leaseLock)
                    {
                        if (!_activeServiceConsumers.TryGetValue(svc.ServiceName, out var owners))
                        {
                            owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            _activeServiceConsumers[svc.ServiceName] = owners;
                        }
                        owners.Add(consumerKey);
                    }

                    var liveRunning = svc.RunningState;
                    var liveStartup = svc.StartupType;
                    if (LiveScmQueryOverrideForTests != null)
                    {
                        var lq = LiveScmQueryOverrideForTests(svc.ServiceName);
                        if (!lq.Found) continue;
                        liveRunning = lq.RunningState;
                        liveStartup = lq.StartType == 4 ? ServiceStartupType.Disabled : (lq.StartType == 2 ? (lq.DelayedAutoStart ? ServiceStartupType.AutomaticDelayedStart : ServiceStartupType.Automatic) : ServiceStartupType.Manual);
                    }
                    else
                    {
                        liveRunning = _serviceManager.GetRunningState(svc.ServiceName) switch
                        {
                            BiosOptimizer.Core.Interfaces.ServiceRunningState.Running => ServiceRunningState.Running,
                            BiosOptimizer.Core.Interfaces.ServiceRunningState.Stopped => ServiceRunningState.Stopped,
                            _ => svc.RunningState
                        };
                        liveStartup = _serviceManager.GetStartupType(svc.ServiceName) switch
                        {
                            BiosOptimizer.Core.Interfaces.ServiceStartupType.Disabled => ServiceStartupType.Disabled,
                            BiosOptimizer.Core.Interfaces.ServiceStartupType.Automatic => ServiceStartupType.Automatic,
                            BiosOptimizer.Core.Interfaces.ServiceStartupType.AutomaticDelayedStart => ServiceStartupType.AutomaticDelayedStart,
                            BiosOptimizer.Core.Interfaces.ServiceStartupType.Manual => ServiceStartupType.Manual,
                            _ => svc.StartupType
                        };
                    }

                    if (liveStartup == ServiceStartupType.Disabled)
                    {
                        msgs.Add($"Skipped service '{svc.ServiceName}' during on-demand activation of '{appId}' (Disabled by admin/user policy).");
                        continue;
                    }

                    if (liveRunning == ServiceRunningState.Running)
                    {
                        msgs.Add($"Shared/required service '{svc.ServiceName}' already running; registered consumer lease for '{appId}'.");
                        continue;
                    }

                    string targetKey = GlobalOptimizationRegistry.NormalizeTarget("Service", svc.ServiceName);
                    using var lease = TargetExecutionCoordinator.Instance.TryAcquire(targetKey, TimeSpan.FromSeconds(5));
                    bool started = _serviceManager.Start(svc.ServiceName);
                    if (started)
                    {
                        lock (_leaseLock)
                        {
                            _onDemandActivatedServices.Add(svc.ServiceName);
                        }
                        activated.Add(svc.ServiceName);
                        ProcessLifecycleMonitor.Instance.NotifyOnDemandActivationTriggered();
                        msgs.Add($"On-demand activated service '{svc.ServiceName}' (Startup={liveStartup} preserved) for '{appId}'.");
                        _audit.LogEvent(new LifecycleAuditEvent
                        {
                            TargetType = "Service",
                            TargetName = svc.ServiceName,
                            Action = "OnDemandActivateService",
                            Classification = UniversalLifecycleClassification.ActiveSessionDependency,
                            Reason = $"Activated required service '{svc.ServiceName}' for user-launched application '{appId}' (Startup={liveStartup} preserved).",
                            Success = true,
                            OwningAppId = appId
                        });
                    }
                    else
                    {
                        msgs.Add($"Could not start service '{svc.ServiceName}' for '{appId}' (left to Windows/app runtime).");
                    }
                }
            }
            finally
            {
                _executionLock.Release();
            }

            return (activated.Count, activated, msgs);
        }

        /// <summary>
        /// Releases consumer leases when an application exits and safely stops exclusively-owned
        /// unreferenced services while preserving any service still required by another consumer.
        /// </summary>
        public async Task<(int StoppedCount, List<string> StoppedServices, List<string> Messages)> ReleaseConsumerAndCleanupExitedAppAsync(
            string consumerKey,
            string appId,
            string? appInstallDir,
            AdaptiveProcessManagerConfig config,
            bool ignoreSettingsCheck = false)
        {
            var stopped = new List<string>();
            var msgs = new List<string>();
            var candidateServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (_leaseLock)
            {
                foreach (var kv in _activeServiceConsumers.ToList())
                {
                    if (kv.Value.Remove(consumerKey) && kv.Value.Count == 0)
                    {
                        candidateServices.Add(kv.Key);
                        _activeServiceConsumers.Remove(kv.Key);
                    }
                }
            }

            if (!config.AutoCleanupEnabled || (!ignoreSettingsCheck && !IsProcessKillerEnabledInSettings(config)))
                return (0, stopped, msgs);

            await _executionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _protection.EnsureLiveAudioHardwareInventory();
                _sessionDetector.EnsureSnapshot(forceRefresh: true);
                var activeSessions = _sessionDetector.GetActiveSessionsSnapshot();
                var snapshot = SnapshotOverrideForTests != null
                    ? SnapshotOverrideForTests()
                    : _discovery.CaptureLiveSnapshot();

                // Stop dependents before prerequisites (reverse topological order)
                var orderedCleanup = snapshot.Services
                    .OrderByDescending(s => s.DependsOnServices.Count)
                    .ThenBy(s => s.DependentServices.Count)
                    .ToList();
                var stoppedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var rawSvc in orderedCleanup)
                {
                    if (rawSvc.RunningState != ServiceRunningState.Running)
                        continue;

                    var svc = rawSvc;
                    if (stoppedSet.Count > 0 && svc.RunningDependentServices.Any(d => stoppedSet.Contains(d)))
                    {
                        svc = new DiscoveredServiceInfo
                        {
                            ServiceName = rawSvc.ServiceName,
                            DisplayName = rawSvc.DisplayName,
                            Description = rawSvc.Description,
                            BinaryPath = rawSvc.BinaryPath,
                            Publisher = rawSvc.Publisher,
                            IsSignatureValid = rawSvc.IsSignatureValid,
                            SignerSubject = rawSvc.SignerSubject,
                            ProductName = rawSvc.ProductName,
                            InstallDirectory = rawSvc.InstallDirectory,
                            ServiceAccount = rawSvc.ServiceAccount,
                            ServiceGroup = rawSvc.ServiceGroup,
                            ServiceType = rawSvc.ServiceType,
                            ControlsAccepted = rawSvc.ControlsAccepted,
                            RawStartType = rawSvc.RawStartType,
                            HostingProcessId = rawSvc.HostingProcessId,
                            HostingProcessName = rawSvc.HostingProcessName,
                            RunningState = rawSvc.RunningState,
                            StartupType = rawSvc.StartupType,
                            IsTriggerStart = rawSvc.IsTriggerStart,
                            DependsOnServices = rawSvc.DependsOnServices,
                            DependentServices = rawSvc.DependentServices,
                            RunningDependentServices = rawSvc.RunningDependentServices.Where(d => !stoppedSet.Contains(d)).ToList()
                        };
                    }

                    bool wasLeased = candidateServices.Contains(svc.ServiceName);
                    bool sameSuite = !string.IsNullOrWhiteSpace(appInstallDir) &&
                                     !string.IsNullOrWhiteSpace(svc.InstallDirectory) &&
                                     svc.InstallDirectory.Equals(appInstallDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

                    if (!wasLeased && !sameSuite)
                        continue;

                    bool stillHasLease;
                    bool wasActivatedOnDemand;
                    lock (_leaseLock)
                    {
                        stillHasLease = _activeServiceConsumers.TryGetValue(svc.ServiceName, out var rem) && rem.Count > 0;
                        wasActivatedOnDemand = _onDemandActivatedServices.Contains(svc.ServiceName);
                    }
                    if (stillHasLease)
                    {
                        msgs.Add($"Preserved shared service '{svc.ServiceName}': still leased by another active application.");
                        continue;
                    }

                    var cls = _classifier.ClassifyService(svc, snapshot, config, activeSessions);
                    bool eligibleOnDemandStop =
                        wasActivatedOnDemand &&
                        cls.LifecycleClass == CandidateLifecycleClass.Ineligible &&
                        cls.AiServiceState == ServiceAiLifecycleState.KEEP_ENABLED;

                    if (cls.LifecycleClass != CandidateLifecycleClass.UnwantedBackground && !eligibleOnDemandStop)
                    {
                        msgs.Add($"Preserved '{svc.ServiceName}' after '{appId}' exit: {cls.Reason}");
                        continue;
                    }

                    ServiceExecOutcome stopOutcome;
                    if (eligibleOnDemandStop)
                    {
                        var onDemandCls = new ServiceClassificationResult(
                            svc,
                            CandidateLifecycleClass.UnwantedBackground,
                            UniversalLifecycleClassification.ActiveSessionDependency,
                            cls.OwningApplication,
                            $"On-demand activated service '{svc.ServiceName}' no longer needed after '{appId}' exit.",
                            IsEligibleToManage: true,
                            CanonicalCategory: CanonicalLifecycleCategory.THIRD_PARTY_SERVICE,
                            AiServiceState: ServiceAiLifecycleState.SAFE_TO_STOP_ONLY,
                            TargetStartupType: svc.StartupType,
                            SafeToStopRuntime: true,
                            SafeToModifyStartup: false);
                        stopOutcome = await StopAndOptimizeServiceInternalAsync(
                            onDemandCls,
                            allowStartupModify: false,
                            $"AI-PK-EXIT-{DateTime.UtcNow:yyyyMMddHHmmss}").ConfigureAwait(false);
                    }
                    else
                    {
                        var (oOk, _, oMsg) = await StopAndOptionallySetManualServiceInternalAsync(
                            svc,
                            allowStartupModify: false,
                            $"App exit cleanup ({appId})").ConfigureAwait(false);
                        stopOutcome = new ServiceExecOutcome { Success = oOk, Message = oMsg };
                    }

                    msgs.Add(stopOutcome.Message);
                    if (stopOutcome.Success)
                    {
                        stopped.Add(svc.ServiceName);
                        stoppedSet.Add(svc.ServiceName);
                        lock (_leaseLock)
                        {
                            _onDemandActivatedServices.Remove(svc.ServiceName);
                        }
                    }
                }
            }
            finally
            {
                _executionLock.Release();
            }

            return (stopped.Count, stopped, msgs);
        }

        public bool HasActiveServiceConsumers(string serviceName)
        {
            lock (_leaseLock)
            {
                return _activeServiceConsumers.TryGetValue(serviceName, out var owners) && owners.Count > 0;
            }
        }

        private static PipelineExecutionSummary BuildSummary(
            bool enabled,
            AutonomousOperationMode mode,
            List<ProcessClassificationResult> procResults,
            List<ServiceClassificationResult> svcResults,
            List<StartupClassificationResult> startupResults,
            int protectedCount,
            int activeCount,
            int unknownCount,
            int ineligibleCount,
            int unwantedCount,
            int terminatedProcs,
            int stoppedServices,
            int startupModified,
            List<string> messages,
            StartupLedgerReconcileSummary? ledgerSummary = null,
            int svcStartupDisabled = 0,
            int svcAlreadyOptimized = 0,
            int svcConditionalSkipped = 0,
            int svcProtectedSkipped = 0,
            int svcUnknownSkipped = 0,
            int svcBlocked = 0,
            int svcFailed = 0,
            long serviceDiscoveryMs = 0,
            long serviceEligibilityMs = 0,
            long serviceRuntimeCleanupMs = 0,
            long serviceStartupOptMs = 0,
            long serviceVerificationMs = 0,
            long totalPipelineDurationMs = 0,
            string batchId = "",
            List<ServiceActionExecutionDetail>? serviceActionDetails = null)
        {
            var s = new PipelineExecutionSummary
            {
                EngineEnabled = enabled,
                EffectiveMode = mode,
                EvaluatedProcessesCount = procResults.Count,
                EvaluatedServicesCount = svcResults.Count,
                EvaluatedStartupCount = startupResults.Count,
                ProtectedCount = protectedCount,
                ActiveCount = activeCount,
                UnknownProtectedCount = unknownCount,
                IneligibleCount = ineligibleCount,
                UnwantedBackgroundCount = unwantedCount,
                TerminatedProcessesCount = terminatedProcs,
                StoppedServicesCount = stoppedServices,
                StartupModifiedCount = startupModified,
                ServicesStartupDisabledCount = svcStartupDisabled,
                ServicesAlreadyOptimizedCount = svcAlreadyOptimized,
                ServicesConditionalSkippedCount = svcConditionalSkipped,
                ServicesProtectedSkippedCount = svcProtectedSkipped,
                ServicesUnknownSkippedCount = svcUnknownSkipped,
                ServicesBlockedCount = svcBlocked,
                ServicesFailedCount = svcFailed,
                ServiceDiscoveryMs = serviceDiscoveryMs,
                ServiceEligibilityMs = serviceEligibilityMs,
                ServiceRuntimeCleanupMs = serviceRuntimeCleanupMs,
                ServiceStartupOptimizationMs = serviceStartupOptMs,
                ServiceVerificationMs = serviceVerificationMs,
                TotalPipelineDurationMs = totalPipelineDurationMs,
                BatchId = batchId ?? string.Empty,
                StartupLedgerSummary = ledgerSummary
            };
            s.ProcessResults.AddRange(procResults);
            s.ServiceResults.AddRange(svcResults);
            if (serviceActionDetails != null)
                s.ServiceActionDetails.AddRange(serviceActionDetails);
            s.StartupResults.AddRange(startupResults);
            s.Messages.AddRange(messages);
            return s;
        }
    }
}
