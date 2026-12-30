#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Service
{
    public interface IStartupLauncherView
    {
        void UpdateStep(string status, string? detail = null);
        void ShowActivation(LicenseStateSnapshot snapshot);
        void ShowStartupError(string statusTitle, string errorMessage);
        void CloseFromCoordinator();
    }

    /// <summary>
    /// Thread-safe, race-free coordinator for compact startup initialization, retry/cancellation,
    /// PWF Auth license gate resolution, and single MainWindow transition.
    /// Shared directly by WPF <c>App</c> and deterministic automated tests.
    /// </summary>
    public sealed class StartupFlowCoordinator
    {
        private readonly object _sync = new();
        private readonly Func<Task<bool>> _startBackendAsync;
        private readonly Func<string?> _getBackendFailureReason;
        private readonly Func<LicenseStateSnapshot> _getCurrentLicenseState;
        private readonly Func<CancellationToken, Task<LicenseStateSnapshot>> _waitForInitialLicenseAsync;
        private readonly Func<CancellationToken, Task<LicenseStateSnapshot>> _retryLicenseCheckAsync;
        private readonly Action<EventHandler<LicenseStateSnapshot>> _subscribeLicenseChanged;
        private readonly Action<EventHandler<LicenseStateSnapshot>> _unsubscribeLicenseChanged;
        private readonly Action _beforeBackendStart;
        private readonly Func<bool, Task> _openMainWindowAsync;
        private readonly Func<Exception, string>? _logException;

        private CancellationTokenSource? _activeCts;
        private Task? _inFlightTask;
        private EventHandler<LicenseStateSnapshot>? _awaitingActivationHandler;
        private volatile bool _cancelled;
        private volatile bool _mainWindowOpened;
        private bool _attemptFailedOrIncomplete;
        private int _generation;
        private bool _backendEverStarted;

        public bool IsCancelled => _cancelled;
        public bool HasOpenedMainWindow => _mainWindowOpened;
        public int CurrentGeneration => Volatile.Read(ref _generation);

        public StartupFlowCoordinator(
            Func<Task<bool>> startBackendAsync,
            Func<string?> getBackendFailureReason,
            Func<LicenseStateSnapshot> getCurrentLicenseState,
            Func<CancellationToken, Task<LicenseStateSnapshot>> waitForInitialLicenseAsync,
            Func<CancellationToken, Task<LicenseStateSnapshot>> retryLicenseCheckAsync,
            Action<EventHandler<LicenseStateSnapshot>> subscribeLicenseChanged,
            Action<EventHandler<LicenseStateSnapshot>> unsubscribeLicenseChanged,
            Action beforeBackendStart,
            Func<bool, Task> openMainWindowAsync,
            Func<Exception, string>? logException = null)
        {
            _startBackendAsync = startBackendAsync ?? throw new ArgumentNullException(nameof(startBackendAsync));
            _getBackendFailureReason = getBackendFailureReason ?? throw new ArgumentNullException(nameof(getBackendFailureReason));
            _getCurrentLicenseState = getCurrentLicenseState ?? throw new ArgumentNullException(nameof(getCurrentLicenseState));
            _waitForInitialLicenseAsync = waitForInitialLicenseAsync ?? throw new ArgumentNullException(nameof(waitForInitialLicenseAsync));
            _retryLicenseCheckAsync = retryLicenseCheckAsync ?? throw new ArgumentNullException(nameof(retryLicenseCheckAsync));
            _subscribeLicenseChanged = subscribeLicenseChanged ?? throw new ArgumentNullException(nameof(subscribeLicenseChanged));
            _unsubscribeLicenseChanged = unsubscribeLicenseChanged ?? throw new ArgumentNullException(nameof(unsubscribeLicenseChanged));
            _beforeBackendStart = beforeBackendStart ?? throw new ArgumentNullException(nameof(beforeBackendStart));
            _openMainWindowAsync = openMainWindowAsync ?? throw new ArgumentNullException(nameof(openMainWindowAsync));
            _logException = logException;
        }

        public static bool ShouldBypassActivationToMainWindow(LicenseStateSnapshot? snapshot) =>
            snapshot != null &&
            snapshot.IsLicensed &&
            snapshot.Status == LicenseActivationStatus.Active;

        /// <summary>Starts the initial startup flow once; duplicate calls while an active attempt is running return the in-flight task.</summary>
        public Task StartAsync(IStartupLauncherView launcher)
        {
            if (launcher == null) throw new ArgumentNullException(nameof(launcher));

            CancellationTokenSource cts;
            int generation;
            lock (_sync)
            {
                if (_cancelled || _mainWindowOpened)
                    return Task.CompletedTask;

                if (_inFlightTask != null && !_inFlightTask.IsCompleted && !_attemptFailedOrIncomplete)
                    return _inFlightTask;

                var oldHandler = DetachAwaitingHandlerLocked();
                if (oldHandler != null)
                {
                    try { _unsubscribeLicenseChanged(oldHandler); } catch { }
                }

                try { _activeCts?.Cancel(); } catch { }
                try { _activeCts?.Dispose(); } catch { }

                _attemptFailedOrIncomplete = false;
                _activeCts = new CancellationTokenSource();
                cts = _activeCts;
                generation = ++_generation;
                launcher.UpdateStep("Initializing Application", "Synchronizing startup configuration…");
                return _inFlightTask = RunAttemptAsync(launcher, generation, cts.Token);
            }
        }

        /// <summary>Explicitly restarts the startup flow for user Retry, superseding any stalled or failed prior attempt.</summary>
        public Task RetryAsync(IStartupLauncherView launcher)
        {
            if (launcher == null) throw new ArgumentNullException(nameof(launcher));

            CancellationTokenSource cts;
            int generation;
            lock (_sync)
            {
                if (_cancelled || _mainWindowOpened)
                    return Task.CompletedTask;

                var oldHandler = DetachAwaitingHandlerLocked();
                if (oldHandler != null)
                {
                    try { _unsubscribeLicenseChanged(oldHandler); } catch { }
                }

                try { _activeCts?.Cancel(); } catch { }
                try { _activeCts?.Dispose(); } catch { }

                _attemptFailedOrIncomplete = false;
                _activeCts = new CancellationTokenSource();
                cts = _activeCts;
                generation = ++_generation;
                launcher.UpdateStep("Initializing Application", "Synchronizing startup configuration…");
                return _inFlightTask = RunAttemptAsync(launcher, generation, cts.Token);
            }
        }

        public bool TryCancel(IStartupLauncherView? launcher)
        {
            EventHandler<LicenseStateSnapshot>? oldHandler;
            lock (_sync)
            {
                if (_mainWindowOpened || _cancelled)
                    return false;

                _cancelled = true;
                oldHandler = DetachAwaitingHandlerLocked();
                try { _activeCts?.Cancel(); } catch { }
            }

            if (oldHandler != null)
            {
                try { _unsubscribeLicenseChanged(oldHandler); } catch { }
            }
            try { launcher?.CloseFromCoordinator(); } catch { }
            return true;
        }

        public void DisposeCancellation()
        {
            EventHandler<LicenseStateSnapshot>? oldHandler;
            lock (_sync)
            {
                _cancelled = true;
                oldHandler = DetachAwaitingHandlerLocked();
                try { _activeCts?.Cancel(); } catch { }
                try { _activeCts?.Dispose(); } catch { }
                _activeCts = null;
            }
            if (oldHandler != null)
            {
                try { _unsubscribeLicenseChanged(oldHandler); } catch { }
            }
        }

        private EventHandler<LicenseStateSnapshot>? DetachAwaitingHandlerLocked()
        {
            var handler = _awaitingActivationHandler;
            _awaitingActivationHandler = null;
            return handler;
        }

        private bool IsStale(int generation, CancellationToken ct) =>
            ct.IsCancellationRequested || _cancelled || _mainWindowOpened || Volatile.Read(ref _generation) != generation;

        private async Task RunAttemptAsync(IStartupLauncherView launcher, int generation, CancellationToken ct)
        {
            void OnLicenseProgress(object? _, LicenseStateSnapshot snap)
            {
                if (IsStale(generation, ct))
                    return;

                if (snap.Status == LicenseActivationStatus.Validating)
                {
                    launcher.UpdateStep(
                        snap.HasSavedKey ? "Restoring License Session" : "Validating License",
                        snap.HasSavedKey
                            ? "Validating your saved PWF Auth activation…"
                            : "Checking PWF Auth licensing status…");
                }
            }

            try
            {
                _beforeBackendStart();
                if (IsStale(generation, ct))
                    return;

                launcher.UpdateStep("Connecting to Backend", "Starting in-process optimization and licensing services…");

                bool isRetryAfterBackendStarted;
                lock (_sync)
                {
                    isRetryAfterBackendStarted = _backendEverStarted;
                }

                bool backendStarted = await _startBackendAsync().ConfigureAwait(false);
                if (IsStale(generation, ct))
                    return;

                if (!backendStarted)
                {
                    lock (_sync) { _attemptFailedOrIncomplete = true; }
                    string failReason = _getBackendFailureReason() ?? "Background engine could not start cleanly.";
                    launcher.ShowStartupError("Backend Connection Failed", failReason);
                    return;
                }

                lock (_sync)
                {
                    _backendEverStarted = true;
                }

                var currentSnap = _getCurrentLicenseState();
                launcher.UpdateStep(
                    currentSnap.HasSavedKey ? "Restoring License Session" : "Validating License",
                    currentSnap.HasSavedKey
                        ? "Verifying your saved license session with PWF Auth…"
                        : "Checking PWF Auth activation status…");

                LicenseStateSnapshot finalLicense;
                _subscribeLicenseChanged(OnLicenseProgress);
                try
                {
                    if (isRetryAfterBackendStarted && !ShouldBypassActivationToMainWindow(currentSnap))
                    {
                        finalLicense = await _retryLicenseCheckAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        finalLicense = await _waitForInitialLicenseAsync(ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _unsubscribeLicenseChanged(OnLicenseProgress);
                }

                if (IsStale(generation, ct))
                    return;

                if (ShouldBypassActivationToMainWindow(finalLicense))
                {
                    await OpenMainWindowGuardedAsync(launcher, generation, ct).ConfigureAwait(false);
                    return;
                }

                await EnterActivationModeAsync(launcher, generation, finalLicense, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _cancelled)
            {
            }
            catch (Exception ex)
            {
                if (IsStale(generation, ct))
                    return;

                lock (_sync) { _attemptFailedOrIncomplete = true; }
                string? detail = null;
                try { detail = _logException?.Invoke(ex); } catch { }
                string msg = string.IsNullOrWhiteSpace(detail)
                    ? ex.Message
                    : $"{ex.Message}\n\nDiagnostic log: {detail}";
                launcher.ShowStartupError("Startup Initialization Failed", msg);
            }
        }

        private async Task EnterActivationModeAsync(
            IStartupLauncherView launcher,
            int generation,
            LicenseStateSnapshot initialSnapshot,
            CancellationToken ct)
        {
            EventHandler<LicenseStateSnapshot>? handler = null;
            handler = (_, snap) =>
            {
                if (IsStale(generation, ct))
                    return;

                if (ShouldBypassActivationToMainWindow(snap))
                {
                    EventHandler<LicenseStateSnapshot>? detached = null;
                    lock (_sync)
                    {
                        if (IsStale(generation, ct))
                            return;
                        if (ReferenceEquals(_awaitingActivationHandler, handler))
                            detached = DetachAwaitingHandlerLocked();
                        else
                            return;
                    }
                    if (detached != null)
                    {
                        try { _unsubscribeLicenseChanged(detached); } catch { }
                    }
                    _ = TransitionActivatedToMainWindowAsync(launcher, generation, ct);
                    return;
                }

                if (snap.Status != LicenseActivationStatus.Validating)
                {
                    launcher.ShowActivation(snap);
                }
            };

            lock (_sync)
            {
                if (IsStale(generation, ct))
                    return;
                _awaitingActivationHandler = handler;
            }

            _subscribeLicenseChanged(handler);

            // Close the check-then-subscribe window in case license became Active just before subscription
            var latest = _getCurrentLicenseState();
            if (ShouldBypassActivationToMainWindow(latest))
            {
                EventHandler<LicenseStateSnapshot>? detached = null;
                lock (_sync)
                {
                    if (ReferenceEquals(_awaitingActivationHandler, handler))
                        detached = DetachAwaitingHandlerLocked();
                }
                if (detached != null)
                {
                    try { _unsubscribeLicenseChanged(detached); } catch { }
                }
                await OpenMainWindowGuardedAsync(launcher, generation, ct).ConfigureAwait(false);
                return;
            }

            if (!IsStale(generation, ct))
            {
                launcher.ShowActivation(initialSnapshot);
            }
        }

        private async Task TransitionActivatedToMainWindowAsync(IStartupLauncherView launcher, int generation, CancellationToken ct)
        {
            try
            {
                await OpenMainWindowGuardedAsync(launcher, generation, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _cancelled)
            {
            }
            catch (Exception ex)
            {
                if (IsStale(generation, ct))
                    return;

                lock (_sync) { _attemptFailedOrIncomplete = true; }
                string? detail = null;
                try { detail = _logException?.Invoke(ex); } catch { }
                string msg = string.IsNullOrWhiteSpace(detail)
                    ? ex.Message
                    : $"{ex.Message}\n\nDiagnostic log: {detail}";
                launcher.ShowStartupError("Startup Initialization Failed", msg);
            }
        }

        private async Task OpenMainWindowGuardedAsync(IStartupLauncherView launcher, int generation, CancellationToken ct)
        {
            launcher.UpdateStep(
                "Preparing Application",
                "License verified. Opening ERROR OPTIMIZER V4…");

            lock (_sync)
            {
                if (IsStale(generation, ct))
                    return;
                _mainWindowOpened = true;
            }

            try
            {
                await _openMainWindowAsync(false).ConfigureAwait(false);
            }
            catch
            {
                lock (_sync)
                {
                    _mainWindowOpened = false;
                }
                throw;
            }
        }
    }
}
