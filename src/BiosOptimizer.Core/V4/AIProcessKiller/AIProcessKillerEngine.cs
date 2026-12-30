#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Modular orchestrator and lifecycle controller for ERROR OPTIMIZER V4 AI Process Killer.
    /// Coordinates periodic (default 1-minute) and manual scans with single-flight concurrency safety,
    /// dynamic hardware/OEM/role protection, dependency graph verification, fresh preflight validation,
    /// verified cleanup execution, and structured logging.
    /// </summary>
    public sealed class AIProcessKillerEngine : IDisposable
    {
        private const int AI_PROCESS_KILLER_INTERVAL_SECONDS = 60;
        private readonly TimeSpan _fixedInterval;
        private static readonly Lazy<AIProcessKillerEngine> _instance = new(() => new AIProcessKillerEngine());
        public static AIProcessKillerEngine Instance => _instance.Value;

        public AIProcessConfigManager ConfigManager { get; }
        public AIProcessStartupManager StartupManager { get; }
        public UniversalProtectedComponentDetector ProtectedDetector { get; }
        public ThirdPartyProcessServiceScanner Scanner { get; }
        public ApplicationOwnershipDetector OwnershipDetector { get; }
        public ProcessDependencyAnalyzer ProcessAnalyzer { get; }
        public ServiceDependencyAnalyzer ServiceAnalyzer { get; }
        public AdaptiveCleanupPlanner Planner { get; }
        public CleanupPreflightValidator PreflightValidator { get; }
        public ProcessStateVerifier StateVerifier { get; }
        public AIProcessCleanupExecutor CleanupExecutor { get; }
        public AIProcessOptimizationLogger Logger { get; }

        private readonly SemaphoreSlim _cycleLock = new(1, 1);
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _wakeSignal = new(0, 1);
        private readonly IProcessSystemControl _systemControl;
        private readonly Dictionary<string, ActiveApplicationSessionRecord> _activeSessionMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string AppName, string ExecutablePath, DateTime LastCleanedUtc)> _cleanedExeHistory = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string AppName, string InstallDir, LaunchSourceSuppressionRecord Record)> _suppressedLaunchSources = new();
        private readonly List<(string AppName, string ServiceName)> _stoppedServices = new();
        private int _discoveredLaunchSourcesCount;
        private int _neutralizedLaunchSourcesCount;

        private CancellationTokenSource? _monitorCts;
        private Task? _monitorTask;
        private bool _isMonitoring;
        private bool _isPausedByMaster;
        private bool _isScanning;
        private bool _isExecuting;
        private DateTime? _lastScanUtc;
        private DateTime? _nextScanUtc;
        private long _lastScanDurationMs;
        private string _lastMessage = "Standing by";
        private AIProcessScanPlan _lastPlan = new();
        private List<CleanupExecutionOutcome> _lastOutcomes = new();
        private int _totalCleanedCount;
        private int _lastVerifiedCleanupCount;
        private bool _disposed;

        public event Action<AIProcessKillerStatusSnapshot>? StatusChanged;

        public AIProcessKillerEngine(
            AIProcessConfigManager? configManager = null,
            AIProcessOptimizationLogger? logger = null,
            UniversalProtectedComponentDetector? protectedDetector = null,
            ThirdPartyProcessServiceScanner? scanner = null,
            ApplicationOwnershipDetector? ownershipDetector = null,
            IProcessSystemControl? systemControl = null,
            bool requireEngineEnableForCleanup = true,
            TimeSpan? fixedInterval = null)
        {
            _fixedInterval = fixedInterval is { TotalMilliseconds: > 0 } fi
                ? fi
                : TimeSpan.FromSeconds(AI_PROCESS_KILLER_INTERVAL_SECONDS);
            Logger = logger ?? new AIProcessOptimizationLogger();
            ConfigManager = configManager ?? new AIProcessConfigManager();
            StartupManager = new AIProcessStartupManager(ConfigManager, Logger);
            ProtectedDetector = protectedDetector ?? new UniversalProtectedComponentDetector();
            Scanner = scanner ?? new ThirdPartyProcessServiceScanner(ProtectedDetector);
            OwnershipDetector = ownershipDetector ?? new ApplicationOwnershipDetector();
            ProcessAnalyzer = new ProcessDependencyAnalyzer();
            ServiceAnalyzer = new ServiceDependencyAnalyzer();
            Planner = new AdaptiveCleanupPlanner(Scanner, OwnershipDetector, ProcessAnalyzer, ServiceAnalyzer);
            _systemControl = systemControl ?? WindowsProcessSystemControl.Default;
            PreflightValidator = new CleanupPreflightValidator(ConfigManager, Planner, _systemControl);
            StateVerifier = new ProcessStateVerifier(_systemControl);
            CleanupExecutor = new AIProcessCleanupExecutor(
                PreflightValidator,
                Planner,
                _systemControl,
                StateVerifier,
                Logger);
            _requireEnableForCleanup = requireEngineEnableForCleanup;

            ConfigManager.ConfigChanged += _ =>
            {
                RecalculateNextScan();
                SignalScheduleChanged();
                RaiseStatusChanged();
            };
        }

        private readonly bool _requireEnableForCleanup;

        public void SetMasterPaused(bool pausedByMaster)
        {
            lock (_stateLock)
            {
                _isPausedByMaster = pausedByMaster;
                if (pausedByMaster)
                {
                    _isMonitoring = false;
                    _nextScanUtc = null;
                    _lastMessage = "Paused by Master AI Optimization";
                }
            }
            if (pausedByMaster) StopMonitoring();
            RaiseStatusChanged();
        }

        public AIProcessConfig SetEnabled(bool enabled)
        {
            var cfg = ConfigManager.SetEnabled(enabled);
            if (!enabled)
            {
                StopMonitoring();
                lock (_stateLock)
                {
                    _lastMessage = "Disabled";
                    _nextScanUtc = null;
                }
                Logger.Log("Config", "AIProcessKiller", "Disabled", "Monitoring disabled by user.");
                if (_suppressedLaunchSources.Count > 0 || _stoppedServices.Count > 0)
                {
                    _ = Task.Run(() => RestoreAllAsync("EngineDisabled"));
                }
            }
            else if (ConfigManager.IsEffectiveMonitoringEnabled())
            {
                lock (_stateLock)
                {
                    _isPausedByMaster = false;
                    _lastMessage = "Enabled and monitoring";
                }
                Logger.Log("Config", "AIProcessKiller", "Enabled", $"Monitoring enabled (fixed {AI_PROCESS_KILLER_INTERVAL_SECONDS}s interval).");
                StartMonitoring();
            }
            else
            {
                StopMonitoring();
                lock (_stateLock)
                {
                    _isPausedByMaster = true;
                    _nextScanUtc = null;
                    _lastMessage = "Paused by Master AI Optimization";
                }
            }
            RaiseStatusChanged();
            return cfg;
        }

        public AIProcessConfig SetScanIntervalMinutes(int minutes)
        {
            var cfg = ConfigManager.SetScanIntervalMinutes(minutes);
            Logger.Log("Config", "ScanInterval", "Updated", $"Scan interval configured to {cfg.ScanIntervalMinutes} minute(s).");
            RecalculateNextScan();
            SignalScheduleChanged();
            RaiseStatusChanged();
            return cfg;
        }

        public AIProcessConfig SetStartMonitoringOnLogin(bool enabled)
        {
            var cfg = ConfigManager.SetStartMonitoringOnLogin(enabled);
            Logger.Log("Config", "StartupMonitoring", enabled ? "Enabled" : "Disabled",
                $"Start monitoring on Windows login set to {enabled}.");
            RaiseStatusChanged();
            return cfg;
        }

        public void StartMonitoring()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                if (_isMonitoring && _monitorTask != null && !_monitorTask.IsCompleted)
                    return;

                var cfg = ConfigManager.GetSnapshot();
                if (!ConfigManager.IsEffectiveMonitoringEnabled())
                {
                    _isMonitoring = false;
                    return;
                }

                _isPausedByMaster = false;
                _isMonitoring = true;
                _monitorCts?.Cancel();
                _monitorCts?.Dispose();
                _monitorCts = new CancellationTokenSource();
                _nextScanUtc = DateTime.UtcNow.Add(_fixedInterval);
                _lastMessage = $"Monitoring active (fixed {AI_PROCESS_KILLER_INTERVAL_SECONDS}s interval)";
                var ct = _monitorCts.Token;
                _monitorTask = Task.Run(() => MonitoringLoopAsync(ct), ct);
            }
            Logger.Log("Lifecycle", "MonitorLoop", "Started", "Scheduled background monitoring started.");
            RaiseStatusChanged();
        }

        public void StopMonitoring()
        {
            CancellationTokenSource? cts;
            Task? monitorTask;
            lock (_stateLock)
            {
                _isMonitoring = false;
                _nextScanUtc = null;
                cts = _monitorCts;
                _monitorCts = null;
                monitorTask = _monitorTask;
                _monitorTask = null;
            }
            try { cts?.Cancel(); } catch { }
            SignalScheduleChanged();
            try
            {
                if (monitorTask != null && !monitorTask.IsCompleted)
                    monitorTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch { }
            try { cts?.Dispose(); } catch { }
            RaiseStatusChanged();
        }

        public void SignalScheduleChanged()
        {
            try
            {
                if (_disposed) return;
                if (_wakeSignal.CurrentCount == 0)
                    _wakeSignal.Release();
            }
            catch { }
        }

        public async Task<AIProcessCycleResult> RunScanOnlyAsync(string trigger = "ManualScan", CancellationToken ct = default)
            => await RunCycleInternalAsync(executeCleanup: false, selectedKeys: null, trigger: trigger, ct: ct).ConfigureAwait(false);

        public async Task<AIProcessCycleResult> RunCycleAsync(
            bool executeCleanup = true,
            string trigger = "ScheduledScan",
            IReadOnlyList<string>? selectedComponentKeys = null,
            CancellationToken ct = default)
            => await RunCycleInternalAsync(executeCleanup, selectedComponentKeys, trigger, ct).ConfigureAwait(false);

        private async Task<AIProcessCycleResult> RunCycleInternalAsync(
            bool executeCleanup,
            IReadOnlyList<string>? selectedKeys,
            string trigger,
            CancellationToken ct)
        {
            await _cycleLock.WaitAsync(ct).ConfigureAwait(false);
            DateTime startedUtc = DateTime.UtcNow;
            try
            {
                lock (_stateLock)
                {
                    _isScanning = true;
                    _isExecuting = false;
                    _lastMessage = $"Scanning running processes and services ({trigger})...";
                }
                RaiseStatusChanged();

                var plan = await Task.Run(() => Planner.BuildPlan(), ct).ConfigureAwait(false);

                Logger.Log("Scan", "SystemSnapshot", "Completed",
                    $"Scanned {plan.TotalScannedCount} components: {plan.DiscoveredThirdPartyComponents.Count} third-party, {plan.ProtectedComponents.Count} protected, {plan.CleanupCandidates.Count} cleanup candidate(s).",
                    $"Duration={plan.DurationMs}ms; Trigger={trigger}");

                HandleAppSessionTransitionsAndRestore(plan);

                if (executeCleanup && plan.CleanupCandidates.Count > 0)
                {
                    DetectAndNeutralizeSilentRespawns(plan.CleanupCandidates);
                }

                var decisions = new List<PreflightValidationDecision>();
                var outcomes = new List<CleanupExecutionOutcome>();

                if (executeCleanup && plan.CleanupCandidates.Count > 0)
                {
                    var targetCandidates = selectedKeys != null && selectedKeys.Count > 0
                        ? plan.CleanupCandidates
                            .Where(c => selectedKeys.Contains(c.ComponentKey, StringComparer.OrdinalIgnoreCase))
                            .ToList()
                        : plan.CleanupCandidates;

                    if (targetCandidates.Count > 0)
                    {
                        lock (_stateLock)
                        {
                            _isScanning = false;
                            _isExecuting = true;
                            _lastMessage = $"Executing preflight & verified cleanup on {targetCandidates.Count} candidate(s)...";
                        }
                        RaiseStatusChanged();

                        string runId = "AIPK-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                        var execResult = CleanupExecutor.ExecuteCandidates(
                            targetCandidates,
                            runId,
                            requireEngineEnabled: _requireEnableForCleanup);
                        decisions = execResult.Decisions;
                        outcomes = execResult.Outcomes;
                        RecordVerifiedCleanups(targetCandidates, outcomes);
                    }
                }

                int verifiedCount = outcomes.Count(o => o.Verified);
                int blockedCount = outcomes.Count(o => o.Disposition is ComponentDisposition.PreflightBlocked or ComponentDisposition.SkippedDrift);
                int failedCount = outcomes.Count(o => o.Disposition == ComponentDisposition.Failed);
                bool allTargetedBlocked = selectedKeys is { Count: > 0 } && outcomes.Count > 0 && verifiedCount == 0;
                bool cycleSuccess = failedCount == 0 && !allTargetedBlocked;
                DateTime completedUtc = DateTime.UtcNow;
                var cfg = ConfigManager.GetSnapshot();

                string summaryMsg = !executeCleanup
                    ? $"Scan completed: {plan.DiscoveredThirdPartyComponents.Count} third-party discovered, {plan.ProtectedComponents.Count} protected, {plan.CleanupCandidates.Count} cleanup candidate(s)."
                    : outcomes.Count == 0
                        ? $"Scan completed: all {plan.ProtectedComponents.Count} active/protected components preserved; 0 unused cleanup candidates."
                        : $"Cycle completed: {verifiedCount} cleaned & verified, {blockedCount} blocked/skipped, {failedCount} failed.";

                lock (_stateLock)
                {
                    _isScanning = false;
                    _isExecuting = false;
                    _lastScanUtc = completedUtc;
                    _lastScanDurationMs = plan.DurationMs;
                    _lastPlan = plan;
                    if (executeCleanup)
                    {
                        _lastOutcomes = outcomes;
                        _totalCleanedCount += verifiedCount;
                        _lastVerifiedCleanupCount = verifiedCount;
                    }
                    _nextScanUtc = _isMonitoring ? completedUtc.Add(_fixedInterval) : null;
                    _lastMessage = summaryMsg;
                }

                RaiseStatusChanged();
                return new AIProcessCycleResult
                {
                    Success = cycleSuccess,
                    TriggeredBy = trigger,
                    StartedAtUtc = startedUtc,
                    CompletedAtUtc = completedUtc,
                    Plan = plan,
                    PreflightDecisions = decisions,
                    Outcomes = outcomes,
                    CleanedCount = verifiedCount,
                    VerifiedCount = verifiedCount,
                    BlockedCount = blockedCount,
                    FailedCount = failedCount,
                    Message = summaryMsg
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Log("Error", trigger, "Failed", ex.Message);
                lock (_stateLock)
                {
                    _isScanning = false;
                    _isExecuting = false;
                    _lastMessage = $"Scan cycle error: {ex.Message}";
                }
                RaiseStatusChanged();
                return new AIProcessCycleResult
                {
                    Success = false,
                    TriggeredBy = trigger,
                    StartedAtUtc = startedUtc,
                    CompletedAtUtc = DateTime.UtcNow,
                    FailedCount = 1,
                    Message = ex.Message
                };
            }
            finally
            {
                _cycleLock.Release();
            }
        }

        public AIProcessKillerStatusSnapshot GetStatusSnapshot()
        {
            var cfg = ConfigManager.GetSnapshot();
            UnifiedAppSettings? unified = null;
            try { unified = UnifiedSettingsStore.LoadSafe(); } catch { }

            lock (_stateLock)
            {
                bool masterOn = unified?.AiOptimizationEnabled ?? true;
                bool featureOn = unified?.AiFeatures.ProcessKiller ?? cfg.Enabled;
                bool effectiveEnabled = masterOn && featureOn && cfg.Enabled;

                string monState = !masterOn || _isPausedByMaster
                    ? "PausedByMaster"
                    : !effectiveEnabled
                        ? "Disabled"
                        : _isScanning
                            ? "Scanning"
                            : _isExecuting
                                ? "Executing"
                                : _isMonitoring
                                    ? "Monitoring"
                                    : "Ready";

                return new AIProcessKillerStatusSnapshot
                {
                    Enabled = effectiveEnabled,
                    MasterAiEnabled = masterOn,
                    FeatureEnabled = featureOn,
                    StartMonitoringOnLogin = unified?.Policies.ProcessKillerAutoStart ?? cfg.StartMonitoringOnLogin,
                    ScanIntervalMinutes = cfg.ScanIntervalMinutes,
                    MonitoringState = monState,
                    IsMonitoring = _isMonitoring && effectiveEnabled,
                    IsPausedByMaster = !masterOn || _isPausedByMaster,
                    LastScanUtc = _lastScanUtc,
                    NextScanUtc = _nextScanUtc,
                    LastScanDurationMs = _lastScanDurationMs,
                    LastMessage = _lastMessage,
                    HardwareFacts = _lastPlan.HardwareFacts,
                    TotalScannedCount = _lastPlan.TotalScannedCount,
                    DiscoveredThirdPartyCount = _lastPlan.DiscoveredThirdPartyComponents.Count,
                    ProtectedCount = _lastPlan.ProtectedComponents.Count,
                    CandidateCount = _lastPlan.CleanupCandidates.Count,
                    ActiveAppsCount = _lastPlan.ActiveSessions.Count,
                    ActiveSessionsCount = _lastPlan.ActiveSessions.Count,
                    DiscoveredLaunchSourcesCount = _discoveredLaunchSourcesCount,
                    NeutralizedLaunchSourcesCount = _neutralizedLaunchSourcesCount,
                    RollbackAvailableCount = _suppressedLaunchSources.Count + _stoppedServices.Count,
                    TotalCleanedCount = _totalCleanedCount,
                    LastVerifiedCleanupCount = _lastVerifiedCleanupCount,
                    ActiveSessions = _lastPlan.ActiveSessions.ToList(),
                    DiscoveredComponents = _lastPlan.DiscoveredThirdPartyComponents.ToList(),
                    ProtectedComponents = _lastPlan.ProtectedComponents.ToList(),
                    CleanupCandidates = _lastPlan.CleanupCandidates.ToList(),
                    LastCleanupResults = _lastOutcomes.ToList(),
                    Logs = Logger.GetRecentLogs(100)
                };
            }
        }

        private void HandleAppSessionTransitionsAndRestore(AIProcessScanPlan plan)
        {
            var currentMap = plan.ActiveSessions.ToDictionary(s => s.AppId, StringComparer.OrdinalIgnoreCase);
            List<ActiveApplicationSessionRecord> newlyLaunched;
            List<ActiveApplicationSessionRecord> exited;

            lock (_stateLock)
            {
                newlyLaunched = currentMap.Values.Where(s => !_activeSessionMap.ContainsKey(s.AppId)).ToList();
                exited = _activeSessionMap.Values.Where(s => !currentMap.ContainsKey(s.AppId)).ToList();

                _activeSessionMap.Clear();
                foreach (var kvp in currentMap)
                    _activeSessionMap[kvp.Key] = kvp.Value;
            }

            foreach (var launched in newlyLaunched)
            {
                Logger.Log("AppSession", launched.DisplayName, "Launched",
                    $"Application session active; protecting {launched.RequiredProcesses.Count} process(es) and {launched.RequiredServices.Count} service(s).");

                lock (_stateLock)
                {
                    var toClear = _cleanedExeHistory
                        .Where(kvp =>
                            (!string.IsNullOrWhiteSpace(launched.InstallDirectory) &&
                             kvp.Value.ExecutablePath.StartsWith(launched.InstallDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
                            kvp.Value.AppName.Equals(launched.DisplayName, StringComparison.OrdinalIgnoreCase))
                        .Select(kvp => kvp.Key)
                        .ToList();
                    foreach (var k in toClear) _cleanedExeHistory.Remove(k);
                }

                RestoreForActiveApplication(launched);
            }

            foreach (var gone in exited)
            {
                Logger.Log("AppSession", gone.DisplayName, "Exited",
                    "Application exited; eligible non-shared idle background components may be cleaned while shared/service dependencies remain protected.");
            }
        }

        private void RestoreForActiveApplication(ActiveApplicationSessionRecord app)
        {
            List<(string AppName, string InstallDir, LaunchSourceSuppressionRecord Record)> matchingSources;
            List<(string AppName, string ServiceName)> matchingServices;

            lock (_stateLock)
            {
                matchingSources = _suppressedLaunchSources.Where(x =>
                    x.AppName.Equals(app.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(app.InstallDirectory) &&
                     x.Record.ExecutablePath.StartsWith(app.InstallDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
                matchingServices = _stoppedServices.Where(x =>
                    x.AppName.Equals(app.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                    app.RequiredServices.Contains(x.ServiceName, StringComparer.OrdinalIgnoreCase)).ToList();
            }

            foreach (var item in matchingSources)
            {
                if (_systemControl.RestoreLaunchSource(item.Record, out string nativeStatus))
                {
                    lock (_stateLock) { _suppressedLaunchSources.Remove(item); }
                    Logger.Log("Restore", item.Record.EntryName, "RestoredOnLaunch",
                        $"Restored launch source for active application '{app.DisplayName}'.", nativeStatus);
                }
                else
                {
                    Logger.Log("Restore", item.Record.EntryName, "Failed",
                        $"Failed to restore launch source for '{app.DisplayName}'.", nativeStatus);
                }
            }

            foreach (var svc in matchingServices)
            {
                if (_systemControl.StartService(svc.ServiceName, out string nativeStatus))
                {
                    lock (_stateLock) { _stoppedServices.Remove(svc); }
                    Logger.Log("Restore", svc.ServiceName, "RestoredOnLaunch",
                        $"Restarted required service '{svc.ServiceName}' for active application '{app.DisplayName}'.", nativeStatus);
                }
                else
                {
                    Logger.Log("Restore", svc.ServiceName, "Failed",
                        $"Failed to restart service '{svc.ServiceName}' for '{app.DisplayName}'.", nativeStatus);
                }
            }
        }

        private void DetectAndNeutralizeSilentRespawns(IReadOnlyList<CleanupCandidateRecord> candidates)
        {
            foreach (var cand in candidates)
            {
                if (cand.Kind != ComponentKind.Process || string.IsNullOrWhiteSpace(cand.ExecutablePath))
                    continue;

                bool wasRecentlyCleaned;
                lock (_stateLock)
                {
                    wasRecentlyCleaned = _cleanedExeHistory.ContainsKey(cand.ExecutablePath);
                }

                if (!wasRecentlyCleaned) continue;

                Logger.Log("RespawnGuard", cand.Name, "RespawnDetected",
                    $"Background component '{cand.Name}' silently restarted while owning app '{cand.OwningApplication}' remains closed.",
                    cand.ExecutablePath);

                var suppressed = _systemControl.SuppressThirdPartyLaunchSources(cand.ExecutablePath, out _);
                if (suppressed.Count > 0)
                {
                    lock (_stateLock)
                    {
                        _discoveredLaunchSourcesCount += suppressed.Count;
                        foreach (var rec in suppressed)
                        {
                            if (!_suppressedLaunchSources.Any(x =>
                                x.Record.Location.Equals(rec.Location, StringComparison.OrdinalIgnoreCase) &&
                                x.Record.EntryName.Equals(rec.EntryName, StringComparison.OrdinalIgnoreCase)))
                            {
                                _suppressedLaunchSources.Add((cand.OwningApplication, Path.GetDirectoryName(cand.ExecutablePath) ?? string.Empty, rec));
                                _neutralizedLaunchSourcesCount++;
                            }
                        }
                    }
                    Logger.Log("RespawnGuard", cand.Name, "LaunchSourceNeutralized",
                        $"Neutralized {suppressed.Count} third-party startup/respawn trigger(s) for '{cand.Name}' with rollback backup.",
                        cand.ExecutablePath);
                }
            }
        }

        private void RecordVerifiedCleanups(
            IReadOnlyList<CleanupCandidateRecord> targetCandidates,
            IReadOnlyList<CleanupExecutionOutcome> outcomes)
        {
            var byKey = targetCandidates.ToDictionary(c => c.ComponentKey, StringComparer.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                foreach (var o in outcomes)
                {
                    if (!o.Verified || !byKey.TryGetValue(o.ComponentKey, out var cand))
                        continue;

                    if (cand.Kind == ComponentKind.Process && !string.IsNullOrWhiteSpace(cand.ExecutablePath))
                    {
                        _cleanedExeHistory[cand.ExecutablePath] = (cand.OwningApplication, cand.ExecutablePath, DateTime.UtcNow);
                    }
                    else if (cand.Kind == ComponentKind.Service && !string.IsNullOrWhiteSpace(cand.ServiceName))
                    {
                        if (!_stoppedServices.Any(s => s.ServiceName.Equals(cand.ServiceName, StringComparison.OrdinalIgnoreCase)))
                        {
                            _stoppedServices.Add((cand.OwningApplication, cand.ServiceName));
                        }
                    }
                }
            }
        }

        public Task<(bool Success, int RestoredCount, int FailedCount, string Message)> RestoreAllAsync(string trigger = "RestoreAll")
        {
            return Task.Run(() =>
            {
                List<(string AppName, string InstallDir, LaunchSourceSuppressionRecord Record)> sources;
                List<(string AppName, string ServiceName)> services;
                lock (_stateLock)
                {
                    sources = _suppressedLaunchSources.ToList();
                    services = _stoppedServices.ToList();
                }

                int restored = 0;
                int failed = 0;

                foreach (var item in sources)
                {
                    if (_systemControl.RestoreLaunchSource(item.Record, out string nativeStatus))
                    {
                        lock (_stateLock) { _suppressedLaunchSources.Remove(item); }
                        restored++;
                        Logger.Log("Restore", item.Record.EntryName, "Restored",
                            $"Restored launch source ({trigger}).", nativeStatus);
                    }
                    else
                    {
                        failed++;
                        Logger.Log("Restore", item.Record.EntryName, "Failed",
                            $"Failed to restore launch source ({trigger}).", nativeStatus);
                    }
                }

                foreach (var svc in services)
                {
                    if (_systemControl.StartService(svc.ServiceName, out string nativeStatus))
                    {
                        lock (_stateLock) { _stoppedServices.Remove(svc); }
                        restored++;
                        Logger.Log("Restore", svc.ServiceName, "Restored",
                            $"Started service '{svc.ServiceName}' ({trigger}).", nativeStatus);
                    }
                    else
                    {
                        failed++;
                        Logger.Log("Restore", svc.ServiceName, "Failed",
                            $"Failed to start service '{svc.ServiceName}' ({trigger}).", nativeStatus);
                    }
                }

                string msg = (restored == 0 && failed == 0)
                    ? "All monitored components are already in their restored state."
                    : $"Restore completed: {restored} restored, {failed} failed.";
                RaiseStatusChanged();
                return (failed == 0, restored, failed, msg);
            });
        }

        private async Task MonitoringLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var cfg = ConfigManager.GetSnapshot();
                    if (!ConfigManager.IsEffectiveMonitoringEnabled())
                    {
                        StopMonitoring();
                        return;
                    }

                    DateTime due;
                    lock (_stateLock)
                    {
                        due = _nextScanUtc ?? DateTime.UtcNow.Add(_fixedInterval);
                    }

                    TimeSpan delay = due - DateTime.UtcNow;
                    if (delay > TimeSpan.FromMilliseconds(50))
                    {
                        await WaitWakeOrTimeoutAsync(delay, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested) break;
                        continue;
                    }

                    await RunCycleAsync(cfg.ExecuteCleanupOnScheduledScan, "ScheduledInterval", null, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Log("MonitorLoop", "Tick", "Error", ex.Message);
                    lock (_stateLock)
                    {
                        if (_isMonitoring)
                        {
                            _nextScanUtc = DateTime.UtcNow.Add(_fixedInterval);
                        }
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
            }
        }

        private async Task WaitWakeOrTimeoutAsync(TimeSpan timeout, CancellationToken ct)
        {
            int ms = (int)Math.Clamp(timeout.TotalMilliseconds, 50, 30000);
            try
            {
                await _wakeSignal.WaitAsync(ms, ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
        }

        private void RecalculateNextScan()
        {
            lock (_stateLock)
            {
                if (_isMonitoring)
                {
                    DateTime baseTime = _lastScanUtc ?? DateTime.UtcNow;
                    _nextScanUtc = baseTime.Add(_fixedInterval);
                }
            }
        }

        private void RaiseStatusChanged()
        {
            try
            {
                StatusChanged?.Invoke(GetStatusSnapshot());
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopMonitoring();
            _cycleLock.Dispose();
            _wakeSignal.Dispose();
        }
    }
}
