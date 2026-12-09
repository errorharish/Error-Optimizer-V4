using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Startup;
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

        private readonly object _gate = new();
        private readonly CancellationTokenSource _stopping = new();
        private IHost? _host;
        private Task<bool>? _startTask;
        private volatile bool _running;

        public bool IsRunning => _running;
        public bool IsStarting => _startTask is { IsCompleted: false };
        public string? FailureReason { get; private set; }

        /// <summary>Starts the background workers once. Safe to call repeatedly.</summary>
        public Task<bool> StartAsync()
        {
            lock (_gate)
            {
                if (_stopping.IsCancellationRequested)
                    return Task.FromResult(false);
                return _startTask ??= Task.Run(StartCoreAsync);
            }
        }

        private async Task<bool> StartCoreAsync()
        {
            try
            {
                // A still-running legacy service would be a second owner of every scheduler.
                var legacy = LegacyServiceRemoval.EnsureRemoved();
                Log($"legacy-service {legacy.Detail}");
                if (!legacy.SafeToHostBackend)
                {
                    FailureReason = legacy.Detail;
                    return false;
                }

                var host = BuildHost(includeWorkers: true);
                _host = host;
                await host.StartAsync(_stopping.Token).ConfigureAwait(false);
                _running = true;
                Log("backend-started");
                return true;
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                Log($"backend-start-error {ex}");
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

                try { BiosOptimizer.Core.Implementations.Diagnostics.HardwareTelemetryCollector.Instance.StopAll(); } catch { }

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
