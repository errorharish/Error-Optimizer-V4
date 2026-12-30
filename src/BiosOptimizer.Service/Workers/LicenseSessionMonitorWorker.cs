#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BiosOptimizer.Service.Workers
{
    /// <summary>
    /// Coordinates application-lifetime PWF Auth licensing initialization, heartbeat monitoring,
    /// and graceful shutdown inside the unified in-process backend host.
    /// </summary>
    public sealed class LicenseSessionMonitorWorker : BackgroundService
    {
        private readonly ILicensingService _licensingService;
        private readonly ILogger<LicenseSessionMonitorWorker> _logger;
        private readonly InProcessBackend _backend;

        public LicenseSessionMonitorWorker(
            ILicensingService licensingService,
            ILogger<LicenseSessionMonitorWorker> logger)
            : this(licensingService, logger, InProcessBackend.Instance)
        {
        }

        internal LicenseSessionMonitorWorker(
            ILicensingService licensingService,
            ILogger<LicenseSessionMonitorWorker> logger,
            InProcessBackend backend)
        {
            _licensingService = licensingService ?? throw new ArgumentNullException(nameof(licensingService));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _backend = backend ?? InProcessBackend.Instance;
            _licensingService.StateChanged += OnLicenseStateChanged;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                var init = await _licensingService.InitializeAsync(stoppingToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Licensing initialized: Status={Status}, IsLicensed={IsLicensed}",
                    init.Status,
                    init.Snapshot?.IsLicensed ?? false);
                _backend.SignalInitialLicenseChecked(init.Snapshot ?? _licensingService.CurrentState);
                _ = LicenseRevocationRecoveryCoordinator.Instance.HandleLicenseStateChangedAsync(
                    init.Snapshot ?? _licensingService.CurrentState,
                    stoppingToken);

                // On cold Windows boot, network/DNS may not be ready immediately after sign-in.
                // Retry transient network failures with bounded backoff while a saved key exists
                // so startup Auto/AI Optimization resumes automatically once connectivity stabilizes.
                int[] retryDelaysSec = { 5, 10, 20, 30, 60 };
                foreach (int delaySec in retryDelaysSec)
                {
                    var cur = _licensingService.CurrentState;
                    if (stoppingToken.IsCancellationRequested ||
                        (cur.IsLicensed && cur.Status == LicenseActivationStatus.Active) ||
                        !cur.HasSavedKey ||
                        cur.Status != LicenseActivationStatus.NetworkError)
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(delaySec), stoppingToken).ConfigureAwait(false);
                    init = await _licensingService.InitializeAsync(stoppingToken).ConfigureAwait(false);
                    _logger.LogInformation(
                        "Licensing boot retry completed: Status={Status}, IsLicensed={IsLicensed}",
                        init.Status,
                        init.Snapshot?.IsLicensed ?? false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                var cur = _licensingService.CurrentState;
                _backend.SignalInitialLicenseChecked(cur.Status == LicenseActivationStatus.Validating
                    ? new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.Unactivated,
                        IsLicensed = false,
                        HasSavedKey = cur.HasSavedKey,
                        FailureReason = "License validation was cancelled."
                    }
                    : cur);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Licensing startup check completed with non-fatal error.");
                var cur = _licensingService.CurrentState;
                _backend.SignalInitialLicenseChecked(cur.Status == LicenseActivationStatus.Validating || cur.IsLicensed
                    ? new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.NetworkError,
                        IsLicensed = false,
                        HasSavedKey = cur.HasSavedKey,
                        FailureReason = ex.Message
                    }
                    : cur);
            }

            // Controlled periodic PWF Auth ecosystem synchronization (app info, slides, remote texts, entitlements)
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken).ConfigureAwait(false);
                    await _licensingService.RefreshEcosystemAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Periodic PWF Auth ecosystem refresh skipped due to transient error.");
                }
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            try { _licensingService.StateChanged -= OnLicenseStateChanged; } catch { }
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
            try { _licensingService.Dispose(); } catch { }
        }

        private void OnLicenseStateChanged(object? sender, LicenseStateSnapshot snapshot)
        {
            // Log status transitions only; never log raw license keys or secrets.
            _logger.LogInformation(
                "License state changed: Status={Status}, HeartbeatActive={HeartbeatActive}, Reason={Reason}",
                snapshot.Status,
                snapshot.HeartbeatActive,
                snapshot.FailureReason);

            _ = Task.Run(async () =>
            {
                try
                {
                    await LicenseRevocationRecoveryCoordinator.Instance
                        .HandleLicenseStateChangedAsync(snapshot)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "License revocation recovery handler failed.");
                }
            });
        }
    }
}
