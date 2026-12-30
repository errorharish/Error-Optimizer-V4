using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service
{
    /// <summary>
    /// Hosts the former Windows Service workloads inside the desktop application process.
    /// Requests are routed through the same <see cref="NamedPipeServer"/> handlers and
    /// authorization policy as before; no pipe is opened and no extra process is started.
    /// </summary>
    public sealed class InProcessBackend
    {
        public static InProcessBackend Instance { get; } = new();

        internal InProcessBackend()
        {
        }

        internal void PrepareInitialLicenseGateForTest()
        {
            lock (_gate)
            {
                _initialLicenseGate = new TaskCompletionSource<LicenseStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private readonly object _gate = new();
        private readonly CancellationTokenSource _stopping = new();
        private ILicensingService? _licensingService;
        private IUpdateService? _updateService;
        private IHost? _host;
        private Task<bool>? _startTask;
        private TaskCompletionSource<LicenseStateSnapshot>? _initialLicenseGate;
        private volatile bool _running;

        public bool IsRunning => _running;
        public bool IsStarting => _startTask is { IsCompleted: false };
        public string? FailureReason { get; private set; }

        public event EventHandler<LicenseStateSnapshot>? LicenseStateChanged;
        public event EventHandler<UpdateStatusSnapshot>? UpdateStateChanged;

        public LicenseStateSnapshot CurrentLicenseState
        {
            get
            {
                var svc = _licensingService;
                if (svc != null)
                    return svc.CurrentState;
                return new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false
                };
            }
        }

        public bool IsLicenseActive
        {
            get
            {
                var snap = CurrentLicenseState;
                return snap.IsLicensed && snap.Status == LicenseActivationStatus.Active;
            }
        }

        public bool TryAuthorizeProtectedOperation(out string denyReason)
        {
            var snap = CurrentLicenseState;
            if (snap.IsLicensed && snap.Status == LicenseActivationStatus.Active)
            {
                denyReason = string.Empty;
                return true;
            }

            denyReason = BuildLicenseDenyReason(snap);
            return false;
        }

        public bool HasEntitlement(string entitlementCode) =>
            _licensingService != null && _licensingService.HasEntitlement(entitlementCode);

        public bool TryAuthorizeEntitlement(string? requiredEntitlement, out string denyReason)
        {
            if (!TryAuthorizeProtectedOperation(out denyReason))
                return false;

            if (string.IsNullOrWhiteSpace(requiredEntitlement))
                return true;

            if (HasEntitlement(requiredEntitlement))
                return true;

            denyReason = $"ENTITLEMENT_REQUIRED:{requiredEntitlement.Trim()}: Requires an active PWF Auth add-on entitlement.";
            return false;
        }

        public static string BuildLicenseDenyReason(LicenseStateSnapshot? snap)
        {
            if (snap == null)
                return "LICENSE_REQUIRED: Activate a valid ERROR OPTIMIZER V4 license key to continue.";
            if (!string.IsNullOrWhiteSpace(snap.FailureReason))
                return $"LICENSE_REQUIRED:{snap.Status}: {snap.FailureReason}";
            return snap.Status switch
            {
                LicenseActivationStatus.Validating => "LICENSE_REQUIRED:Validating: License session validation is in progress.",
                LicenseActivationStatus.Unactivated => "LICENSE_REQUIRED:Unactivated: Enter and activate a valid license key to continue.",
                _ => $"LICENSE_REQUIRED:{snap.Status}: License session is not active ({snap.Status})."
            };
        }

        private void OnBackendLicenseStateChanged(object? sender, LicenseStateSnapshot snapshot)
        {
            try
            {
                LicenseStateChanged?.Invoke(this, snapshot);
            }
            catch { }
        }

        private void OnBackendUpdateStateChanged(object? sender, UpdateStatusSnapshot snapshot)
        {
            try
            {
                UpdateStateChanged?.Invoke(this, snapshot);
            }
            catch { }
        }

        /// <summary>Starts the background workers once. Safe to call repeatedly; failed starts reset so Retry can re-attempt.</summary>
        public Task<bool> StartAsync()
        {
            lock (_gate)
            {
                if (_stopping.IsCancellationRequested)
                    return Task.FromResult(false);
                if (_running)
                    return Task.FromResult(true);
                if (_startTask != null && (!_startTask.IsCompleted || (_startTask.IsCompletedSuccessfully && _startTask.Result)))
                    return _startTask;
                FailureReason = null;
                _initialLicenseGate = new TaskCompletionSource<LicenseStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _startTask = Task.Run(StartCoreAsync);
            }
        }

        internal void SignalInitialLicenseChecked(LicenseStateSnapshot snapshot)
        {
            TaskCompletionSource<LicenseStateSnapshot>? gate;
            lock (_gate)
            {
                gate = _initialLicenseGate;
            }
            gate?.TrySetResult(snapshot);
        }

        /// <summary>Waits until the initial startup PWF Auth license check finishes (or cancellation is requested).</summary>
        public async Task<LicenseStateSnapshot> WaitForInitialLicenseCheckAsync(CancellationToken ct = default)
        {
            TaskCompletionSource<LicenseStateSnapshot>? gate;
            lock (_gate)
            {
                gate = _initialLicenseGate;
            }
            if (gate == null)
                return CurrentLicenseState;

            return await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Re-runs licensing initialization on user Retry when the backend host is already active.</summary>
        public async Task<LicenseStateSnapshot> RevalidateLicenseOnRetryAsync(CancellationToken ct = default)
        {
            var svc = _licensingService;
            if (svc == null || !_running || _stopping.IsCancellationRequested)
                return CurrentLicenseState;

            var res = await svc.InitializeAsync(ct).ConfigureAwait(false);
            var snap = res.Snapshot ?? svc.CurrentState;
            SignalInitialLicenseChecked(snap);
            return snap;
        }

        /// <summary>Activates a license key directly against the in-process PWF Auth licensing service.</summary>
        public async Task<LicenseOperationResult> ActivateLicenseAsync(
            string licenseKey,
            bool rememberKey = true,
            CancellationToken ct = default)
        {
            var svc = _licensingService;
            if (svc == null || !_running || _stopping.IsCancellationRequested)
            {
                return new LicenseOperationResult
                {
                    Success = false,
                    Status = LicenseActivationStatus.Unactivated,
                    Message = FailureReason ?? "Licensing service is not ready yet.",
                    Snapshot = CurrentLicenseState
                };
            }

            return await svc.ActivateAsync(licenseKey, rememberKey, ct).ConfigureAwait(false);
        }

        /// <summary>Requests customer self-service HWID reset directly against PWF Auth licensing service.</summary>
        public async Task<LicenseOperationResult> ResetLicenseDeviceAsync(
            string licenseKey,
            string? reason = null,
            bool confirmed = true,
            CancellationToken ct = default)
        {
            var svc = _licensingService;
            if (svc == null || !_running || _stopping.IsCancellationRequested)
            {
                return new LicenseOperationResult
                {
                    Success = false,
                    Status = LicenseActivationStatus.Unactivated,
                    Message = FailureReason ?? "Licensing service is not ready yet.",
                    Snapshot = CurrentLicenseState
                };
            }

            return await svc.ResetDeviceAsync(licenseKey, reason, confirmed, ct).ConfigureAwait(false);
        }

        /// <summary>Tracks an optional PWF Auth social link click without blocking navigation.</summary>
        public async Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default)
        {
            var svc = _licensingService;
            if (svc == null || !_running || _stopping.IsCancellationRequested)
                return false;

            try
            {
                return await svc.TrackSocialClickAsync(linkId, ct).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> StartCoreAsync()
        {
            IHost? hostToClean = null;
            ILicensingService? attachedLicensing = null;
            IUpdateService? attachedUpdater = null;
            try
            {
                // A still-running legacy service would be a second owner of every scheduler.
                var legacy = LegacyServiceRemoval.EnsureRemoved();
                Log($"legacy-service {legacy.Detail}");
                if (!legacy.SafeToHostBackend || _stopping.IsCancellationRequested)
                {
                    FailureReason = _stopping.IsCancellationRequested
                        ? "Backend startup was cancelled."
                        : legacy.Detail;
                    lock (_gate) { _startTask = null; }
                    SignalInitialLicenseChecked(CurrentLicenseState);
                    return false;
                }

                var host = BuildHost(includeWorkers: true);
                hostToClean = host;
                _host = host;
                var licensing = host.Services.GetService<ILicensingService>();
                if (licensing != null)
                {
                    attachedLicensing = licensing;
                    _licensingService = licensing;
                    licensing.StateChanged += OnBackendLicenseStateChanged;
                    OnBackendLicenseStateChanged(licensing, licensing.CurrentState);
                }
                var updater = host.Services.GetService<IUpdateService>();
                if (updater != null)
                {
                    attachedUpdater = updater;
                    _updateService = updater;
                    updater.StateChanged += OnBackendUpdateStateChanged;
                    OnBackendUpdateStateChanged(updater, updater.CurrentState);
                }
                await host.StartAsync(_stopping.Token).ConfigureAwait(false);
                if (_stopping.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Backend startup cancelled during host start.");
                }
                _running = true;
                Log("backend-started");
                return true;
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                Log($"backend-start-error {ex}");
                if (attachedLicensing != null)
                {
                    try { attachedLicensing.StateChanged -= OnBackendLicenseStateChanged; } catch { }
                }
                if (attachedUpdater != null)
                {
                    try { attachedUpdater.StateChanged -= OnBackendUpdateStateChanged; } catch { }
                }
                lock (_gate)
                {
                    if (!_running)
                    {
                        _licensingService = null;
                        _updateService = null;
                        _host = null;
                        _startTask = null;
                    }
                }
                try { hostToClean?.Dispose(); } catch { }
                SignalInitialLicenseChecked(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false,
                    FailureReason = ex.Message
                });
                return false;
            }
        }

        internal static IHost BuildHost(bool includeWorkers) =>
            new HostBuilder()
                .UseContentRoot(AppContext.BaseDirectory)
                .ConfigureLogging(logging => logging.AddDebug())
                .ConfigureServices(services =>
                {
                    // The application owns process lifetime; the default console lifetime must not.
                    services.AddSingleton<IHostLifetime, ApplicationOwnedLifetime>();
                    services.Configure<HostOptions>(o =>
                        o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

                    BackendServiceRegistration.RegisterBackendServices(services);
                    services.AddSingleton<NamedPipeServer>();

                    if (!includeWorkers) return;
                    services.AddHostedService<Workers.LicenseSessionMonitorWorker>();
                    services.AddHostedService<Workers.AutoOptimizeWorker>();
                    services.AddHostedService<Metrics.LiveSystemMetricsService>();
                    services.AddHostedService<Workers.PolicySupervisorWorker>();
                    services.AddHostedService<Workers.AdaptiveProcessWorker>();
                })
                .Build();

        /// <summary>Executes one backend request in-process.</summary>
        public async Task<IpcResponse> DispatchAsync(IpcMessage message, Action<IpcResponse>? onProgress = null)
        {
            if (!await StartAsync().ConfigureAwait(false) || !_running)
                return new IpcResponse { Success = false, ErrorMessage = FailureReason ?? "Background engine is stopped." };

            var router = _host!.Services.GetRequiredService<NamedPipeServer>();
            var token = _stopping.Token;
            return await Task.Run(() => router.DispatchInProcessAsync(message, onProgress ?? (_ => { }), token))
                .ConfigureAwait(false);
        }

        /// <summary>Forwards a logon/unlock event, which the service used to receive from SCM.</summary>
        public void SignalSessionSignIn(string reason)
        {
            if (!_running) return;
            Workers.AdaptiveProcessWorker.SignalSessionSignIn($"WindowsSession:{reason}");
            Workers.PolicySupervisorWorker.SignalStartupExecutionTrigger($"Windows{reason}");
        }

        /// <summary>Stops every application-owned background workflow. Final for this process.</summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            Task<bool>? starting;
            lock (_gate)
            {
                if (_stopping.IsCancellationRequested) return;
                _stopping.Cancel();
                _running = false;
                starting = _startTask;
            }

            try
            {
                if (starting != null)
                    await Task.WhenAny(starting, Task.Delay(timeout)).ConfigureAwait(false);

                SignalInitialLicenseChecked(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false,
                    FailureReason = "Application backend is shutting down."
                });

                try { BiosOptimizer.Core.Implementations.Diagnostics.HardwareTelemetryCollector.Instance.StopAll(); } catch { }

                var licensing = _licensingService;
                _licensingService = null;
                if (licensing != null)
                {
                    try { licensing.StateChanged -= OnBackendLicenseStateChanged; } catch { }
                    OnBackendLicenseStateChanged(this, new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.Unactivated,
                        IsLicensed = false
                    });
                }

                var updater = _updateService;
                _updateService = null;
                if (updater != null)
                {
                    try { updater.StateChanged -= OnBackendUpdateStateChanged; } catch { }
                }

                var host = _host;
                _host = null;
                if (host != null)
                {
                    await host.StopAsync(timeout).ConfigureAwait(false);
                    host.Dispose();
                }
                Log("backend-stopped");
            }
            catch (Exception ex)
            {
                Log($"backend-stop-error {ex.Message}");
            }
        }

        private static void Log(string message)
        {
            try
            {
                string dir = AppEnvironment.ResolveWritableDataDirectory("logs");
                File.AppendAllText(Path.Combine(dir, "service.log"), $"{DateTime.UtcNow:O} {message}\n");
            }
            catch { }
        }

        private sealed class ApplicationOwnedLifetime : IHostLifetime
        {
            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
