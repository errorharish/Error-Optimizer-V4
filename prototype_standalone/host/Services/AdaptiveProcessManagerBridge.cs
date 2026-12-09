#nullable enable
using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using BiosOptimizer.Core.V4.AdaptiveProcess;

namespace ErrorOptimizerPrototypeHost.Services
{
    /// <summary>
    /// WebView2 RPC bridge connecting the frontend AI Optimization interface
    /// to the backend AdaptiveProcessManager engine.
    /// </summary>
    public class AdaptiveProcessManagerBridge : IDisposable
    {
        private readonly Window _ownerWindow;
        private readonly Action<string> _postJson;
        private readonly AdaptiveProcessManager _manager;

        public AdaptiveProcessManagerBridge(Window ownerWindow, Action<string> postJson)
        {
            _ownerWindow = ownerWindow;
            _postJson = postJson;
            _manager = AdaptiveProcessManager.Instance;

            _manager.StatusChanged += BroadcastStatusUpdate;
        }

        public void Start()
        {
            _manager.Start();
        }

        public void Stop()
        {
            _manager.Stop();
        }

        public async Task<AdaptiveProcessManagerStatus> GetStatusAsync()
        {
            var status = await _manager.GetStatusAsync().ConfigureAwait(false);
            bool isServiceActive = HostBackgroundSupervisor.IsServiceActiveOrTransitioning();
            status.HostMode = isServiceActive ? "Windows Service (Online)" : "Standalone Background Host";
            status.IsBackgroundEngineRunning = status.IsBackgroundEngineRunning && status.IsEnabled && isServiceActive;
            return status;
        }

        public AdaptiveProcessManagerStatus GetStatus() =>
            GetStatusAsync().GetAwaiter().GetResult();

        public async Task<AdaptiveProcessManagerStatus> ScanAndRefreshAsync()
        {
            return await _manager.ScanAndRefreshAsync().ConfigureAwait(false);
        }

        public bool IsEnabled => _manager.IsEnabled;

        public void SetManualSessionOverride(bool active)
        {
            _manager.SetManualSessionOverride(active);
        }

        public void SetEnabled(bool enabled)
        {
            _manager.SetEnabled(enabled);
        }

        public void SetRuntimePausedByMaster(bool paused)
        {
            _manager.SetRuntimePausedByMaster(paused);
        }

        public void SetAutoActivation(bool enabled)
        {
            _manager.SetAutoActivation(enabled);
        }

        public void SetAutoCleanup(bool enabled)
        {
            _manager.SetAutoCleanup(enabled);
        }

        public void SetStrictAllowlistMode(bool enabled)
        {
            _manager.SetStrictAllowlistMode(enabled);
        }

        public void SetConditionAwareLifecycle(bool enabled)
        {
            _manager.SetConditionAwareLifecycle(enabled);
        }

        public void SetKeepHardwareProfilesActive(bool enabled)
        {
            _manager.SetKeepHardwareProfilesActive(enabled);
        }

        public void SetAutonomousMode(string modeStr)
        {
            if (Enum.TryParse<AutonomousOperationMode>(modeStr, true, out var mode))
            {
                _manager.SetAutonomousMode(mode);
            }
        }

        public void SetFeatureActive(string featureName, bool active)
        {
            _manager.SetFeatureActive(featureName, active);
        }

        public void SetGracePeriod(int seconds)
        {
            _manager.SetGracePeriodSeconds(seconds);
        }

        public void SetAutoScanEnabled(bool enabled)
        {
            _manager.SetAutoScanEnabled(enabled);
        }

        public void SetScanIntervalMinutes(int minutes)
        {
            _manager.SetScanIntervalMinutes(minutes);
        }

        public void SetApplicationExcluded(string appId, bool excluded)
        {
            _manager.SetApplicationExcluded(appId, excluded);
        }

        public async Task<(int Activated, System.Collections.Generic.List<string> Messages)> ActivateAppAsync(string appId)
        {
            return await _manager.ActivateApplicationComponentsAsync(appId).ConfigureAwait(false);
        }

        public async Task<(int Cleaned, System.Collections.Generic.List<string> Messages)> CleanupAppAsync(string appId)
        {
            return await _manager.CleanupApplicationComponentsAsync(appId).ConfigureAwait(false);
        }

        public async Task<(int Total, int Restored, System.Collections.Generic.List<string> Messages)> RestoreAllAsync()
        {
            return await _manager.RestoreAllConfigurationsAsync().ConfigureAwait(false);
        }

        public async Task<(int Deactivated, System.Collections.Generic.List<string> Messages)> EnforceDefaultInactiveAsync()
        {
            return await _manager.EnforceDefaultInactivePolicyAsync().ConfigureAwait(false);
        }

        public async Task<(System.Collections.Generic.List<ProcessExecutionVerdict> Verdicts, int TerminatedCount, System.Collections.Generic.List<string> Messages)> EnforceAllowlistAsync()
        {
            return await _manager.EnforceAllowlistOnlyExecutionAsync().ConfigureAwait(false);
        }

        public async Task<AppLaunchResult> LaunchAppWithDependenciesAsync(string appId, string? arguments = null)
        {
            return await _manager.LaunchApplicationWithDependenciesAsync(appId, arguments).ConfigureAwait(false);
        }

        public async Task<(bool Success, string Message)> RunMaintenanceAsync(string appId, string componentName)
        {
            return await _manager.RunApplicationMaintenanceAsync(appId, componentName).ConfigureAwait(false);
        }

        public PersistentModeExplanation ExplainPersistentMode(string appId)
        {
            return _manager.ExplainPersistentMode(appId);
        }

        public async Task<(bool Success, string Message, System.Collections.Generic.List<string> AffectedComponents)> ApprovePersistentModeAsync(string appId, string userReason = "User approved peripheral background execution")
        {
            return await _manager.ApprovePersistentModeAsync(appId, userReason).ConfigureAwait(false);
        }

        public async Task<(bool Success, string Message, System.Collections.Generic.List<string> AffectedComponents)> RevokePersistentModeAsync(string appId, string userReason = "User revoked peripheral background execution")
        {
            return await _manager.RevokePersistentModeAsync(appId, userReason).ConfigureAwait(false);
        }

        public async Task<ProcessIntelligenceSnapshot> GetProcessIntelligenceSnapshotAsync()
        {
            return await _manager.GetProcessIntelligenceSnapshotAsync().ConfigureAwait(false);
        }

        public SessionTrackerView SessionTracker => _manager.SessionTracker;
        public LifecycleAuditLogger AuditLogger => _manager.AuditLogger;

        public PipelineExecutionSummary? LastExecutionSummary => _manager.LastExecutionSummary;

        public async Task<(int DeactivatedServices, int TerminatedProcesses, int RetainedHardware, System.Collections.Generic.List<string> Messages)> EnforceUniversalThirdPartyLifecycleAsync()
        {
            return await _manager.EnforceUniversalThirdPartyLifecycleAsync().ConfigureAwait(false);
        }

        public async Task<(bool Success, string Message)> ExplicitUserStopComponentAsync(string appId, string componentName, string reason = "Explicit user termination")
        {
            return await _manager.ExplicitUserStopComponentAsync(appId, componentName, reason).ConfigureAwait(false);
        }

        public async Task<(bool Success, string OperationId, string TargetId, string CanonicalCategory, string FinalState, string ErrorCode, string ReadBackResult, bool RequiresAdmin, bool RollbackAvailable, string Message)> GovernStartupTargetAsync(
            string targetId,
            bool disable,
            string reason = "Third-party startup governance")
        {
            return await _manager.GovernStartupTargetAsync(targetId, disable, reason).ConfigureAwait(false);
        }

        private void BroadcastStatusUpdate()
        {
            try
            {
                var status = _manager.GetStatus();
                var payload = JsonSerializer.Serialize(new
                {
                    type = "event",
                    @event = "ai-process-killer:status-changed",
                    status
                });
                _postJson(payload);
            }
            catch { }
        }

        public void Dispose()
        {
            _manager.StatusChanged -= BroadcastStatusUpdate;
        }
    }
}
