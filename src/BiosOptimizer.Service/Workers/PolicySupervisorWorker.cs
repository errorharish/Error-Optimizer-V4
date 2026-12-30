#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service.Workers;

/// <summary>
/// Executes enabled Master Startup controls (AI Optimization -> Process Killer + Power Plan + Workload Optimization;
/// Auto Optimization -> scheduled startup cycle) on Windows service startup and user sign-in/unlock events,
/// and periodically purges expired audit logs in <c>%ProgramData%\ErrorOptimizer\logs</c>.
/// </summary>
public sealed class PolicySupervisorWorker : BackgroundService
{
    private readonly ILogger<PolicySupervisorWorker> _logger;
    private readonly ILicensingService? _licensingService;
    private static readonly SemaphoreSlim _startupWakeSignal = new(0, int.MaxValue);
    private static PolicySupervisorWorker? _activeInstance;
    private volatile string? _pendingTrigger;
    private int _legacyRecoveryExecuted;
    private int _startupPoliciesExecuted;

    public PolicySupervisorWorker(ILogger<PolicySupervisorWorker> logger, ILicensingService? licensingService = null)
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
        if (snapshot.IsLicensed &&
            snapshot.Status == LicenseActivationStatus.Active &&
            Volatile.Read(ref _startupPoliciesExecuted) == 0)
        {
            SignalStartupExecutionTrigger("LicenseActivated");
        }
    }

    public static bool SignalStartupExecutionTrigger(string trigger)
    {
        var inst = _activeInstance;
        if (inst == null) return false;
        inst._pendingTrigger = string.IsNullOrWhiteSpace(trigger) ? "WindowsSignIn" : trigger.Trim();
        try
        {
            if (_startupWakeSignal.CurrentCount == 0)
                _startupWakeSignal.Release();
        }
        catch { }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _activeInstance = this;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken).ConfigureAwait(false);
            if (IsLicenseActive())
            {
                await ApplyStartupPoliciesAsync("WindowsStartup", stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PolicySupervisor startup pass failed");
            AuditLogManager.Write("PolicySupervisor", "StartupPolicies", "Warning", ex.Message);
        }

        DateTime lastLogSweepUtc = DateTime.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool signaled = await _startupWakeSignal.WaitAsync(TimeSpan.FromHours(6), stoppingToken).ConfigureAwait(false);
                if (stoppingToken.IsCancellationRequested)
                    break;

                if (signaled)
                {
                    string trigger = Interlocked.Exchange(ref _pendingTrigger, null) ?? "WindowsSignIn";
                    await ApplyStartupPoliciesAsync(trigger, stoppingToken).ConfigureAwait(false);
                }

                if (DateTime.UtcNow - lastLogSweepUtc >= TimeSpan.FromHours(6))
                {
                    lastLogSweepUtc = DateTime.UtcNow;
                    var settings = UnifiedSettingsStore.LoadSafe();
                    int purged = AuditLogManager.PurgeExpiredLogs(settings.LogRetentionDays);
                    if (purged > 0)
                    {
                        AuditLogManager.Write("AuditLog", "PurgeExpiredLogs", "OK",
                            $"Purged {purged} expired log file(s) older than {settings.LogRetentionDays} days.", detailedOnly: true);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PolicySupervisor periodic sweep failed");
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task ApplyStartupPoliciesAsync(string triggerSource, CancellationToken ct)
    {
        if (!IsLicenseActive())
            return;

        if (Interlocked.Exchange(ref _legacyRecoveryExecuted, 1) == 0)
        {
            try
            {
                var recoveryReport = new V4RollbackEngine().RecoverLegacyHarmfulSettings();
                if (recoveryReport.RestoredCount > 0 || recoveryReport.FailedCount > 0)
                {
                    AuditLogManager.Write("PolicySupervisor", "LegacyHarmfulSettingRecovery",
                        recoveryReport.FailedCount == 0 ? "Restored" : "Partial",
                        $"Batch={recoveryReport.RecoveryBatchId}, Restored={recoveryReport.RestoredCount}, AlreadyCorrect={recoveryReport.AlreadyCorrectCount}, SkippedUnknown={recoveryReport.SkippedUnknownOriginalCount}, Unsupported={recoveryReport.UnsupportedCount}, Failed={recoveryReport.FailedCount}");
                }
            }
            catch (Exception rx)
            {
                _logger.LogWarning(rx, "Legacy harmful setting recovery sweep failed during startup");
            }
        }

        var settings = UnifiedSettingsStore.LoadSafe();
        WorkloadOptimizationEngine.Instance.LoadConfiguration();
        WorkloadOptimizationEngine.Instance.BuildInstalledInventory();

        var report = await StartupMasterExecutionOrchestrator.Instance
            .TriggerStartupCycleAsync(triggerSource, forceExecute: false, managePowerPlan: true, ct: ct)
            .ConfigureAwait(false);

        Interlocked.Exchange(ref _startupPoliciesExecuted, 1);

        if (report.TotalFailed > 0)
        {
            _logger.LogWarning(
                "PolicySupervisor startup master workflow ({Trigger}) finished with failures: Status={Status}, Executed={Executed}, Failed={Failed}",
                triggerSource, report.OverallStatus, report.TotalExecuted, report.TotalFailed);
        }
        else if (!settings.AiEnabled && !settings.AutoOptimizationEnabled)
        {
            AuditLogManager.Write("PolicySupervisor", "MasterStartup", "Paused",
                "Both AI Optimization and Auto Optimization master switches are disabled.");
        }
    }

    public override void Dispose()
    {
        if (_licensingService != null)
            _licensingService.StateChanged -= OnLicenseStateChanged;
        base.Dispose();
    }
}
