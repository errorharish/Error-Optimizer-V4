#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AIProcessKiller;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service.Workers;

/// <summary>
/// Always-on Windows Background Service worker coordinating AIProcessKillerEngine.
/// Responds to license changes, UnifiedSettingsStore updates, and sign-in notifications without scan races.
/// </summary>
public sealed class AdaptiveProcessWorker : BackgroundService
{
    private static volatile AdaptiveProcessWorker? _activeInstance;

    private readonly ILogger<AdaptiveProcessWorker> _logger;
    private readonly ILicensingService? _licensingService;
    private readonly AIProcessKillerEngine _engine = AIProcessKillerEngine.Instance;

    public AdaptiveProcessWorker(ILogger<AdaptiveProcessWorker> logger, ILicensingService? licensingService = null)
    {
        _logger = logger;
        _licensingService = licensingService;
        if (_licensingService != null)
            _licensingService.StateChanged += OnLicenseStateChanged;
        _activeInstance = this;
    }

    private bool IsLicenseActive() =>
        _licensingService != null &&
        _licensingService.CurrentState is { IsLicensed: true, Status: LicenseActivationStatus.Active };

    private void OnLicenseStateChanged(object? sender, LicenseStateSnapshot snapshot)
    {
        ReconcileWithSettings("LicenseStateChanged");
    }

    public static bool SignalSessionSignIn(string trigger = "WindowsSignIn")
    {
        var inst = _activeInstance;
        if (inst == null) return false;
        inst.ReconcileWithSettings(trigger);
        return true;
    }

    private void ReconcileWithSettings(string trigger)
    {
        try
        {
            var settings = UnifiedSettingsStore.LoadSafe();
            _engine.ConfigManager.SyncFromUnifiedSettings(settings);
            if (!IsLicenseActive() || !settings.AiOptimizationEnabled || !settings.AiFeatures.ProcessKiller)
            {
                _engine.SetMasterPaused(true);
                return;
            }

            _engine.SetMasterPaused(false);
            bool manualOrPolicyActivation =
                trigger.Equals("ManualActivation", StringComparison.OrdinalIgnoreCase) ||
                trigger.Equals("PolicySync", StringComparison.OrdinalIgnoreCase);

            if (manualOrPolicyActivation && _engine.ConfigManager.IsEffectiveMonitoringEnabled())
            {
                _engine.StartMonitoring();
            }
            else if (_engine.StartupManager.ShouldStartMonitoringOnBoot(settings, isLicenseActive: true))
            {
                _engine.StartMonitoring();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _engine.StartupManager.EnsureStartupMonitoringAsync(
                            (trg, ct) => _engine.RunCycleAsync(executeCleanup: true, trigger: trg, ct: ct),
                            settings,
                            isLicenseActive: true,
                            trigger: trigger).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "AdaptiveProcessWorker startup monitoring warning ({Trigger})", trigger);
                    }
                });
            }
            else if (!_engine.ConfigManager.IsEffectiveMonitoringEnabled())
            {
                _engine.StopMonitoring();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AdaptiveProcessWorker reconcile warning ({Trigger})", trigger);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AdaptiveProcessWorker starting modular AI Process Killer V4 service host...");
        UnifiedSettingsStore.SettingsChanged += OnSettingsChanged;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            ReconcileWithSettings("WindowsServiceStartup");

            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            UnifiedSettingsStore.SettingsChanged -= OnSettingsChanged;
            if (_licensingService != null)
                _licensingService.StateChanged -= OnLicenseStateChanged;
            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;
            _engine.StopMonitoring();
        }
    }

    private void OnSettingsChanged(UnifiedAppSettings next) => ReconcileWithSettings("UnifiedSettingsChanged");
}
