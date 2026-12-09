#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Config;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public sealed class SessionTrackerView
    {
        private readonly ApplicationSessionDetector _detector;
        private readonly Func<int> _gracePeriodProvider;

        public SessionTrackerView(ApplicationSessionDetector detector, Func<int>? gracePeriodProvider = null)
        {
            _detector = detector;
            _gracePeriodProvider = gracePeriodProvider ?? (() => 10);
        }

        public List<ApplicationSessionRecord> ActiveSessions =>
            _detector.GetLifecycleSessionRecords(_gracePeriodProvider());
    }

    /// <summary>
    /// Authoritative Background Process & Service Management Engine coordinator.
    /// Replaced all legacy fragmented/duplicate engines with ONE unified pipeline:
    /// Discovery -> Identity -> Hardware/Audio Protection -> App Lifecycle -> Service Dependency ->
    /// Eligibility -> SafetyKernel (R01-R28, S01-S07) -> User Policy -> Execution -> Verification -> Audit & Rollback.
    /// </summary>
    public sealed class AdaptiveProcessManager : IDisposable
    {
        private static readonly Lazy<AdaptiveProcessManager> _instance = new(() => new AdaptiveProcessManager());
        public static AdaptiveProcessManager Instance => _instance.Value;

        private readonly UnifiedDiscoveryAndIdentityEngine _discovery;
        private readonly BackgroundClassificationEngine _classifier;
        private readonly UnifiedLifecycleExecutor _executor;
        private readonly AudioAndHardwareProtectionEngine _protection;
        private readonly ApplicationSessionDetector _sessionDetector;
        private readonly StateJournal _journal;
        private readonly LifecycleAuditLogger _auditLogger;
        private readonly StartupGovernanceLedger _ledger;
        private readonly ConcurrentDictionary<string, bool> _activeFeatures = new(StringComparer.OrdinalIgnoreCase);

        private readonly string _configFilePath;
        private readonly object _configLock = new();
        private AdaptiveProcessManagerConfig _config;
        private readonly ConcurrentQueue<ActivityLogEntry> _recentActivity = new();

        private DateTime? _lastHeartbeatUtc;
        private string _lastRecoveryStatus = "Verified Clean (Unified Engine)";
        private string? _lastError;
        private string _currentOperation = "Idle / Monitoring";
        private string _hostMode = "Background Service";
        private bool _eventWatcherActive;
        private string _watcherStatus = "Standing by";
        private volatile bool _workerAlive;
        private volatile bool _workerStarting;
        private volatile bool _initialDiscoveryCompleted;
        private volatile bool _startupFailed;
        private volatile bool _manualSessionOverride;
        private DateTime? _lastStartupInitUtc;
        private string? _lastStartupTrigger;

        private readonly object _statusCacheLock = new();
        private readonly System.Threading.SemaphoreSlim _scanGate = new(1, 1);
        private readonly System.Threading.SemaphoreSlim _scheduleSignal = new(0, int.MaxValue);
        private AdaptiveProcessManagerStatus? _cachedStatus;
        private DateTime _cachedStatusUtc = DateTime.MinValue;
        private DateTime? _nextScanUtc;
        private PipelineExecutionSummary? _lastExecutionSummary;
        private static readonly TimeSpan StatusCacheTtl = TimeSpan.FromMilliseconds(2500);

        public event Action? StatusChanged;

        public AdaptiveProcessManager(
            UnifiedDiscoveryAndIdentityEngine? discovery = null,
            BackgroundClassificationEngine? classifier = null,
            UnifiedLifecycleExecutor? executor = null,
            AudioAndHardwareProtectionEngine? protection = null,
            ApplicationSessionDetector? sessionDetector = null,
            StateJournal? journal = null,
            LifecycleAuditLogger? auditLogger = null,
            StartupGovernanceLedger? ledger = null)
        {
            _protection = protection ?? AudioAndHardwareProtectionEngine.Instance;
            _sessionDetector = sessionDetector ?? ApplicationSessionDetector.Instance;
            _journal = journal ?? StateJournal.Instance;
            _auditLogger = auditLogger ?? LifecycleAuditLogger.Instance;
            _ledger = ledger ?? StartupGovernanceLedger.Instance;
            _discovery = discovery ?? UnifiedDiscoveryAndIdentityEngine.Instance;
            _classifier = classifier ?? new BackgroundClassificationEngine(
                _protection,
                _sessionDetector,
                new BiosOptimizer.Core.V4.Persistent.ServiceDependencyEngine(_discovery));
            _executor = executor ?? new UnifiedLifecycleExecutor(_discovery, _classifier, _protection, _sessionDetector, SafetyKernelAdapter.Instance, _journal, _auditLogger, _ledger);

            SessionTracker = new SessionTrackerView(_sessionDetector, () => GracePeriodSeconds);

            string dir = AppEnvironment.ResolveWritableDataDirectory("AdaptiveProcessManager");
            Directory.CreateDirectory(dir);
            _configFilePath = Path.Combine(dir, "adaptive_process_config.json");
            _config = LoadConfig();
            SyncEnableStateWithUnifiedSettings();
        }

        public PipelineExecutionSummary? LastExecutionSummary => _lastExecutionSummary;

        public SessionTrackerView SessionTracker { get; }
        public LifecycleAuditLogger AuditLogger => _auditLogger;

        public bool IsEnabled { get { lock (_configLock) return _config.IsEnabled; } }
        public bool AutoActivationEnabled { get { lock (_configLock) return _config.AutoActivationEnabled; } }
        public bool AutoCleanupEnabled { get { lock (_configLock) return _config.AutoCleanupEnabled; } }
        public bool StrictAllowlistOnlyMode { get { lock (_configLock) return _config.StrictAllowlistOnlyMode; } }
        public bool ConditionAwareLifecycleEnabled { get { lock (_configLock) return _config.ConditionAwareLifecycleEnabled; } }
        public bool KeepHardwareProfilesActive { get { lock (_configLock) return _config.KeepHardwareProfilesActive; } }
        public int GracePeriodSeconds { get { lock (_configLock) return _config.GracePeriodSeconds; } }
        public bool AutoScanEnabled { get { lock (_configLock) return _config.AutoScanEnabled; } }
        public int ScanIntervalMinutes { get { lock (_configLock) return Math.Clamp(_config.ScanIntervalMinutes, 1, 1440); } }
        public DateTime? LastScanUtc { get { lock (_configLock) return _config.LastScanUtc; } }
        public DateTime? NextScanUtc { get { lock (_configLock) return _nextScanUtc; } }

        public void SignalScheduleChanged()
        {
            try { _scheduleSignal.Release(); } catch { }
        }

        public async Task<bool> WaitForScheduleChangeAsync(TimeSpan timeout, System.Threading.CancellationToken ct)
        {
            while (_scheduleSignal.CurrentCount > 0)
            {
                if (!_scheduleSignal.Wait(0)) break;
            }
            return await _scheduleSignal.WaitAsync(timeout, ct).ConfigureAwait(false);
        }

        public void RecordHeartbeat(string hostMode = "Background Service")
        {
            _lastHeartbeatUtc = DateTime.UtcNow;
            _hostMode = hostMode;
        }

        public void SetCurrentOperation(string operation) => _currentOperation = operation;
        public void SetLastError(string? error) => _lastError = error;
        public void SetRecoveryStatus(string status) => _lastRecoveryStatus = status;

        public void UpdateWatcherState(bool active, string watcherStatus, DateTime? nextDueUtc, string nextStatus)
        {
            _eventWatcherActive = active;
            _watcherStatus = watcherStatus;
            _ledger.UpdateScheduleStatus(nextDueUtc, nextStatus);
        }

        public bool IsWorkerAlive => _workerAlive;
        public bool IsWorkerStarting => _workerStarting;
        public bool HasStartupFailed => _startupFailed;
        public bool HasManualSessionOverride => _manualSessionOverride;

        public void SetManualSessionOverride(bool active)
        {
            _manualSessionOverride = active;
        }

        public void MarkWorkerStarting(string trigger)
        {
            _workerStarting = true;
            _workerAlive = false;
            _startupFailed = false;
            _initialDiscoveryCompleted = false;
            _lastError = null;
            _lastStartupTrigger = trigger;
            _currentOperation = $"Starting AI Process Killer ({trigger})...";
            NotifyChanged();
        }

        public void MarkWorkerRunning(string trigger)
        {
            _workerStarting = false;
            _workerAlive = true;
            _startupFailed = false;
            _initialDiscoveryCompleted = true;
            _lastError = null;
            _lastStartupInitUtc = DateTime.UtcNow;
            _lastStartupTrigger = trigger;
            NotifyChanged();
        }

        public void MarkWorkerStopped(string reason)
        {
            // The standing-by worker repeats this every heartbeat. Listeners rebuild the full status,
            // so only announce an actual change.
            bool changed = _workerStarting || _workerAlive || _initialDiscoveryCompleted || _startupFailed ||
                           _currentOperation != reason;
            _workerStarting = false;
            _workerAlive = false;
            _initialDiscoveryCompleted = false;
            _startupFailed = false;
            _currentOperation = reason;
            if (changed) NotifyChanged();
        }

        public void MarkWorkerStartupFailed(string error)
        {
            _workerStarting = false;
            _workerAlive = false;
            _initialDiscoveryCompleted = false;
            _startupFailed = true;
            _lastError = error;
            _currentOperation = $"Startup failed: {error}";
            NotifyChanged();
        }

        public static bool IsStartupEligible(UnifiedAppSettings settings) =>
            settings.AiOptimizationEnabled &&
            settings.AiFeatures.ProcessKiller &&
            settings.Policies.ProcessKillerAutoStart;

        public void Start()
        {
            SyncEnableStateWithUnifiedSettings();
            if (!IsEnabled)
            {
                _currentOperation = "Standing by (Disabled)";
                NotifyChanged();
                return;
            }
            _currentOperation = "Monitoring / Event-Driven Ready";
            NotifyChanged();
        }

        public void Stop()
        {
            _currentOperation = "Stopped";
            NotifyChanged();
        }

        public void SetEnabled(bool enabled)
        {
            bool masterEnabled = true;
            try
            {
                var settings = UnifiedSettingsStore.LoadSafe();
                masterEnabled = settings.AiOptimizationEnabled;
                if (settings.AiProcessKillerEnabled != enabled ||
                    settings.Policies.ProcessKiller != enabled ||
                    settings.AiFeatures.ProcessKiller != enabled)
                {
                    settings.AiProcessKillerEnabled = enabled;
                    settings.Policies.ProcessKiller = enabled;
                    settings.AiFeatures.ProcessKiller = enabled;
                    UnifiedSettingsStore.Save(settings);
                }
            }
            catch { }

            bool effective = enabled && masterEnabled;
            DateTime? nextDue;
            DateTime now = DateTime.UtcNow;
            int mins;
            lock (_configLock)
            {
                _config.IsEnabled = effective;
                if (enabled)
                {
                    if (_config.AutonomousMode == AutonomousOperationMode.OBSERVE)
                        _config.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;
                    _config.AutoCleanupEnabled = true;
                    _config.AutoScanEnabled = true;
                    _config.ModifyPermanentStartupConfig = true;
                }
                mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                nextDue = effective && _config.AutoScanEnabled
                    ? ((_config.LastScanUtc.HasValue && _config.LastScanUtc.Value.AddMinutes(mins) > now)
                        ? _config.LastScanUtc.Value.AddMinutes(mins)
                        : now.AddMinutes(mins))
                    : null;
                _nextScanUtc = nextDue;
                SaveConfig();
            }

            if (!effective)
            {
                _currentOperation = !masterEnabled && enabled
                    ? "Standing by (AI Master Off)"
                    : "Standing by (Disabled)";
            }
            else
            {
                _currentOperation = "Monitoring / Active";
            }

            _manualSessionOverride = effective;
            UpdateWatcherState(
                effective && _eventWatcherActive,
                effective ? _watcherStatus : $"Event Watcher: {_currentOperation}",
                nextDue,
                effective ? $"Scheduled every {mins}m" : _currentOperation);
            SignalScheduleChanged();

            RecordActivity("System", "AI Process Killer", enabled ? "Enable" : "Disable", "OK",
                !masterEnabled && enabled
                    ? "AI Process Killer preference enabled; waiting for Master AI Optimization."
                    : (effective ? "AI Process Killer enabled." : "AI Process Killer disabled; automatic execution halted."),
                true);
            NotifyChanged();
        }

        /// <summary>
        /// Suspends or resumes runtime enforcement according to the AI Optimization master switch
        /// without overwriting the user's saved AI Process Killer sub-feature preference.
        /// </summary>
        public void SetRuntimePausedByMaster(bool paused)
        {
            bool effective = !paused;
            try
            {
                var u = UnifiedSettingsStore.LoadSafe();
                effective = !paused && u.AiOptimizationEnabled && u.AiFeatures.ProcessKiller;
            }
            catch { }

            DateTime? nextDue;
            DateTime now = DateTime.UtcNow;
            int mins;
            bool configChanged;
            lock (_configLock)
            {
                mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                nextDue = effective && _config.AutoScanEnabled
                    ? ((_config.LastScanUtc.HasValue && _config.LastScanUtc.Value.AddMinutes(mins) > now)
                        ? _config.LastScanUtc.Value.AddMinutes(mins)
                        : now.AddMinutes(mins))
                    : null;

                bool needsNextDueUpdate = effective && _config.AutoScanEnabled && !_nextScanUtc.HasValue;
                bool needsClearNextDue = !effective && _nextScanUtc.HasValue;
                bool needsRuntimeReset = !effective && (_workerAlive || _workerStarting || _initialDiscoveryCompleted);
                if (_config.IsEnabled == effective &&
                    _manualSessionOverride == effective &&
                    !needsNextDueUpdate &&
                    !needsClearNextDue &&
                    !needsRuntimeReset)
                {
                    return;
                }

                configChanged = _config.IsEnabled != effective ||
                                (effective && _config.AutonomousMode == AutonomousOperationMode.OBSERVE);
                _config.IsEnabled = effective;
                if (effective && _config.AutonomousMode == AutonomousOperationMode.OBSERVE)
                    _config.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;
                _nextScanUtc = effective
                    ? (_nextScanUtc ?? nextDue)
                    : null;
                nextDue = _nextScanUtc;
                if (configChanged)
                    SaveConfig();
            }

            if (!effective)
            {
                _manualSessionOverride = false;
                Stop();
                _workerStarting = false;
                _workerAlive = false;
                _initialDiscoveryCompleted = false;
                _currentOperation = paused ? "Standing by (AI Master Off)" : "Standing by (Disabled)";
                UpdateWatcherState(false, $"Event Watcher: {_currentOperation}", null, _currentOperation);
            }
            else
            {
                _manualSessionOverride = true;
                _currentOperation = "Monitoring / Active";
                UpdateWatcherState(
                    _eventWatcherActive,
                    _watcherStatus,
                    nextDue,
                    _config.AutoScanEnabled ? $"Scheduled every {mins}m" : "Event-driven monitor active");
                Start();
            }

            SignalScheduleChanged();
            NotifyChanged();
        }

        public void SetAutonomousMode(AutonomousOperationMode mode)
        {
            lock (_configLock) { _config.AutonomousMode = mode; SaveConfig(); }
            NotifyChanged();
        }

        public void SetAutoActivation(bool enabled)
        {
            lock (_configLock) { _config.AutoActivationEnabled = enabled; SaveConfig(); }
            NotifyChanged();
        }

        public void SetAutoCleanup(bool enabled)
        {
            lock (_configLock)
            {
                _config.AutoCleanupEnabled = enabled;
                // Section 3 policy: never permanently disable startup entries during normal background cleanup
                _config.ModifyPermanentStartupConfig = false;
                SaveConfig();
            }
            NotifyChanged();
        }

        public void SetStrictAllowlistMode(bool enabled)
        {
            lock (_configLock) { _config.StrictAllowlistOnlyMode = enabled; SaveConfig(); }
            NotifyChanged();
        }

        public void SetConditionAwareLifecycle(bool enabled)
        {
            lock (_configLock) { _config.ConditionAwareLifecycleEnabled = enabled; SaveConfig(); }
            NotifyChanged();
        }

        public void SetKeepHardwareProfilesActive(bool enabled)
        {
            lock (_configLock) { _config.KeepHardwareProfilesActive = enabled; SaveConfig(); }
            NotifyChanged();
        }

        public void SetGracePeriodSeconds(int seconds)
        {
            lock (_configLock) { _config.GracePeriodSeconds = Math.Clamp(seconds, 0, 300); SaveConfig(); }
            NotifyChanged();
        }

        public void SetAutoScanEnabled(bool enabled)
        {
            DateTime? nextDue;
            int mins;
            lock (_configLock)
            {
                _config.AutoScanEnabled = enabled;
                mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                DateTime now = DateTime.UtcNow;
                DateTime candidateDue = (_config.LastScanUtc ?? now).AddMinutes(mins);
                nextDue = enabled ? (candidateDue > now ? candidateDue : now.AddMinutes(mins)) : null;
                _nextScanUtc = nextDue;
                SaveConfig();
            }
            UpdateWatcherState(
                _eventWatcherActive,
                _watcherStatus,
                nextDue,
                enabled ? $"Scheduled every {mins}m" : "Manual scan only");
            RecordActivity("Scheduler", "AI Process Killer", "AutoScan", enabled ? "Enabled" : "Disabled",
                enabled ? $"Automatic background scans enabled (every {mins} min)." : "Automatic background scans paused; manual Scan remains active.", true);
            SignalScheduleChanged();
            NotifyChanged();
        }

        public void SetScanIntervalMinutes(int minutes)
        {
            if (minutes < 1 || minutes > 1440)
                throw new ArgumentOutOfRangeException(nameof(minutes), "Scan interval must be between 1 and 1440 minutes (24 hours).");

            DateTime? nextDue;
            bool isEnabledNow;
            try
            {
                var u = UnifiedSettingsStore.LoadSafe();
                if (u.AiOptimizationEnabled && u.AiFeatures.ProcessKiller)
                {
                    _manualSessionOverride = true;
                    lock (_configLock) { _config.IsEnabled = true; }
                }
                else
                {
                    _manualSessionOverride = false;
                    lock (_configLock) { _config.IsEnabled = false; }
                }
            }
            catch { }

            lock (_configLock)
            {
                _config.ScanIntervalMinutes = minutes;
                isEnabledNow = _config.IsEnabled;
                if (isEnabledNow)
                    _config.AutoScanEnabled = true;
                DateTime now = DateTime.UtcNow;
                nextDue = isEnabledNow && _config.AutoScanEnabled ? now.AddMinutes(minutes) : null;
                _nextScanUtc = nextDue;
                SaveConfig();
            }
            UpdateWatcherState(
                isEnabledNow && _eventWatcherActive,
                _watcherStatus,
                nextDue,
                isEnabledNow ? $"Scheduled every {minutes}m" : "Standing by (Main toggle OFF)");
            RecordActivity("Scheduler", "AI Process Killer", "SetInterval", "Verified",
                $"Scan interval set to {minutes} minute(s).", true);
            SignalScheduleChanged();
            NotifyChanged();
        }

        public bool TryGetNextScheduledScanDue(DateTime nowUtc, out TimeSpan waitUntilNext, out DateTime? nextDueUtc)
        {
            lock (_configLock)
            {
                if (!_config.IsEnabled || !_config.AutoScanEnabled)
                {
                    _nextScanUtc = null;
                    nextDueUtc = null;
                    waitUntilNext = TimeSpan.FromSeconds(30);
                    return false;
                }

                int mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                DateTime? anchorDue = _nextScanUtc ?? _config.LastScanUtc?.AddMinutes(mins);
                if (!anchorDue.HasValue)
                {
                    _nextScanUtc = nowUtc;
                    nextDueUtc = nowUtc;
                    waitUntilNext = TimeSpan.Zero;
                    return true;
                }

                DateTime due = anchorDue.Value;
                _nextScanUtc = due;
                nextDueUtc = due;
                if (nowUtc >= due)
                {
                    waitUntilNext = TimeSpan.Zero;
                    return true;
                }

                TimeSpan diff = due - nowUtc;
                waitUntilNext = diff < TimeSpan.FromSeconds(30) ? diff : TimeSpan.FromSeconds(30);
                return false;
            }
        }

        public void SetFeatureActive(string featureName, bool active)
        {
            if (!string.IsNullOrWhiteSpace(featureName))
                _activeFeatures[featureName] = active;
        }

        public void SetApplicationExcluded(string appId, bool excluded)
        {
            if (string.IsNullOrWhiteSpace(appId)) return;
            lock (_configLock)
            {
                _config.ExcludedAppIds.RemoveAll(x => x.Equals(appId, StringComparison.OrdinalIgnoreCase));
                if (excluded) _config.ExcludedAppIds.Add(appId);
                SaveConfig();
            }
            NotifyChanged();
        }

        public async Task<(int DeactivatedServices, int TerminatedProcesses, int RetainedHardware, List<string> Messages)> EnforceUniversalThirdPartyLifecycleAsync()
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            // Force PROTECTED_AUTONOMOUS and enable reversible third-party startup governance
            // when the user explicitly enforces universal third-party lifecycle.
            if (UnifiedLifecycleExecutor.IsProcessKillerEnabledInSettings(cfgSnapshot))
            {
                if (cfgSnapshot.AutonomousMode == AutonomousOperationMode.OBSERVE)
                    cfgSnapshot.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;
                cfgSnapshot.AutoCleanupEnabled = true;
                cfgSnapshot.ModifyPermanentStartupConfig = true;
            }

            var summary = await _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: false).ConfigureAwait(false);
            _lastExecutionSummary = summary;
            foreach (var msg in summary.Messages)
            {
                RecordActivity("UnifiedEngine", "Lifecycle", "Enforce", "Executed", msg, true);
            }
            NotifyChanged();
            return (summary.StoppedServicesCount + summary.ServicesStartupDisabledCount, summary.TerminatedProcessesCount, summary.ProtectedCount, summary.Messages);
        }

        public async Task<(bool Success, string OperationId, string TargetId, string CanonicalCategory, string FinalState, string ErrorCode, string ReadBackResult, bool RequiresAdmin, bool RollbackAvailable, string Message)> GovernStartupTargetAsync(
            string targetId,
            bool disable,
            string reason = "Third-party startup governance")
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }
            var outcome = await _executor.SetStartupGovernanceAsync(targetId, disable, cfgSnapshot, reason).ConfigureAwait(false);
            RecordActivity(
                "StartupGovernance",
                targetId,
                disable ? "DisableAutoStart" : "RestoreAutoStart",
                outcome.FinalState,
                outcome.Message,
                outcome.Success);
            NotifyChanged();
            return outcome;
        }

        public async Task<(int Deactivated, List<string> Messages)> EnforceDefaultInactivePolicyAsync()
        {
            var (deactivated, terminated, _, msgs) = await EnforceUniversalThirdPartyLifecycleAsync().ConfigureAwait(false);
            return (deactivated + terminated, msgs);
        }

        public async Task<(List<ProcessExecutionVerdict> Verdicts, int TerminatedCount, List<string> Messages)> EnforceAllowlistOnlyExecutionAsync()
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }
            if (UnifiedLifecycleExecutor.IsProcessKillerEnabledInSettings(cfgSnapshot))
            {
                cfgSnapshot.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;
            }

            var summary = await _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: false).ConfigureAwait(false);
            _lastExecutionSummary = summary;
            var verdicts = summary.ProcessResults.Select(ToExecutionVerdict).ToList();
            NotifyChanged();
            return (verdicts, summary.TerminatedProcessesCount, summary.Messages);
        }

        public async Task<PipelineExecutionSummary?> RunScheduledScanAsync(string trigger = "ScheduledInterval", System.Threading.CancellationToken ct = default)
        {
            if (!await _scanGate.WaitAsync(0, ct).ConfigureAwait(false))
                return null; // Skip overlap cleanly

            try
            {
                AdaptiveProcessManagerConfig cfgSnapshot;
                lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

                if (!UnifiedLifecycleExecutor.IsProcessKillerEnabledInSettings(cfgSnapshot))
                    return null;

                // Automatic scheduled scans never modify permanent startup/boot configuration
                cfgSnapshot.ModifyPermanentStartupConfig = false;
                bool dryRun = !cfgSnapshot.AutoCleanupEnabled;
                if (!dryRun && cfgSnapshot.AutonomousMode == AutonomousOperationMode.OBSERVE)
                    cfgSnapshot.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;

                SetCurrentOperation($"Running scheduled scan ({trigger})...");
                var summary = await _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: dryRun).ConfigureAwait(false);
                _lastExecutionSummary = summary;

                DateTime now = DateTime.UtcNow;
                DateTime? nextDue;
                lock (_configLock)
                {
                    _config.LastScanUtc = now;
                    int mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                    nextDue = _config.AutoScanEnabled ? now.AddMinutes(mins) : null;
                    _nextScanUtc = nextDue;
                    cfgSnapshot.LastScanUtc = now;
                    SaveConfig();
                }

                var status = BuildStatusFromSummary(summary, cfgSnapshot);
                lock (_statusCacheLock)
                {
                    _cachedStatus = status;
                    _cachedStatusUtc = now;
                }

                if (summary.TerminatedProcessesCount > 0 || summary.StoppedServicesCount > 0)
                {
                    RecordActivity("Scheduler", trigger, "ScheduledScan", "Executed",
                        $"Scan complete: evaluated {summary.EvaluatedProcessesCount} processes/{summary.EvaluatedServicesCount} services, terminated {summary.TerminatedProcessesCount}, stopped {summary.StoppedServicesCount}.", true);
                }
                NotifyChanged(invalidateCache: false);
                return summary;
            }
            finally
            {
                _scanGate.Release();
            }
        }

        public async Task<AdaptiveProcessManagerStatus> ScanAndRefreshAsync()
        {
            await _scanGate.WaitAsync().ConfigureAwait(false);
            try
            {
                AdaptiveProcessManagerConfig cfgSnapshot;
                lock (_configLock) { cfgSnapshot = CloneConfig(_config); }
                var summary = await _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: true).ConfigureAwait(false);
                DateTime now = DateTime.UtcNow;
                lock (_configLock)
                {
                    _config.LastScanUtc = now;
                    int mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                    _nextScanUtc = _config.AutoScanEnabled ? now.AddMinutes(mins) : null;
                    SaveConfig();
                }
                var status = BuildStatusFromSummary(summary, cfgSnapshot);
                lock (_statusCacheLock)
                {
                    _cachedStatus = status;
                    _cachedStatusUtc = now;
                }
                NotifyChanged(invalidateCache: false);
                return status;
            }
            finally
            {
                _scanGate.Release();
            }
        }

        public async Task<AdaptiveProcessManagerStatus> GetStatusAsync(bool forceRefresh = false)
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            if (!forceRefresh)
            {
                var unifiedNow = UnifiedSettingsStore.LoadSafe();
                bool effectiveNow = unifiedNow.AiOptimizationEnabled &&
                                    unifiedNow.AiFeatures.ProcessKiller &&
                                    (unifiedNow.AiProcessKillerEnabled || unifiedNow.Policies.ProcessKiller) &&
                                    cfgSnapshot.IsEnabled;

                lock (_statusCacheLock)
                {
                    if (_cachedStatus != null &&
                        (DateTime.UtcNow - _cachedStatusUtc) < StatusCacheTtl &&
                        _cachedStatus.StartupPolicyEnabled == unifiedNow.Policies.ProcessKillerAutoStart &&
                        _cachedStatus.MasterAiEnabled == unifiedNow.AiOptimizationEnabled &&
                        _cachedStatus.FeatureEnabled == unifiedNow.AiFeatures.ProcessKiller &&
                        _cachedStatus.IsEnabled == effectiveNow)
                    {
                        return _cachedStatus;
                    }
                }
            }

            var summary = await _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: true).ConfigureAwait(false);
            var status = BuildStatusFromSummary(summary, cfgSnapshot);
            lock (_statusCacheLock)
            {
                _cachedStatus = status;
                _cachedStatusUtc = DateTime.UtcNow;
            }
            return status;
        }

        public AdaptiveProcessManagerStatus GetStatus(bool forceRefresh = false) =>
            GetStatusAsync(forceRefresh).GetAwaiter().GetResult();

        public async Task<(int Total, int Restored, List<string> Messages)> RestoreAllConfigurationsAsync()
        {
            var res = await _executor.RestoreAllTrackedAsync().ConfigureAwait(false);
            foreach (var m in res.Messages)
                RecordActivity("Rollback", "StateJournal", "Restore", "Verified", m, true);
            NotifyChanged();
            return res;
        }

        public async Task<(int Cleaned, List<string> Messages)> CleanupApplicationComponentsAsync(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return (0, new List<string> { "Application ID is required." });

            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }
            if (!UnifiedLifecycleExecutor.IsProcessKillerEnabledInSettings(cfgSnapshot))
                return (0, new List<string> { "AI Process Killer is disabled in settings." });

            var snapshot = _discovery.CaptureLiveSnapshot();
            _sessionDetector.EnsureSnapshot(forceRefresh: true);
            var activeSessions = _sessionDetector.GetActiveSessionsSnapshot();
            int cleaned = 0;
            var msgs = new List<string>();

            foreach (var p in snapshot.Processes)
            {
                var cls = _classifier.ClassifyProcess(p, snapshot, cfgSnapshot, activeSessions);
                if (!DoesMatchApp(p.Identity.ProcessName, cls.OwningApplication, p.InstallDirectory, appId)) continue;
                if (cls.LifecycleClass == CandidateLifecycleClass.UnwantedBackground)
                {
                    var outcome = _executor.TerminateProcessSafely(p.Identity, cfgSnapshot, "ManualAppCleanup", bypassEnabledCheckForExplicitUserAction: false);
                    msgs.Add(outcome.Message);
                    if (outcome.Success) cleaned++;
                }
                else
                {
                    msgs.Add($"Skipped '{p.Identity.ProcessName}': {cls.Reason}");
                }
            }

            foreach (var s in snapshot.Services.Where(x => x.RunningState == ServiceRunningState.Running))
            {
                var cls = _classifier.ClassifyService(s, snapshot, cfgSnapshot, activeSessions);
                if (!DoesMatchApp(s.ServiceName, cls.OwningApplication, s.InstallDirectory, appId)) continue;
                if (cls.LifecycleClass == CandidateLifecycleClass.UnwantedBackground)
                {
                    var (ok, msg) = await _executor.StopServiceSafelyAsync(s.ServiceName, cfgSnapshot, allowStartupModify: cfgSnapshot.AutoCleanupEnabled, bypassEnabledCheck: false, reason: $"App cleanup ({appId})").ConfigureAwait(false);
                    msgs.Add(msg);
                    if (ok) cleaned++;
                }
                else
                {
                    msgs.Add($"Protected/Ineligible service '{s.ServiceName}': {cls.Reason}");
                }
            }

            NotifyChanged();
            return (cleaned, msgs);
        }

        public async Task<(int Activated, List<string> Messages)> ActivateApplicationComponentsAsync(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return (0, new List<string> { "Application ID is required." });

            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            var snapshot = _discovery.GetOrCaptureSnapshot(forceRefresh: false);
            var matchedStartup = snapshot.StartupCandidates.FirstOrDefault(s =>
                s.OwningAppId.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
                s.ValueOrTaskName.Contains(appId, StringComparison.OrdinalIgnoreCase));
            var matchedProc = snapshot.Processes.FirstOrDefault(p =>
                DoesMatchApp(p.Identity.ProcessName, p.ProductName, p.InstallDirectory, appId));

            string? exePath = matchedStartup?.ExecutablePath ?? matchedProc?.Identity.ExecutablePath;
            string? installDir = !string.IsNullOrWhiteSpace(exePath)
                ? UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(exePath)
                : matchedProc?.InstallDirectory;

            var (count, _, msgs) = await _executor.ActivateRequiredServicesForLaunchAsync(
                $"manual-app:{appId}",
                appId,
                exePath,
                installDir,
                matchedStartup?.Publisher ?? matchedProc?.Publisher,
                cfgSnapshot,
                ignoreSettingsCheck: true).ConfigureAwait(false);

            if (count > 0)
            {
                RecordActivity("OnDemandActivation", appId, "Activate", "Activated", $"Activated {count} required service(s) for '{appId}'.", true);
                NotifyChanged();
            }

            return (count, msgs);
        }

        /// <summary>
        /// Event-driven handler invoked when ProcessLifecycleMonitor detects a USER_INITIATED_LAUNCH.
        /// Registers the interactive PID immediately and activates any required Manual/stopped services
        /// without affecting unrelated suppressed apps.
        /// </summary>
        public async Task<(int Activated, List<string> Messages)> HandleUserApplicationLaunchedAsync(TrackedLaunchRecord record)
        {
            if (record == null || record.ProcessId <= 4 || record.Provenance != ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
                return (0, new List<string>());

            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            _sessionDetector.RegisterUserLaunchedPid(record.ProcessId);
            string installDir = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(record.ExecutablePath);

            var (count, _, msgs) = await _executor.ActivateRequiredServicesForLaunchAsync(
                $"pid:{record.ProcessId}:{record.StartTimeUtc.Ticks}",
                record.ProcessName,
                record.ExecutablePath,
                installDir,
                publisher: null,
                cfgSnapshot).ConfigureAwait(false);

            if (count > 0)
            {
                RecordActivity("OnDemandActivation", record.ProcessName, "UserLaunchActivate", "Activated",
                    $"User launched '{record.ProcessName}' (PID {record.ProcessId}); activated {count} required service(s).", true);
                NotifyChanged();
            }

            return (count, msgs);
        }

        /// <summary>
        /// Event-driven handler invoked when a tracked application process exits.
        /// Transitions sessions into grace period and triggers shared-dependency-safe cleanup once expired.
        /// </summary>
        public async Task<(int StoppedServices, List<string> Messages)> HandleProcessStoppedAsync(
            int pid,
            string processName,
            TrackedLaunchRecord? exitedRecord)
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            _sessionDetector.EnsureSnapshot(forceRefresh: true);
            if (exitedRecord == null || exitedRecord.Provenance != ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
                return (0, new List<string>());

            if (cfgSnapshot.GracePeriodSeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(cfgSnapshot.GracePeriodSeconds, 60))).ConfigureAwait(false);
            }

            // Re-evaluate active sessions after grace period: if the app or a consumer relaunched, cancel cleanup cleanly
            _sessionDetector.EnsureSnapshot(forceRefresh: true);
            var liveSnapshot = _discovery.CaptureLiveSnapshot();
            bool consumerActive = liveSnapshot.Processes.Any(p =>
                DoesMatchApp(p.Identity.ProcessName, p.ProductName, p.InstallDirectory, exitedRecord.ProcessName) &&
                p.Identity.ProcessId != pid);
            if (!consumerActive)
            {
                var subject = new HostDependencySubject(
                    exitedRecord.ProcessName,
                    exitedRecord.ProcessName,
                    exitedRecord.ExecutablePath ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    ProcessId: pid);
                consumerActive = _classifier.FindActiveHostDependency(subject, liveSnapshot.Processes) != null;
            }
            if (consumerActive)
            {
                string cancelMsg = $"Cancelled pending cleanup for '{exitedRecord.ProcessName}': application or dependency became active during grace period.";
                RecordActivity("Reconciler", exitedRecord.ProcessName, "CancelPendingCleanup", "Protected", cancelMsg, true);
                NotifyChanged();
                return (0, new List<string> { cancelMsg });
            }

            string consumerKey = $"pid:{pid}:{exitedRecord.StartTimeUtc.Ticks}";
            string installDir = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(exitedRecord.ExecutablePath);
            var (stoppedCount, _, msgs) = await _executor.ReleaseConsumerAndCleanupExitedAppAsync(
                consumerKey,
                exitedRecord.ProcessName,
                installDir,
                cfgSnapshot).ConfigureAwait(false);

            if (stoppedCount > 0)
            {
                RecordActivity("OnDemandCleanup", exitedRecord.ProcessName, "ExitCleanup", "Stopped",
                    $"App '{exitedRecord.ProcessName}' exited and grace period elapsed; stopped {stoppedCount} unreferenced service(s).", true);
                NotifyChanged();
            }

            return (stoppedCount, msgs);
        }

        public ProcessMonitorMetrics GetProcessMonitorMetrics() => ProcessLifecycleMonitor.Instance.GetMetrics();

        public async Task<AppLaunchResult> LaunchApplicationWithDependenciesAsync(string appId, string? arguments = null)
        {
            var result = new AppLaunchResult();
            var (activated, msgs) = await ActivateApplicationComponentsAsync(appId).ConfigureAwait(false);
            result.ActivatedServices.AddRange(msgs);

            var snapshot = _discovery.CaptureLiveSnapshot();
            var startup = snapshot.StartupCandidates.FirstOrDefault(s =>
                s.OwningAppId.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
                s.ValueOrTaskName.Contains(appId, StringComparison.OrdinalIgnoreCase));

            if (startup != null && File.Exists(startup.ExecutablePath))
            {
                try
                {
                    var p = Process.Start(new ProcessStartInfo(startup.ExecutablePath, arguments ?? string.Empty) { UseShellExecute = true });
                    if (p != null)
                    {
                        _sessionDetector.RegisterUserLaunchedPid(p.Id);
                        result.Success = true;
                        result.LaunchedProcessId = p.Id;
                        result.Message = $"Launched '{appId}' (PID {p.Id}) with {activated} dependencies activated.";
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    result.Message = ex.Message;
                    return result;
                }
            }

            result.Success = activated > 0;
            result.Message = activated > 0 ? $"Activated {activated} services for '{appId}'." : $"No launch executable found for '{appId}'.";
            return result;
        }

        public Task<(bool Success, string Message)> RunApplicationMaintenanceAsync(string appId, string componentName) =>
            Task.FromResult((false, "Maintenance execution requires explicit interactive window confirmation."));

        public PersistentModeExplanation ExplainPersistentMode(string appId) => new()
        {
            ApplicationId = appId,
            ApplicationDisplayName = appId,
            IsAlreadyApproved = IsAppUserApprovedPersistent(appId),
            ExplanationText = "Approving persistent mode retains background hardware/peripheral agents for this application across restarts."
        };

        public Task<(bool Success, string Message, List<string> AffectedComponents)> ApprovePersistentModeAsync(string appId, string userReason = "User approved")
        {
            lock (_configLock)
            {
                if (!_config.UserApprovedPersistentAppIds.Contains(appId, StringComparer.OrdinalIgnoreCase))
                    _config.UserApprovedPersistentAppIds.Add(appId);
                SaveConfig();
            }
            NotifyChanged();
            return Task.FromResult((true, $"Approved persistent mode for '{appId}' ({userReason}).", new List<string> { appId }));
        }

        public Task<(bool Success, string Message, List<string> AffectedComponents)> RevokePersistentModeAsync(string appId, string userReason = "User revoked")
        {
            lock (_configLock)
            {
                _config.UserApprovedPersistentAppIds.RemoveAll(x => x.Equals(appId, StringComparison.OrdinalIgnoreCase));
                SaveConfig();
            }
            NotifyChanged();
            return Task.FromResult((true, $"Revoked persistent mode for '{appId}' ({userReason}).", new List<string> { appId }));
        }

        public bool IsAppUserApprovedPersistent(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return false;
            lock (_configLock) return _config.UserApprovedPersistentAppIds.Contains(appId, StringComparer.OrdinalIgnoreCase);
        }

        public async Task<(bool Success, string Message)> ExplicitUserStopComponentAsync(string appId, string componentName, string reason = "Explicit user stop")
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            // Still enforces non-bypassable audio/hardware/Windows/SafetyKernel & active-app safety barriers
            var (ok, msg) = await _executor.StopServiceSafelyAsync(componentName, cfgSnapshot, allowStartupModify: false, bypassEnabledCheck: false, reason: reason).ConfigureAwait(false);
            if (!ok && msg.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                var snap = _discovery.CaptureLiveSnapshot();
                var proc = snap.Processes.FirstOrDefault(p => p.Identity.ProcessName.Equals(componentName, StringComparison.OrdinalIgnoreCase));
                if (proc != null)
                {
                    var outcome = _executor.TerminateProcessSafely(proc.Identity, cfgSnapshot, reason, bypassEnabledCheckForExplicitUserAction: false);
                    return (outcome.Success, outcome.Message);
                }
            }
            return (ok, msg);
        }

        public Task<ProcessIntelligenceSnapshot> GetProcessIntelligenceSnapshotAsync() =>
            Task.FromResult(GetProcessIntelligenceSnapshot());

        public ProcessIntelligenceSnapshot GetProcessIntelligenceSnapshot()
        {
            AdaptiveProcessManagerConfig cfgSnapshot;
            lock (_configLock) { cfgSnapshot = CloneConfig(_config); }

            var summary = _executor.ExecutePipelineAsync(cfgSnapshot, forceDryRun: true).GetAwaiter().GetResult();
            var snap = new ProcessIntelligenceSnapshot
            {
                TimestampUtc = DateTime.UtcNow,
                TotalSystemProcesses = summary.EvaluatedProcessesCount,
                TotalDiscoveredAppProcesses = summary.EvaluatedProcessesCount,
                EssentialCount = summary.ProtectedCount,
                RequiredWhileAppActiveCount = summary.ActiveCount,
                OptionalBackgroundCount = summary.UnwantedBackgroundCount,
                UnknownCount = summary.UnknownProtectedCount,
                UnknownConfidenceCount = summary.UnknownProtectedCount
            };

            foreach (var r in summary.ProcessResults)
            {
                long wsBytes = (long)(r.Process.WorkingSetMb * 1024 * 1024);
                var node = new ApplicationProcessNode
                {
                    Pid = r.Process.Identity.ProcessId,
                    ParentPid = r.Process.Identity.ParentProcessId,
                    ProcessName = r.Process.Identity.ProcessName,
                    ExecutablePath = r.Process.Identity.ExecutablePath,
                    ApplicationId = r.OwningApplication,
                    ApplicationDisplayName = r.OwningApplication,
                    WorkingSetBytes = wsBytes,
                    Classification = r.LifecycleClass switch
                    {
                        CandidateLifecycleClass.Protected => ApplicationProcessClassification.Essential,
                        CandidateLifecycleClass.Active => ApplicationProcessClassification.RequiredWhileApplicationActive,
                        CandidateLifecycleClass.UnwantedBackground => ApplicationProcessClassification.OptionalBackground,
                        _ => ApplicationProcessClassification.Unknown
                    },
                    RecommendedAction = r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground
                        ? ProcessLifecycleAction.GracefulStopViaApp
                        : ProcessLifecycleAction.PreserveActive,
                    RealReasonForExistence = r.StartupOrigin,
                    ActionReason = r.Reason
                };

                snap.TotalAppWorkingSetBytes += wsBytes;
                if (r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground)
                    snap.PotentialReclaimableWorkingSetBytes += wsBytes;
                else if (r.LifecycleClass == CandidateLifecycleClass.Unknown)
                    snap.UnknownProcesses.Add(node);
            }

            return snap;
        }

        private AdaptiveProcessManagerStatus BuildStatusFromSummary(PipelineExecutionSummary summary, AdaptiveProcessManagerConfig cfg)
        {
            var appGroups = new Dictionary<string, ManagedApplication>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in summary.ProcessResults)
            {
                string key = string.IsNullOrWhiteSpace(r.OwningApplication) ? r.Process.Identity.ProcessName : r.OwningApplication;
                if (!appGroups.TryGetValue(key, out var app))
                {
                    app = new ManagedApplication
                    {
                        Id = key,
                        DisplayName = key,
                        Publisher = r.Process.Publisher,
                        InstallPath = r.Process.InstallDirectory,
                        MainExecutablePath = r.Process.Identity.ExecutablePath,
                        IsRunning = r.HasActiveSession,
                        HasActiveWindow = r.HasActiveSession,
                        State = r.HasActiveSession ? AppLifecycleState.Running : AppLifecycleState.Stopped,
                        IsExcluded = cfg.ExcludedAppIds.Contains(key, StringComparer.OrdinalIgnoreCase)
                    };
                    appGroups[key] = app;
                }

                app.ActiveProcessCount++;
                app.ActiveProcessIds.Add(r.Process.Identity.ProcessId);
                app.TotalWorkingSetMb = Math.Round(app.TotalWorkingSetMb + r.Process.WorkingSetMb, 1);

                app.Components.Add(new ManagedComponent
                {
                    Id = $"proc:{r.Process.Identity.ProcessId}",
                    Name = r.Process.Identity.ProcessName,
                    DisplayName = string.IsNullOrWhiteSpace(r.Process.FileDescription) ? r.Process.Identity.ProcessName : r.Process.FileDescription,
                    Type = AppComponentType.BackgroundProcess,
                    AppId = key,
                    Publisher = r.Process.Publisher,
                    ExecutablePath = r.Process.Identity.ExecutablePath,
                    Classification = MapComponentClassification(r.LifecycleClass),
                    CanonicalCategory = r.CanonicalCategory.ToString(),
                    StartupOrigin = r.StartupOrigin,
                    IsProtected = r.IsProtected,
                    CurrentRunningState = ServiceRunningState.Running,
                    IsRequiredForApp = r.LifecycleClass == CandidateLifecycleClass.Active || r.LifecycleClass == CandidateLifecycleClass.Protected,
                    ClassificationReason = r.Reason,
                    ProtectionReason = r.IsProtected ? r.Reason : null,
                    RecommendedAction = RecommendComponentAction(r.LifecycleClass, ServiceRunningState.Running, ServiceStartupType.Unknown, AppComponentType.BackgroundProcess)
                });
            }

            foreach (var s in summary.ServiceResults)
            {
                string key = string.IsNullOrWhiteSpace(s.OwningApplication) ? s.Service.DisplayName : s.OwningApplication;
                if (!appGroups.TryGetValue(key, out var app))
                {
                    app = new ManagedApplication
                    {
                        Id = key,
                        DisplayName = key,
                        Publisher = s.Service.Publisher,
                        InstallPath = s.Service.InstallDirectory,
                        MainExecutablePath = s.Service.BinaryPath,
                        IsRunning = s.LifecycleClass == CandidateLifecycleClass.Active,
                        State = s.LifecycleClass == CandidateLifecycleClass.Active ? AppLifecycleState.Running : AppLifecycleState.Stopped
                    };
                    appGroups[key] = app;
                }

                var jEntry = _journal.GetActiveEntryForComponent(s.Service.ServiceName);
                var origStartup = (jEntry != null && jEntry.OriginalStartupType != ServiceStartupType.Unknown)
                    ? jEntry.OriginalStartupType
                    : s.Service.StartupType;
                var origRunning = (jEntry != null && jEntry.OriginalRunningState != ServiceRunningState.Unknown)
                    ? jEntry.OriginalRunningState
                    : s.Service.RunningState;

                string originText = s.Service.IsTriggerStart
                    ? $"Windows Service ({s.Service.StartupType}, Trigger-Start)"
                    : $"Windows Service ({s.Service.StartupType})";

                string svcTargetId = $"svc:{s.Service.ServiceName}";
                var svcLedger = _ledger.TryGetEntry(svcTargetId);

                app.Components.Add(new ManagedComponent
                {
                    Id = svcTargetId,
                    Name = s.Service.ServiceName,
                    DisplayName = s.Service.DisplayName,
                    Type = AppComponentType.WindowsService,
                    AppId = key,
                    Publisher = s.Service.Publisher,
                    ExecutablePath = s.Service.BinaryPath,
                    Classification = MapComponentClassification(s.LifecycleClass),
                    CanonicalCategory = s.CanonicalCategory.ToString(),
                    StartupOrigin = originText,
                    IsProtected = s.LifecycleClass != CandidateLifecycleClass.UnwantedBackground,
                    RequiresAdmin = true,
                    CanRestore = jEntry != null || s.LifecycleClass == CandidateLifecycleClass.UnwantedBackground,
                    CurrentRunningState = s.Service.RunningState,
                    CurrentStartupType = s.Service.StartupType,
                    OriginalStartupType = origStartup,
                    OriginalRunningState = origRunning,
                    DependentServices = s.Service.DependentServices,
                    ServicesDependedOn = s.Service.DependsOnServices,
                    IsRequiredForApp = s.LifecycleClass == CandidateLifecycleClass.Active || s.LifecycleClass == CandidateLifecycleClass.Protected,
                    ClassificationReason = s.Reason,
                    ProtectionReason = s.LifecycleClass != CandidateLifecycleClass.UnwantedBackground ? s.Reason : null,
                    RecommendedAction = RecommendComponentAction(s.LifecycleClass, s.Service.RunningState, s.Service.StartupType, AppComponentType.WindowsService),
                    IsNewlyDiscovered = svcLedger?.IsNewlyDiscovered ?? false,
                    FirstDiscoveredUtc = svcLedger?.FirstSeenUtc,
                    GovernanceState = s.AiServiceState == ServiceAiLifecycleState.ALREADY_OPTIMIZED
                        ? "AlreadyOptimized"
                        : (svcLedger?.GovernanceState ?? s.AiServiceState.ToString()),
                    IsSignatureValid = s.Service.IsSignatureValid,
                    SignerSubject = s.Service.SignerSubject,
                    AiServiceClassification = s.AiServiceState.ToString(),
                    TargetStartupType = s.TargetStartupType != ServiceStartupType.Unknown ? s.TargetStartupType.ToString() : s.Service.StartupType.ToString(),
                    DelayedAutoStart = s.Service.IsDelayedAutoStart,
                    TriggerStart = s.Service.IsTriggerStart,
                    HostingProcessName = s.Service.HostingProcessName
                });
            }

            foreach (var st in summary.StartupResults)
            {
                string key = string.IsNullOrWhiteSpace(st.OwningApplication) ? st.Candidate.ValueOrTaskName : st.OwningApplication;
                if (!appGroups.TryGetValue(key, out var app))
                {
                    app = new ManagedApplication
                    {
                        Id = key,
                        DisplayName = key,
                        Publisher = st.Candidate.Publisher,
                        InstallPath = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(st.Candidate.ExecutablePath),
                        MainExecutablePath = st.Candidate.ExecutablePath,
                        IsRunning = st.LifecycleClass == CandidateLifecycleClass.Active,
                        State = st.LifecycleClass == CandidateLifecycleClass.Active ? AppLifecycleState.Running : AppLifecycleState.Stopped
                    };
                    appGroups[key] = app;
                }

                string stTargetId = StartupGovernanceLedger.BuildStartupTargetId(st.Candidate);
                var stLedger = _ledger.TryGetEntry(stTargetId);

                app.Components.Add(new ManagedComponent
                {
                    Id = stTargetId,
                    Name = st.Candidate.ValueOrTaskName,
                    DisplayName = st.Candidate.ValueOrTaskName,
                    Type = st.Candidate.SourceType == StartupSourceType.ScheduledTask
                        ? AppComponentType.ScheduledTask
                        : AppComponentType.StartupEntry,
                    Role = st.CanonicalCategory == CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE
                        ? ComponentRole.Updater
                        : ComponentRole.OptionalBackground,
                    AppId = key,
                    Publisher = st.Candidate.Publisher,
                    ExecutablePath = st.Candidate.ExecutablePath,
                    Classification = MapComponentClassification(st.LifecycleClass),
                    CanonicalCategory = st.CanonicalCategory.ToString(),
                    StartupOrigin = st.StartupOrigin,
                    IsProtected = !st.IsEligibleToManage,
                    RequiresAdmin = st.Candidate.UserScope.Contains("LocalMachine", StringComparison.OrdinalIgnoreCase) ||
                                    st.Candidate.SourceType == StartupSourceType.ScheduledTask,
                    CanRestore = true,
                    CurrentRunningState = ServiceRunningState.Stopped,
                    CurrentStartupType = st.Candidate.OriginalEnabledState ? ServiceStartupType.Automatic : ServiceStartupType.Disabled,
                    OriginalStartupType = ServiceStartupType.Automatic,
                    IsRequiredForApp = st.LifecycleClass is CandidateLifecycleClass.Active or CandidateLifecycleClass.Protected,
                    ClassificationReason = st.Reason,
                    ProtectionReason = !st.IsEligibleToManage ? st.Reason : null,
                    RecommendedAction = RecommendComponentAction(st.LifecycleClass, ServiceRunningState.Stopped, st.Candidate.OriginalEnabledState ? ServiceStartupType.Automatic : ServiceStartupType.Disabled, st.Candidate.SourceType == StartupSourceType.ScheduledTask ? AppComponentType.ScheduledTask : AppComponentType.StartupEntry),
                    IsNewlyDiscovered = stLedger?.IsNewlyDiscovered ?? false,
                    FirstDiscoveredUtc = stLedger?.FirstSeenUtc,
                    GovernanceState = stLedger?.GovernanceState ?? string.Empty,
                    IsSignatureValid = st.Candidate.IsSignatureValid,
                    SignerSubject = st.Candidate.SignerSubject
                });
            }

            var protectedList = appGroups.Values
                .SelectMany(a => a.Components)
                .Where(c => c.Classification == AppComponentClassification.Protected || c.Classification == AppComponentClassification.HardwareDependency)
                .Take(250)
                .ToList();

            var ledgerSum = summary.StartupLedgerSummary;
            var (_, _, _, nextDue, nextStatus) = _ledger.GetSnapshotCounters();
            var unified = UnifiedSettingsStore.LoadSafe();
            bool startupPolicyEnabled = unified.Policies.ProcessKillerAutoStart;
            bool masterAiEnabled = unified.AiOptimizationEnabled;
            bool featureEnabled = unified.AiFeatures.ProcessKiller;
            bool startupEligible = masterAiEnabled && featureEnabled && startupPolicyEnabled;
            bool effectiveEnabled = masterAiEnabled && featureEnabled && summary.EngineEnabled;
            bool isActuallyRunning = _workerAlive && _initialDiscoveryCompleted && effectiveEnabled && !_startupFailed;

            string workerState;
            string startupStatusLabel;
            if (_startupFailed)
            {
                workerState = "StartupFailed";
                startupStatusLabel = "Startup Failed";
            }
            else if (_workerStarting)
            {
                workerState = "Starting";
                startupStatusLabel = "Starting";
            }
            else if (isActuallyRunning)
            {
                workerState = "Running";
                startupStatusLabel = "Running";
            }
            else if (startupEligible)
            {
                workerState = "StartupEnabled";
                startupStatusLabel = "Startup Enabled";
            }
            else
            {
                workerState = "Disabled";
                startupStatusLabel = "Disabled";
            }

            return new AdaptiveProcessManagerStatus
            {
                IsEnabled = effectiveEnabled,
                AutonomousMode = summary.EffectiveMode,
                IsBackgroundEngineRunning = isActuallyRunning,
                StartupPolicyEnabled = startupPolicyEnabled,
                MasterAiEnabled = masterAiEnabled,
                FeatureEnabled = featureEnabled,
                InitialDiscoveryCompleted = _initialDiscoveryCompleted,
                WorkerState = workerState,
                StartupStatusLabel = startupStatusLabel,
                LastStartupInitUtc = _lastStartupInitUtc,
                LastStartupTrigger = _lastStartupTrigger,
                HostMode = _hostMode,
                LastHeartbeatUtc = _lastHeartbeatUtc,
                LastRecoveryStatus = _lastRecoveryStatus,
                LastError = _lastError,
                CurrentOperation = _currentOperation,
                AutoActivationEnabled = cfg.AutoActivationEnabled,
                AutoCleanupEnabled = cfg.AutoCleanupEnabled,
                StrictAllowlistOnlyMode = cfg.StrictAllowlistOnlyMode,
                ConditionAwareLifecycleEnabled = cfg.ConditionAwareLifecycleEnabled,
                KeepHardwareProfilesActive = cfg.KeepHardwareProfilesActive,
                GracePeriodSeconds = cfg.GracePeriodSeconds,
                TotalManagedApps = appGroups.Count,
                ActiveAppsCount = appGroups.Values.Count(a => a.IsRunning),
                UserApprovedPersistentAppsCount = cfg.UserApprovedPersistentAppIds.Count,
                ProtectedComponentsCount = summary.ProtectedCount,
                OptimizedBackgroundComponentsCount = summary.TerminatedProcessesCount + summary.StoppedServicesCount + summary.StartupModifiedCount,
                TerminatedProcessesCount = summary.TerminatedProcessesCount > 0 ? summary.TerminatedProcessesCount : (_lastExecutionSummary?.TerminatedProcessesCount ?? 0),
                ServicesStoppedCount = summary.StoppedServicesCount > 0 ? summary.StoppedServicesCount : (_lastExecutionSummary?.StoppedServicesCount ?? 0),
                ServicesStartupDisabledCount = summary.ServicesStartupDisabledCount > 0 ? summary.ServicesStartupDisabledCount : (_lastExecutionSummary?.ServicesStartupDisabledCount ?? 0),
                ServicesAlreadyOptimizedCount = summary.ServicesAlreadyOptimizedCount,
                ServicesConditionalSkippedCount = summary.ServicesConditionalSkippedCount,
                ServicesProtectedSkippedCount = summary.ServicesProtectedSkippedCount,
                ServicesUnknownSkippedCount = summary.ServicesUnknownSkippedCount,
                ServicesBlockedCount = summary.ServicesBlockedCount,
                ServicesFailedCount = summary.ServicesFailedCount > 0 ? summary.ServicesFailedCount : (_lastExecutionSummary?.ServicesFailedCount ?? 0),
                ServiceDiscoveryMs = summary.ServiceDiscoveryMs,
                ServiceEligibilityMs = summary.ServiceEligibilityMs,
                ServiceRuntimeCleanupMs = _lastExecutionSummary?.ServiceRuntimeCleanupMs ?? summary.ServiceRuntimeCleanupMs,
                ServiceStartupOptimizationMs = _lastExecutionSummary?.ServiceStartupOptimizationMs ?? summary.ServiceStartupOptimizationMs,
                ServiceVerificationMs = _lastExecutionSummary?.ServiceVerificationMs ?? summary.ServiceVerificationMs,
                LastPipelineDurationMs = summary.TotalPipelineDurationMs,
                LastBatchId = _lastExecutionSummary?.BatchId ?? string.Empty,
                DiscoveredLaunchSourcesCount = summary.EvaluatedStartupCount,
                NeutralizedLaunchSourcesCount = summary.StartupResults.Count(x => !x.Candidate.OriginalEnabledState),
                StartupCandidatesCount = ledgerSum?.EligibleGovernanceCandidatesCount ?? summary.StartupResults.Count(x => x.IsEligibleToManage),
                ManagedStartupEntriesCount = ledgerSum?.TotalStartupEntriesDiscovered ?? summary.EvaluatedStartupCount,
                DisabledStartupEntriesCount = summary.StartupResults.Count(x => !x.Candidate.OriginalEnabledState),
                TotalStartupEntriesDiscovered = ledgerSum?.TotalStartupEntriesDiscovered ?? summary.EvaluatedStartupCount,
                ThirdPartyStartupEntriesCount = ledgerSum?.ThirdPartyStartupEntriesCount ?? 0,
                EligibleGovernanceCandidatesCount = ledgerSum?.EligibleGovernanceCandidatesCount ?? summary.StartupResults.Count(x => x.IsEligibleToManage),
                ProtectedStartupEntriesCount = ledgerSum?.ProtectedStartupEntriesCount ?? 0,
                UnknownStartupEntriesCount = ledgerSum?.UnknownStartupEntriesCount ?? 0,
                NewlyDiscoveredStartupCount = ledgerSum?.NewlyDiscoveredStartupCount ?? 0,
                DeferredActiveAppsCount = ledgerSum?.DeferredActiveAppsCount ?? 0,
                GovernedStartupSuccessCount = ledgerSum?.GovernedSuccessCount ?? 0,
                GovernedStartupFailureCount = ledgerSum?.GovernedFailureCount ?? 0,
                LastReconciliationUtc = ledgerSum?.LastReconciliationUtc,
                NextReconciliationDueUtc = ledgerSum?.NextReconciliationDueUtc ?? nextDue,
                NextReconciliationStatus = !string.IsNullOrWhiteSpace(ledgerSum?.NextReconciliationStatus) ? ledgerSum!.NextReconciliationStatus : nextStatus,
                AutoScanEnabled = cfg.AutoScanEnabled,
                ScanIntervalMinutes = Math.Clamp(cfg.ScanIntervalMinutes, 1, 1440),
                LastScanUtc = cfg.LastScanUtc,
                NextScanUtc = (effectiveEnabled && cfg.AutoScanEnabled)
                    ? (_nextScanUtc ?? (cfg.LastScanUtc?.AddMinutes(Math.Clamp(cfg.ScanIntervalMinutes, 1, 1440)) ?? DateTime.UtcNow.AddMinutes(Math.Clamp(cfg.ScanIntervalMinutes, 1, 1440))))
                    : null,
                ProtectedAppIds = new List<string>(cfg.ExcludedAppIds),
                EventWatcherActive = _eventWatcherActive,
                WatcherStatus = _watcherStatus,
                TotalProcessInstances = summary.EvaluatedProcessesCount,
                ProtectedProcessesCount = summary.ProtectedCount,
                ActiveAppProcessesCount = summary.ActiveCount,
                UnnecessaryOptionalProcessesCount = summary.UnwantedBackgroundCount,
                UnknownProcessesCount = summary.UnknownProtectedCount,
                EssentialAlwaysProcessesCount = summary.ProtectedCount,
                RequiredWhenAppActiveProcessesCount = summary.ActiveCount,
                OptionalBackgroundProcessesCount = summary.UnwantedBackgroundCount,
                ActiveSessionsCount = SessionTracker.ActiveSessions.Count,
                UnauthorizedBackgroundCount = summary.UnwantedBackgroundCount,
                ActiveSessions = SessionTracker.ActiveSessions,
                ManagedApplications = appGroups.Values
                    .OrderByDescending(a => a.Components.Any(c => c.Type is AppComponentType.StartupEntry or AppComponentType.ScheduledTask || c.CanonicalCategory == nameof(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE)))
                    .ThenByDescending(a => a.IsRunning)
                    .ThenBy(a => a.DisplayName)
                    .Take(350)
                    .ToList(),
                ProtectedComponents = protectedList,
                RecentActivity = _recentActivity.Reverse().Take(50).ToList()
            };
        }

        private static ProcessExecutionVerdict ToExecutionVerdict(ProcessClassificationResult r) => new()
        {
            ProcessId = r.Process.Identity.ProcessId,
            ProcessName = r.Process.Identity.ProcessName,
            ExecutablePath = r.Process.Identity.ExecutablePath,
            AllowedToRun = r.IsProtected,
            Reason = r.Reason,
            OwningAppId = r.OwningApplication,
            IdentifiedLaunchSource = r.StartupOrigin,
            IsUnknown = r.LifecycleClass == CandidateLifecycleClass.Unknown,
            TerminationBlockedBySafety = r.LifecycleClass == CandidateLifecycleClass.Protected,
            Category = r.LifecycleClass switch
            {
                CandidateLifecycleClass.Protected => ExecutionPolicyCategory.ProtectedSystem,
                CandidateLifecycleClass.Active => ExecutionPolicyCategory.ActiveApplication,
                CandidateLifecycleClass.UnwantedBackground => ExecutionPolicyCategory.OptionalBackground,
                _ => ExecutionPolicyCategory.Unknown
            }
        };

        private static AppComponentClassification MapComponentClassification(CandidateLifecycleClass cls) => cls switch
        {
            CandidateLifecycleClass.Protected => AppComponentClassification.Protected,
            CandidateLifecycleClass.Active => AppComponentClassification.Active,
            CandidateLifecycleClass.UnwantedBackground => AppComponentClassification.Inactive,
            CandidateLifecycleClass.Ineligible => AppComponentClassification.OnDemand,
            _ => AppComponentClassification.Unknown
        };

        private static string RecommendComponentAction(
            CandidateLifecycleClass cls,
            ServiceRunningState runningState,
            ServiceStartupType startupType,
            AppComponentType compType)
        {
            return cls switch
            {
                CandidateLifecycleClass.Protected => "Keep Protected (System / Driver / Security / Licensing)",
                CandidateLifecycleClass.Active => "Keep Running (Active App / Minimized / Tray / Task)",
                CandidateLifecycleClass.Unknown => "Review Required (Do Not Auto-Terminate)",
                CandidateLifecycleClass.UnwantedBackground => compType switch
                {
                    AppComponentType.WindowsService => runningState == ServiceRunningState.Running
                        ? (startupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart
                            ? "Stop Service & Set Manual"
                            : "Stop Service (When App Closed)")
                        : (startupType is ServiceStartupType.Automatic or ServiceStartupType.AutomaticDelayedStart
                            ? "Set Startup to Manual"
                            : "Already Stopped / Manual"),
                    AppComponentType.StartupEntry or AppComponentType.ScheduledTask =>
                        startupType == ServiceStartupType.Disabled ? "Disabled (Restore Available)" : "Disable Auto-Start",
                    _ => "Safely Stop Background Helper"
                },
                _ => "Retain (Not Eligible for Auto-Stop)"
            };
        }

        private void SyncEnableStateWithUnifiedSettings()
        {
            try
            {
                var u = UnifiedSettingsStore.LoadSafe();
                lock (_configLock)
                {
                    _config.IsEnabled = u.AiOptimizationEnabled && u.AiFeatures.ProcessKiller;
                    if (_config.IsEnabled && _config.AutonomousMode == AutonomousOperationMode.OBSERVE)
                        _config.AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS;
                    if (_config.IsEnabled && _config.AutoScanEnabled && !_nextScanUtc.HasValue)
                    {
                        int mins = Math.Clamp(_config.ScanIntervalMinutes, 1, 1440);
                        DateTime now = DateTime.UtcNow;
                        _nextScanUtc = (_config.LastScanUtc.HasValue && _config.LastScanUtc.Value.AddMinutes(mins) > now)
                            ? _config.LastScanUtc.Value.AddMinutes(mins)
                            : now.AddMinutes(mins);
                    }
                    else if (!_config.IsEnabled)
                    {
                        _nextScanUtc = null;
                    }
                }
            }
            catch { }
        }

        private static bool DoesMatchApp(string name, string owningApp, string dir, string appId) =>
            name.Contains(appId, StringComparison.OrdinalIgnoreCase) ||
            owningApp.Contains(appId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(dir) && dir.Contains(appId, StringComparison.OrdinalIgnoreCase));

        private AdaptiveProcessManagerConfig LoadConfig()
        {
            try
            {
                if (File.Exists(_configFilePath))
                {
                    var loaded = JsonSerializer.Deserialize<AdaptiveProcessManagerConfig>(File.ReadAllText(_configFilePath));
                    if (loaded != null) return loaded;
                }
            }
            catch { }
            return new AdaptiveProcessManagerConfig();
        }

        private void SaveConfig()
        {
            try
            {
                File.WriteAllText(_configFilePath, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static AdaptiveProcessManagerConfig CloneConfig(AdaptiveProcessManagerConfig src) => new()
        {
            IsEnabled = src.IsEnabled,
            AutonomousMode = src.AutonomousMode,
            AutoActivationEnabled = src.AutoActivationEnabled,
            AutoCleanupEnabled = src.AutoCleanupEnabled,
            StrictAllowlistOnlyMode = src.StrictAllowlistOnlyMode,
            ConditionAwareLifecycleEnabled = src.ConditionAwareLifecycleEnabled,
            KeepHardwareProfilesActive = src.KeepHardwareProfilesActive,
            ModifyPermanentStartupConfig = src.ModifyPermanentStartupConfig,
            GracePeriodSeconds = src.GracePeriodSeconds,
            AutoScanEnabled = src.AutoScanEnabled,
            ScanIntervalMinutes = Math.Clamp(src.ScanIntervalMinutes, 1, 1440),
            LastScanUtc = src.LastScanUtc,
            ExcludedAppIds = new List<string>(src.ExcludedAppIds),
            UserApprovedPersistentAppIds = new List<string>(src.UserApprovedPersistentAppIds)
        };

        private void RecordActivity(string app, string comp, string action, string result, string message, bool ok)
        {
            _recentActivity.Enqueue(new ActivityLogEntry
            {
                AppName = app,
                ComponentName = comp,
                Action = action,
                Result = result,
                Message = message,
                IsSuccess = ok
            });
            while (_recentActivity.Count > 100) _recentActivity.TryDequeue(out _);
        }

        private void InvalidateStatusCache()
        {
            lock (_statusCacheLock)
            {
                _cachedStatus = null;
                _cachedStatusUtc = DateTime.MinValue;
            }
        }

        private void NotifyChanged(bool invalidateCache = true)
        {
            if (invalidateCache) InvalidateStatusCache();
            try { StatusChanged?.Invoke(); } catch { }
        }

        public void Dispose() { }
    }
}
