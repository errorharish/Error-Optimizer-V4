#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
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

    public AutoOptimizeWorker(ILogger<AutoOptimizeWorker> logger)
    {
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = UnifiedSettingsStore.LoadSafe();
            AutoOptimizeEngine.Instance.EvaluateBootAndRecoverRuntime(settings);
            AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AutoOptimizeWorker initial startup registration failed");
            AutoOptimizeEngine.Instance.RecordSchedulerHeartbeat("BiosOptimizer.Service", active: true, ex.Message);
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

                var settings = UnifiedSettingsStore.LoadSafe();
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
}
