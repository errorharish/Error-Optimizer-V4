#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Service;
using BiosOptimizer.Service.Workers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class StartupLauncherCoordinatorTests : IDisposable
    {
        private readonly string _tempDir;
        private const string TestSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        public StartupLauncherCoordinatorTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "eo_startup_launcher_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private sealed class FakeSdkSession : IPwfAuthSdkSession
        {
            public Func<string, CancellationToken, Task<PwfSdkCallOutcome>>? OnLogin { get; set; }
            public bool IsSignedIn { get; set; }
            public string? SessionId { get; set; } = "sess-startup";
            public string? SupportId { get; set; } = "sup-startup";
            public int HeartbeatIntervalSeconds { get; set; } = 30;

#pragma warning disable CS0067
            public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
#pragma warning restore CS0067

            public Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default)
            {
                if (OnLogin != null)
                    return OnLogin(licenseKey, ct);
                IsSignedIn = true;
                return Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = new PwfParsedReply
                    {
                        Success = true,
                        SupportId = "sup-startup",
                        SessionId = "sess-startup",
                        HeartbeatIntervalSeconds = 30,
                        PlanName = "Pro"
                    }
                });
            }

            public Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
                => Task.FromResult(new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false });

            public void StartHeartbeat() { }
            public void StopHeartbeat() { }
            public Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default) => Task.FromResult(new PwfLogoutOutcome { Success = true });
            public void Dispose() { }
        }

        [Fact]
        public async Task SavedValidLicense_SignalsActiveWithoutPrompting_AndUnblocksLauncherGate()
        {
            var store = new DpapiLicenseStore(Path.Combine(_tempDir, "valid"), DataProtectionScope.CurrentUser);
            store.Save("ERRV4-SAVED-VALID-11111");

            var fakeSdk = new FakeSdkSession();
            using var licensing = new PwfLicensingService(store, _ => fakeSdk, TestSecret);
            Assert.True(licensing.CurrentState.HasSavedKey);
            Assert.Equal(LicenseActivationStatus.Validating, licensing.CurrentState.Status);

            var backend = new InProcessBackend();
            backend.PrepareInitialLicenseGateForTest();

            using var worker = new LicenseSessionMonitorWorker(licensing, NullLogger<LicenseSessionMonitorWorker>.Instance, backend);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StartAsync(cts.Token);

            var snap = await backend.WaitForInitialLicenseCheckAsync(cts.Token);
            Assert.True(snap.IsLicensed);
            Assert.Equal(LicenseActivationStatus.Active, snap.Status);
            Assert.Equal("Pro", snap.PlanName);

            await worker.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task MissingLicense_ResolvesUnactivated_RequiringCompactActivation()
        {
            var store = new DpapiLicenseStore(Path.Combine(_tempDir, "missing"), DataProtectionScope.CurrentUser);
            var fakeSdk = new FakeSdkSession();
            using var licensing = new PwfLicensingService(store, _ => fakeSdk, TestSecret);
            Assert.False(licensing.CurrentState.HasSavedKey);

            var backend = new InProcessBackend();
            backend.PrepareInitialLicenseGateForTest();

            using var worker = new LicenseSessionMonitorWorker(licensing, NullLogger<LicenseSessionMonitorWorker>.Instance, backend);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StartAsync(cts.Token);

            var snap = await backend.WaitForInitialLicenseCheckAsync(cts.Token);
            Assert.False(snap.IsLicensed);
            Assert.Equal(LicenseActivationStatus.Unactivated, snap.Status);

            await worker.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ExpiredOrInvalidSavedLicense_FailsClosed_AndRoutesToActivation()
        {
            var store = new DpapiLicenseStore(Path.Combine(_tempDir, "expired"), DataProtectionScope.CurrentUser);
            store.Save("ERRV4-EXPIRED-KEY-22222");

            var fakeSdk = new FakeSdkSession
            {
                OnLogin = (_, _) => Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = new PwfParsedReply
                    {
                        Success = false,
                        ErrorCode = PWFAuth.PwfErrorCodes.Expired,
                        Message = "License has expired."
                    }
                })
            };
            using var licensing = new PwfLicensingService(store, _ => fakeSdk, TestSecret);

            var backend = new InProcessBackend();
            backend.PrepareInitialLicenseGateForTest();

            using var worker = new LicenseSessionMonitorWorker(licensing, NullLogger<LicenseSessionMonitorWorker>.Instance, backend);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StartAsync(cts.Token);

            var snap = await backend.WaitForInitialLicenseCheckAsync(cts.Token);
            Assert.False(snap.IsLicensed);
            Assert.Equal(LicenseActivationStatus.Expired, snap.Status);

            await worker.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task NetworkErrorOnBoot_CompletesInitialGateImmediately_WithoutBlockingOnBackgroundRetries()
        {
            var store = new DpapiLicenseStore(Path.Combine(_tempDir, "neterr"), DataProtectionScope.CurrentUser);
            store.Save("ERRV4-NETERR-KEY-33333");

            var fakeSdk = new FakeSdkSession
            {
                OnLogin = (_, _) => Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = false,
                    ExceptionKind = PwfSdkExceptionKind.Network,
                    ExceptionMessage = "Network unreachable"
                })
            };
            using var licensing = new PwfLicensingService(store, _ => fakeSdk, TestSecret);

            var backend = new InProcessBackend();
            backend.PrepareInitialLicenseGateForTest();

            using var worker = new LicenseSessionMonitorWorker(licensing, NullLogger<LicenseSessionMonitorWorker>.Instance, backend);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await worker.StartAsync(cts.Token);

            // Must return immediately after initial attempt rather than waiting 5s..60s for retry delays
            var snap = await backend.WaitForInitialLicenseCheckAsync(cts.Token);
            Assert.False(snap.IsLicensed);
            Assert.Equal(LicenseActivationStatus.NetworkError, snap.Status);

            await worker.StopAsync(CancellationToken.None);
        }

        private sealed class RecordingLauncherView : IStartupLauncherView
        {
            public readonly System.Collections.Generic.List<(string Status, string? Detail)> Steps = new();
            public readonly System.Collections.Generic.List<LicenseStateSnapshot> Activations = new();
            public readonly System.Collections.Generic.List<(string Title, string Message)> Errors = new();
            public int CloseCount { get; private set; }
            public TaskCompletionSource<bool>? ErrorShownSignal { get; set; }

            public void UpdateStep(string status, string? detail = null)
            {
                lock (Steps) Steps.Add((status, detail));
            }

            public void ShowActivation(LicenseStateSnapshot snapshot)
            {
                lock (Activations) Activations.Add(snapshot);
            }

            public void ShowStartupError(string statusTitle, string errorMessage)
            {
                lock (Errors) Errors.Add((statusTitle, errorMessage));
                ErrorShownSignal?.TrySetResult(true);
            }

            public void CloseFromCoordinator() => CloseCount++;
        }

        [Theory]
        [InlineData(LicenseActivationStatus.Active, true, true)]
        [InlineData(LicenseActivationStatus.Unactivated, false, false)]
        [InlineData(LicenseActivationStatus.Expired, false, false)]
        [InlineData(LicenseActivationStatus.InvalidKey, false, false)]
        [InlineData(LicenseActivationStatus.NetworkError, false, false)]
        [InlineData(LicenseActivationStatus.Validating, false, false)]
        [InlineData(LicenseActivationStatus.Validating, true, false)] // Never treat non-Active status as bypassed even if IsLicensed were stale
        public async Task Coordinator_RoutesMainWindowStrictlyByConfirmedActiveLicense(
            LicenseActivationStatus status,
            bool isLicensed,
            bool expectedMainWindowOpened)
        {
            var launcher = new RecordingLauncherView();
            bool? openedCompact = null;
            int openCount = 0;

            var coordinator = new StartupFlowCoordinator(
                startBackendAsync: () => Task.FromResult(true),
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = status, IsLicensed = isLicensed },
                waitForInitialLicenseAsync: _ => Task.FromResult(new LicenseStateSnapshot { Status = status, IsLicensed = isLicensed }),
                retryLicenseCheckAsync: _ => Task.FromResult(new LicenseStateSnapshot { Status = status, IsLicensed = isLicensed }),
                subscribeLicenseChanged: _ => { },
                unsubscribeLicenseChanged: _ => { },
                beforeBackendStart: () => { },
                openMainWindowAsync: compact =>
                {
                    Interlocked.Increment(ref openCount);
                    openedCompact = compact;
                    return Task.CompletedTask;
                });

            await coordinator.StartAsync(launcher);

            if (expectedMainWindowOpened)
            {
                Assert.Equal(1, openCount);
                Assert.Equal(false, openedCompact);
                Assert.True(coordinator.HasOpenedMainWindow);
                Assert.Empty(launcher.Activations);
            }
            else
            {
                Assert.Equal(0, openCount);
                Assert.False(coordinator.HasOpenedMainWindow);
                Assert.Single(launcher.Activations);
                Assert.Equal(status, launcher.Activations[0].Status);
            }
            Assert.Empty(launcher.Errors);
        }

        [Fact]
        public async Task Coordinator_BackendFailureThenRetry_PerformsFreshInitializationAndOpensMainWindow()
        {
            var launcher = new RecordingLauncherView();
            int startCalls = 0;
            bool? openedCompact = null;

            var coordinator = new StartupFlowCoordinator(
                startBackendAsync: () =>
                {
                    int attempt = Interlocked.Increment(ref startCalls);
                    return Task.FromResult(attempt >= 2);
                },
                getBackendFailureReason: () => "Pipe bind failed on attempt 1",
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = LicenseActivationStatus.Validating, HasSavedKey = true },
                waitForInitialLicenseAsync: _ => Task.FromResult(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Active,
                    IsLicensed = true,
                    HasSavedKey = true
                }),
                retryLicenseCheckAsync: _ => throw new InvalidOperationException("Initial gate should run once backend starts."),
                subscribeLicenseChanged: _ => { },
                unsubscribeLicenseChanged: _ => { },
                beforeBackendStart: () => { },
                openMainWindowAsync: compact =>
                {
                    openedCompact = compact;
                    return Task.CompletedTask;
                });

            // 1. First attempt fails backend start cleanly without hanging or opening MainWindow
            await coordinator.StartAsync(launcher);
            Assert.False(coordinator.HasOpenedMainWindow);
            Assert.Null(openedCompact);
            Assert.Single(launcher.Errors);
            Assert.Contains("Pipe bind failed on attempt 1", launcher.Errors[0].Message);

            // 2. Retry executes a fresh initialization and opens MainWindow on valid Active license
            await coordinator.RetryAsync(launcher);
            Assert.Equal(2, startCalls);
            Assert.True(coordinator.HasOpenedMainWindow);
            Assert.Equal(false, openedCompact);
        }

        [Fact]
        public async Task Coordinator_RetryAfterBackendStarted_ReRunsLicenseCheckInsteadOfStaleGate()
        {
            var launcher = new RecordingLauncherView();
            int waitCalls = 0;
            int retryCalls = 0;
            var firstAttemptFailed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var coordinator = new StartupFlowCoordinator(
                startBackendAsync: () => Task.FromResult(true),
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = LicenseActivationStatus.NetworkError, IsLicensed = false, HasSavedKey = true },
                waitForInitialLicenseAsync: _ =>
                {
                    Interlocked.Increment(ref waitCalls);
                    throw new InvalidOperationException("Simulated startup wait failure");
                },
                retryLicenseCheckAsync: _ =>
                {
                    Interlocked.Increment(ref retryCalls);
                    return Task.FromResult(new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true, HasSavedKey = true });
                },
                subscribeLicenseChanged: _ => { },
                unsubscribeLicenseChanged: _ => { },
                beforeBackendStart: () => { },
                openMainWindowAsync: _ => Task.CompletedTask);

            launcher.ErrorShownSignal = firstAttemptFailed;
            await coordinator.StartAsync(launcher);
            Assert.Single(launcher.Errors);
            Assert.Equal(1, waitCalls);
            Assert.Equal(0, retryCalls);

            await coordinator.RetryAsync(launcher);
            Assert.Equal(1, retryCalls);
            Assert.True(coordinator.HasOpenedMainWindow);
        }

        [Fact]
        public async Task Coordinator_DuplicateStartAndDuplicateLicenseEvents_NeverOpenDuplicateWindows()
        {
            var launcher = new RecordingLauncherView();
            var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<LicenseStateSnapshot>? subscribed = null;
            int openCount = 0;
            int startCalls = 0;

            var coordinator = new StartupFlowCoordinator(
                startBackendAsync: () =>
                {
                    Interlocked.Increment(ref startCalls);
                    return startGate.Task;
                },
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = LicenseActivationStatus.Validating, HasSavedKey = true },
                waitForInitialLicenseAsync: _ =>
                {
                    subscribed?.Invoke(null, new LicenseStateSnapshot { Status = LicenseActivationStatus.Validating, HasSavedKey = true });
                    subscribed?.Invoke(null, new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true, HasSavedKey = true });
                    subscribed?.Invoke(null, new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true, HasSavedKey = true });
                    return Task.FromResult(new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true, HasSavedKey = true });
                },
                retryLicenseCheckAsync: _ => Task.FromResult(new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true }),
                subscribeLicenseChanged: h => subscribed += h,
                unsubscribeLicenseChanged: h => subscribed -= h,
                beforeBackendStart: () => { },
                openMainWindowAsync: _ =>
                {
                    Interlocked.Increment(ref openCount);
                    return Task.CompletedTask;
                });

            var t1 = coordinator.StartAsync(launcher);
            var t2 = coordinator.StartAsync(launcher);
            startGate.SetResult(true);
            await Task.WhenAll(t1, t2);

            Assert.Equal(1, startCalls);
            Assert.Equal(1, openCount);
            Assert.True(coordinator.HasOpenedMainWindow);
        }

        [Fact]
        public async Task Coordinator_CancellationAndOpenWindowFailure_LeaveNoDeadlockOrOrphanedState()
        {
            // A. Cancelling an in-flight startup closes launcher cleanly and never opens MainWindow
            var launcherA = new RecordingLauncherView();
            var waitingGate = new TaskCompletionSource<LicenseStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            int openCountA = 0;

            var cancelCoord = new StartupFlowCoordinator(
                startBackendAsync: () => Task.FromResult(true),
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = LicenseActivationStatus.Validating },
                waitForInitialLicenseAsync: ct => waitingGate.Task.WaitAsync(ct),
                retryLicenseCheckAsync: ct => waitingGate.Task.WaitAsync(ct),
                subscribeLicenseChanged: _ => { },
                unsubscribeLicenseChanged: _ => { },
                beforeBackendStart: () => { },
                openMainWindowAsync: _ =>
                {
                    Interlocked.Increment(ref openCountA);
                    return Task.CompletedTask;
                });

            var runTask = cancelCoord.StartAsync(launcherA);
            Assert.True(cancelCoord.TryCancel(launcherA));
            Assert.False(cancelCoord.TryCancel(launcherA)); // Duplicate cancel is idempotent
            await runTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, launcherA.CloseCount);
            Assert.Equal(0, openCountA);
            Assert.False(cancelCoord.HasOpenedMainWindow);
            Assert.Empty(launcherA.Errors);

            // B. Exception when opening MainWindow resets _mainWindowOpened so user can still Retry or Cancel
            var launcherB = new RecordingLauncherView();
            int openAttemptsB = 0;
            var failOpenCoord = new StartupFlowCoordinator(
                startBackendAsync: () => Task.FromResult(true),
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true },
                waitForInitialLicenseAsync: _ => Task.FromResult(new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true }),
                retryLicenseCheckAsync: _ => Task.FromResult(new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true }),
                subscribeLicenseChanged: _ => { },
                unsubscribeLicenseChanged: _ => { },
                beforeBackendStart: () => { },
                openMainWindowAsync: _ =>
                {
                    if (Interlocked.Increment(ref openAttemptsB) == 1)
                        throw new InvalidOperationException("WebView2 creation failed");
                    return Task.CompletedTask;
                });

            await failOpenCoord.StartAsync(launcherB);
            Assert.False(failOpenCoord.HasOpenedMainWindow);
            Assert.Single(launcherB.Errors);
            Assert.Contains("WebView2 creation failed", launcherB.Errors[0].Message);

            // Retry recovers cleanly
            await failOpenCoord.RetryAsync(launcherB);
            Assert.True(failOpenCoord.HasOpenedMainWindow);
            Assert.Equal(2, openAttemptsB);
        }

        [Fact]
        public async Task Coordinator_ActivationInsideLauncherThenValidEvent_TransitionsOnceToFullMainWindow()
        {
            var launcher = new RecordingLauncherView();
            EventHandler<LicenseStateSnapshot>? subscribed = null;
            int openCount = 0;
            bool? openedCompact = null;
            var mainWindowOpenedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var current = new LicenseStateSnapshot { Status = LicenseActivationStatus.Unactivated, IsLicensed = false };
            var coordinator = new StartupFlowCoordinator(
                startBackendAsync: () => Task.FromResult(true),
                getBackendFailureReason: () => null,
                getCurrentLicenseState: () => current,
                waitForInitialLicenseAsync: _ => Task.FromResult(current),
                retryLicenseCheckAsync: _ => Task.FromResult(current),
                subscribeLicenseChanged: h => subscribed += h,
                unsubscribeLicenseChanged: h => subscribed -= h,
                beforeBackendStart: () => { },
                openMainWindowAsync: compact =>
                {
                    Interlocked.Increment(ref openCount);
                    openedCompact = compact;
                    mainWindowOpenedSignal.TrySetResult(true);
                    return Task.CompletedTask;
                });

            await coordinator.StartAsync(launcher);
            Assert.Equal(0, openCount);
            Assert.False(coordinator.HasOpenedMainWindow);
            Assert.Single(launcher.Activations);

            // Failed key attempt updates activation panel inside the same launcher without opening MainWindow
            current = new LicenseStateSnapshot { Status = LicenseActivationStatus.InvalidKey, IsLicensed = false, FailureReason = "Invalid key" };
            subscribed?.Invoke(null, current);
            Assert.Equal(0, openCount);
            Assert.Equal(2, launcher.Activations.Count);
            Assert.Equal(LicenseActivationStatus.InvalidKey, launcher.Activations[1].Status);

            // Successful activation transitions smoothly once to MainWindow even if duplicate Active events arrive
            current = new LicenseStateSnapshot { Status = LicenseActivationStatus.Active, IsLicensed = true };
            subscribed?.Invoke(null, current);
            subscribed?.Invoke(null, current);

            await mainWindowOpenedSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, openCount);
            Assert.Equal(false, openedCompact);
            Assert.True(coordinator.HasOpenedMainWindow);
            Assert.Contains(launcher.Steps, s => s.Status == "Preparing Application");
        }
    }
}
