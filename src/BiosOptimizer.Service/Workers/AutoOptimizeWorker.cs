#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service.Workers;

/// <summary>
/// Headless background maintenance scheduler executing Auto Optimize jobs independently of UI lifetime.
/// Honors <c>startupPolicy</c> (<c>after-delay</c> = 2 min), custom 1–1440 minute intervals, pause/resume,
/// and <c>AI_POLICIES.autoOptimize</c> resume-after-boot setting.
/// </summary>
public sealed class AutoOptimizeWorker : BackgroundService
{
    private readonly ILogger<AutoOptimizeWorker> _logger;
    private readonly ILicensingService? _licensingService;
    private int _bootEvaluatedWhileLicensed;

    public AutoOptimizeWorker(ILogger<AutoOptimizeWorker> logger, ILicensingService? licensingService = null)
    {
        _logger = logger;
        _licensingService = licensingService;
        if (_licensingService != null)
            _licensingService.StateChanged += OnLicenseStateChanged;
    }

    private bool IsLicenseActive() =>
        _licensingService != null &&
        _licensingService.CurrentState is { IsLicensed: true, Status: LicenseActivationStatus.Active };

    private void OnLicenseStateChanged(object? sender, LicenseStateSnapshot snapshot)
    {
        AutoOptimizeEngine.Instance.SignalScheduleChanged();
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (IsLicenseActive())
            {
                var settings = UnifiedSettingsStore.LoadSafe();
                AutoOptimizeEngine.Instance.EvaluateBootAndRecoverRuntime(settings);
                Interlocked.Exchange(ref _bootEvaluatedWhileLicensed, 1);
                AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: true);
            }
            else
            {
                AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service (Awaiting License)", active: false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AutoOptimizeWorker initial startup registration failed");
            AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: IsLicenseActive(), ex.Message);
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {

        TimeSpan nextWait = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await AutoOptimizeEngine.Instance
                    .WaitForScheduleChangeAsync(nextWait, stoppingToken)
                    .ConfigureAwait(false);

                if (stoppingToken.IsCancellationRequested)
                    break;

                if (!IsLicenseActive())
                {
                    AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("Awaiting License", active: false);
                    nextWait = TimeSpan.FromSeconds(60);
                    continue;
                }

                var settings = UnifiedSettingsStore.LoadSafe();
                if (Interlocked.Exchange(ref _bootEvaluatedWhileLicensed, 1) == 0)
                {
                    AutoOptimizeEngine.Instance.EvaluateBootAndRecoverRuntime(settings);
                }
                AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: true);

                var rt = AutoOptimizeEngine.Instance.LoadRuntime();
                bool startupGateOpen = BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.IsApplicationStartupGateOpen(settings);
                if (!settings.AutoOptimizationEnabled || (!startupGateOpen && !rt.AppOpen))
                {
                    nextWait = TimeSpan.FromSeconds(60);
                    continue;
                }

                if (!AutoOptimizeEngine.Instance.TrySelectDueScheduledRun(settings, out string trigger, out var tasks))
                {
                    DateTime? nextRun = rt.NextRunUtc;
                    if (nextRun.HasValue)
                    {
                        TimeSpan untilNext = nextRun.Value - DateTime.UtcNow;
                        nextWait = untilNext <= TimeSpan.FromSeconds(10)
                            ? TimeSpan.FromSeconds(2)
                            : (untilNext < TimeSpan.FromSeconds(30) ? untilNext : TimeSpan.FromSeconds(30));
                    }
                    else
                    {
                        nextWait = TimeSpan.FromSeconds(30);
                    }
                    continue;
                }

                nextWait = TimeSpan.FromSeconds(2);
                await AutoOptimizeEngine.Instance
                    .ExecuteAsync(trigger, tasks, manualRecycleConfirmed: false, externalCt: stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AutoOptimizeWorker tick failed");
                AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: true, ex.Message);
            }
        }

        try
        {
            AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("Stopped", active: false);
        }
        catch { }
    }

    public override void Dispose()
    {
        if (_licensingService != null)
            _licensingService.StateChanged -= OnLicenseStateChanged;
        base.Dispose();
    }
}
