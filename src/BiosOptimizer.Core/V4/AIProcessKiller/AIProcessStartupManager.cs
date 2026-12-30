#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    /// <summary>
    /// Coordinates reliable Windows startup / sign-in monitoring initialization for AI Process Killer.
    /// Ensures startup eligibility obeys licensing, Master AI Optimization, Process Killer sub-feature,
    /// and user startup policy without starting duplicate monitoring loops.
    /// </summary>
    public sealed class AIProcessStartupManager
    {
        private readonly AIProcessConfigManager _configManager;
        private readonly AIProcessOptimizationLogger _logger;
        private int _startupInitialized;

        public AIProcessStartupManager(
            AIProcessConfigManager configManager,
            AIProcessOptimizationLogger logger)
        {
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public bool ShouldStartMonitoringOnBoot(UnifiedAppSettings settings, bool isLicenseActive)
        {
            if (settings == null || !isLicenseActive) return false;
            if (!BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.IsApplicationStartupGateOpen(settings))
                return false;
            var cfg = _configManager.GetSnapshot();
            return settings.AiOptimizationEnabled &&
                   settings.AiFeatures.ProcessKiller &&
                   cfg.Enabled &&
                   (settings.Policies.ProcessKillerAutoStart || cfg.StartMonitoringOnLogin);
        }

        public async Task<bool> EnsureStartupMonitoringAsync(
            Func<string, CancellationToken, Task<AIProcessCycleResult>> triggerScanAsync,
            UnifiedAppSettings settings,
            bool isLicenseActive,
            string trigger,
            CancellationToken ct = default)
        {
            if (!ShouldStartMonitoringOnBoot(settings, isLicenseActive))
            {
                _logger.Log("Startup", "AIProcessKiller", "Standby",
                    !isLicenseActive
                        ? "Startup monitoring deferred: active license required."
                        : "Startup monitoring standing by per Master AI / Process Killer / Startup policy.");
                return false;
            }

            if (Interlocked.CompareExchange(ref _startupInitialized, 1, 0) != 0)
            {
                _logger.Log("Startup", "AIProcessKiller", "Deduplicated",
                    $"Startup trigger '{trigger}' ignored; monitoring already active for this boot session.");
                return true;
            }

            _logger.Log("Startup", "AIProcessKiller", "Starting",
                $"Initializing startup process monitoring ({trigger}) at {_configManager.GetSnapshot().ScanIntervalMinutes}m interval.");
            try
            {
                await triggerScanAsync($"Startup:{trigger}", ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                Interlocked.Exchange(ref _startupInitialized, 0);
                throw;
            }
        }

        public void ResetStartupLatch() => Interlocked.Exchange(ref _startupInitialized, 0);
    }
}
