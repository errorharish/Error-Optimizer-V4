#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service.Workers;

/// <summary>
/// Headless, always-on Windows Background Service worker hosting AdaptiveProcessManager.
/// Automatically recovers crashed state journals, discovers application profiles,
/// and enforces event-driven application lifecycle monitoring and strict allowlists
/// independently of UI window state or user presence.
/// </summary>
public sealed class AdaptiveProcessWorker : BackgroundService
{
    private static volatile AdaptiveProcessWorker? _activeInstance;

    private readonly ILogger<AdaptiveProcessWorker> _logger;
    private readonly AdaptiveProcessManager _manager;
    private readonly StartupChangeWatcher _watcher = new();
    private readonly ProcessLifecycleMonitor _processMonitor = ProcessLifecycleMonitor.Instance;
    private readonly SemaphoreSlim _startupGate = new(1, 1);
    private volatile string? _pendingStartupTrigger;
    private volatile bool _startupEventPending;

    public AdaptiveProcessWorker(ILogger<AdaptiveProcessWorker> logger)
    {
        _logger = logger;
        _manager = AdaptiveProcessManager.Instance;
        _watcher.StartupChangeDetected += OnStartupChangeDetected;
        _processMonitor.UserApplicationLaunched += OnUserApplicationLaunched;
        _processMonitor.ProcessStopped += OnTrackedProcessStopped;
        _activeInstance = this;
    }

    /// <summary>
    /// Idempotently signals the service worker upon Windows sign-in / session unlock or manual activation.
    /// Overlapping calls are coalesced by <see cref="_startupGate"/> to prevent duplicate workers or scans.
    /// </summary>
    public static bool SignalSessionSignIn(string trigger = "WindowsSignIn")
    {
        var inst = _activeInstance;
        if (inst == null) return false;
        try { inst._watcher.RefreshInteractiveUsers(); } catch { }
        inst._pendingStartupTrigger = trigger;
        inst._manager.SignalScheduleChanged();
        return true;
    }

    private void OnUserApplicationLaunched(TrackedLaunchRecord record)
    {
        if (record.SessionId <= 0 || record.Provenance != ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _manager.HandleUserApplicationLaunchedAsync(record).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OnUserApplicationLaunched handler warning for PID {Pid}", record.ProcessId);
            }
        });
    }

    private void OnTrackedProcessStopped(int pid, string processName, TrackedLaunchRecord? exitedRecord)
    {
        if (exitedRecord == null || exitedRecord.Provenance != ProcessLaunchProvenance.USER_INITIATED_LAUNCH)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _manager.HandleProcessStoppedAsync(pid, processName, exitedRecord).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "OnTrackedProcessStopped handler warning for PID {Pid}", pid);
            }
        });
    }

    private void OnStartupChangeDetected(string reason)
    {
        _logger.LogInformation("AdaptiveProcessWorker event-driven startup change detected: {Reason}", reason);
        _manager.SetCurrentOperation($"Event detected: {reason}");
        _startupEventPending = true;
        _manager.SignalScheduleChanged();
    }

    private static bool IsEligibleToRun(UnifiedAppSettings settings) =>
        settings.AiOptimizationEnabled &&
        settings.AiFeatures.ProcessKiller;

    private async Task<bool> EnsureStartedAsync(string trigger, CancellationToken ct)
    {
        await _startupGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = UnifiedSettingsStore.LoadSafe();
            if (!IsEligibleToRun(settings))
            {
                if (_watcher.IsActive)
                    _watcher.Stop();
                if (_processMonitor.IsActive)
                    _processMonitor.Stop();
                _manager.SetRuntimePausedByMaster(!settings.AiOptimizationEnabled);
                string stopReason = !settings.AiOptimizationEnabled
                    ? "Standing by (AI Master Off)"
                    : "Standing by (Disabled)";
                _manager.UpdateWatcherState(false, $"Event Watcher: {stopReason}", null, stopReason);
                _manager.MarkWorkerStopped(stopReason);
                return false;
            }

            if (_manager.IsWorkerAlive && _watcher.IsActive)
                return true;

            _logger.LogInformation("AdaptiveProcessWorker initializing AI Process Killer via {Trigger}...", trigger);
            _manager.MarkWorkerStarting(trigger);
            _manager.SetRuntimePausedByMaster(false);
            _manager.Start();
            _watcher.Start();
            _processMonitor.Start();
            _manager.UpdateWatcherState(
                _watcher.IsActive,
                _watcher.GetStatusSummary(),
                null,
                "Initial process & dependency scan...");
            _manager.SetCurrentOperation("Running initial AI Process Killer scan...");

            await _manager.RunScheduledScanAsync($"Startup:{trigger}", ct).ConfigureAwait(false);

            _manager.MarkWorkerRunning(trigger);
            _manager.TryGetNextScheduledScanDue(DateTime.UtcNow, out _, out DateTime? nextDueUtc);
            _manager.UpdateWatcherState(
                _watcher.IsActive,
                _watcher.GetStatusSummary(),
                nextDueUtc,
                _manager.AutoScanEnabled && nextDueUtc.HasValue
                    ? $"Auto-scan every {_manager.ScanIntervalMinutes}m"
                    : "Event-driven monitor active (Auto-scan paused)");
            _manager.SetCurrentOperation("Idle / Event-Driven Process Governance");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AdaptiveProcessWorker startup initialization failed ({Trigger})", trigger);
            try { if (_watcher.IsActive) _watcher.Stop(); } catch { }
            _manager.UpdateWatcherState(false, "Event Watcher: Startup Failed", null, $"Startup failed: {ex.Message}");
            _manager.MarkWorkerStartupFailed(ex.Message);
            return false;
        }
        finally
        {
            _startupGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AdaptiveProcessWorker initializing persistent startup governance engine...");

        try
        {
            // Initial Startup Delay to allow Windows core services and drivers to settle
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);

            // Step 1: Verify StateJournal and Protected Component Inventory
            _manager.SetCurrentOperation("Recovering persistent startup state journal...");
            _logger.LogInformation("AdaptiveProcessWorker checking for incomplete state journal operations...");
            _manager.RecordHeartbeat("Background Service");

            // Step 2: Check canonical AI Master + Process Killer + Startup Policy eligibility
            var settings = UnifiedSettingsStore.LoadSafe();
            bool startupEligible = AdaptiveProcessManager.IsStartupEligible(settings);

            if (startupEligible)
            {
                await EnsureStartedAsync("WindowsServiceStartup", stoppingToken).ConfigureAwait(false);
            }
            else
            {
                string stopReason = !settings.AiOptimizationEnabled
                    ? "Standing by (AI Master Off)"
                    : !settings.AiFeatures.ProcessKiller
                        ? "Standing by (Disabled)"
                        : "Standing by (Auto-start at sign-in disabled)";
                _logger.LogInformation("AdaptiveProcessWorker standing by on startup: {Reason}", stopReason);
                _manager.SetRuntimePausedByMaster(!settings.AiOptimizationEnabled);
                _manager.UpdateWatcherState(false, $"Event Watcher: {stopReason}", null, stopReason);
                _manager.MarkWorkerStopped(stopReason);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AdaptiveProcessWorker startup initialization failed");
            _manager.MarkWorkerStartupFailed(ex.Message);
        }

        // Main Event-Driven + Bounded 30s Reconciliation Fallback Loop
        bool prevFeatureEnabled = UnifiedSettingsStore.LoadSafe().AiFeatures.ProcessKiller;
        void OnSettingsChanged(UnifiedAppSettings nextSettings)
        {
            bool masterAndFeatureOn = nextSettings.AiOptimizationEnabled && nextSettings.AiFeatures.ProcessKiller;
            _manager.SetRuntimePausedByMaster(!masterAndFeatureOn);
            if (masterAndFeatureOn)
            {
                if (!prevFeatureEnabled || nextSettings.Policies.ProcessKillerAutoStart)
                    _manager.SetManualSessionOverride(true);
                if (!_manager.IsWorkerAlive && !_manager.IsWorkerStarting)
                    _pendingStartupTrigger = "FeatureEnabled";
            }
            else
            {
                _manager.SetManualSessionOverride(false);
            }
            prevFeatureEnabled = nextSettings.AiFeatures.ProcessKiller;
            _manager.SignalScheduleChanged();
        }
        UnifiedSettingsStore.SettingsChanged += OnSettingsChanged;

        string? lastPausedReason = null;
        try
        {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _manager.TryGetNextScheduledScanDue(DateTime.UtcNow, out TimeSpan scheduledWait, out DateTime? nextDueUtc);
                TimeSpan sleepWait = scheduledWait > TimeSpan.FromSeconds(30)
                    ? TimeSpan.FromSeconds(30)
                    : scheduledWait;
                if (sleepWait < TimeSpan.FromMilliseconds(250))
                    sleepWait = TimeSpan.FromMilliseconds(250);

                // Wake IMMEDIATELY on interval change, toggle, settings change, sign-in event, or startup event;
                // otherwise sleep cleanly until the next heartbeat / scheduled scan due time.
                bool signaled = await _manager.WaitForScheduleChangeAsync(sleepWait, stoppingToken).ConfigureAwait(false);

                _manager.RecordHeartbeat("Background Service");

                string? trigger = _pendingStartupTrigger;
                _pendingStartupTrigger = null;
                bool startupEventTriggered = _startupEventPending;
                _startupEventPending = false;

                var settings = UnifiedSettingsStore.LoadSafe();
                bool shouldBeActive = IsEligibleToRun(settings);

                if (!shouldBeActive)
                {
                    if (_watcher.IsActive)
                        _watcher.Stop();
                    if (_processMonitor.IsActive)
                        _processMonitor.Stop();

                    if (_manager.IsEnabled || _manager.IsWorkerAlive || _manager.NextScanUtc.HasValue)
                    {
                        // Pause runtime without overwriting saved ProcessKiller sub-toggle / startup policy
                        _manager.SetRuntimePausedByMaster(!settings.AiOptimizationEnabled);
                    }
                    string pausedReason = !settings.AiOptimizationEnabled
                        ? "Standing by (AI Master Off)"
                        : "Standing by (Disabled)";
                    if (!string.Equals(lastPausedReason, pausedReason, StringComparison.Ordinal) ||
                        (_manager.HasStartupFailed && trigger != null))
                    {
                        lastPausedReason = pausedReason;
                        _manager.UpdateWatcherState(false, $"Event Watcher: {pausedReason}", null, pausedReason);
                        _manager.MarkWorkerStopped(pausedReason);
                    }
                    continue;
                }

                lastPausedReason = null;

                // Avoid auto-retry spin if startup failed until an explicit trigger occurs
                if (_manager.HasStartupFailed && string.IsNullOrEmpty(trigger) && !signaled)
                    continue;

                if (!_manager.IsWorkerAlive || !_watcher.IsActive)
                {
                    // EnsureStartedAsync refuses while the startup gate is closed. Only ask again once
                    // that can change the answer, not on every heartbeat.
                    if (!signaled && string.IsNullOrEmpty(trigger) && !IsEligibleToRun(settings))
                        continue;

                    await EnsureStartedAsync(trigger ?? "PolicyActivation", stoppingToken).ConfigureAwait(false);
                    continue;
                }

                bool periodicDue = _manager.TryGetNextScheduledScanDue(DateTime.UtcNow, out _, out nextDueUtc);
                if (periodicDue || startupEventTriggered)
                {
                    string scanTrigger = startupEventTriggered ? "StartupEvent" : "ScheduledInterval";
                    _manager.SetCurrentOperation(startupEventTriggered
                        ? "Event-driven process & dependency scan..."
                        : $"Scheduled AI Process Killer scan ({_manager.ScanIntervalMinutes}m interval)...");

                    await _manager.RunScheduledScanAsync(scanTrigger, stoppingToken).ConfigureAwait(false);

                    _manager.TryGetNextScheduledScanDue(DateTime.UtcNow, out _, out nextDueUtc);
                    _manager.UpdateWatcherState(
                        _watcher.IsActive,
                        _watcher.GetStatusSummary(),
                        nextDueUtc,
                        _manager.AutoScanEnabled && nextDueUtc.HasValue
                            ? $"Auto-scan every {_manager.ScanIntervalMinutes}m"
                            : "Event-driven monitor active (Auto-scan paused)");
                    _manager.SetCurrentOperation("Idle / Event-Driven Process Governance");
                }
                else if (signaled)
                {
                    _manager.TryGetNextScheduledScanDue(DateTime.UtcNow, out _, out nextDueUtc);
                    _manager.UpdateWatcherState(
                        _watcher.IsActive,
                        _watcher.GetStatusSummary(),
                        nextDueUtc,
                        _manager.AutoScanEnabled && nextDueUtc.HasValue
                            ? $"Auto-scan every {_manager.ScanIntervalMinutes}m"
                            : "Event-driven monitor active (Auto-scan paused)");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AdaptiveProcessWorker background tick warning");
                _manager.SetLastError(ex.Message);
            }
        }
        }
        finally
        {
            UnifiedSettingsStore.SettingsChanged -= OnSettingsChanged;
            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;
        }

        _logger.LogInformation("AdaptiveProcessWorker stopping background monitoring...");
        try
        {
            _watcher.StartupChangeDetected -= OnStartupChangeDetected;
            _watcher.Dispose();
            _processMonitor.UserApplicationLaunched -= OnUserApplicationLaunched;
            _processMonitor.ProcessStopped -= OnTrackedProcessStopped;
            _processMonitor.Stop();
            _manager.Stop();
            _manager.UpdateWatcherState(false, "Event Watcher: Stopped", null, "Stopped");
            _manager.MarkWorkerStopped("Stopped");
        }
        catch { }
    }
}
