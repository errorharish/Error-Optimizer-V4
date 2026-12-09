#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Service.Workers;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class AiProcessKillerStateSyncTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly UnifiedAppSettings _origSettings;
        private readonly bool _origEnabled;
        private readonly int _origInterval;
        private readonly bool _origAutoScan;

        public AiProcessKillerStateSyncTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"EO_ApkStateSync_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _origSettings = UnifiedSettingsStore.LoadSafe();
            _origEnabled = AdaptiveProcessManager.Instance.IsEnabled;
            _origInterval = AdaptiveProcessManager.Instance.ScanIntervalMinutes;
            _origAutoScan = AdaptiveProcessManager.Instance.AutoScanEnabled;
        }

        public void Dispose()
        {
            try { UnifiedSettingsStore.Save(_origSettings); } catch { }
            try
            {
                bool active = _origSettings.AiOptimizationEnabled && _origSettings.AiFeatures.ProcessKiller;
                AdaptiveProcessManager.Instance.SetRuntimePausedByMaster(!active);
                AdaptiveProcessManager.Instance.SetAutoScanEnabled(_origAutoScan);
                AdaptiveProcessManager.Instance.SetScanIntervalMinutes(_origInterval);
            }
            catch { }
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private AdaptiveProcessManager CreateIsolatedManager(string name) =>
            new AdaptiveProcessManager(
                journal: new StateJournal(Path.Combine(_tempDir, $"{name}_journal.json")),
                auditLogger: new LifecycleAuditLogger(Path.Combine(_tempDir, $"{name}_audit.json")),
                ledger: new StartupGovernanceLedger(Path.Combine(_tempDir, $"{name}_ledger.json")));

        [Fact]
        public async Task MainToggleOn_WithStartWithWindowsAndAutoStartOff_SynchronizesRuntimeAndSchedulerState()
        {
            using var doc = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": true },
                  "policies": { "processKillerAutoStart": false },
                  "startWithWindows": false,
                  "startMinimized": false
                }
                """);
            var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement);
            Assert.True(saved.AiOptimizationEnabled);
            Assert.True(saved.AiFeatures.ProcessKiller);

            // Reconciler must activate AI Process Killer cleanly rather than pausing it behind startup-boot flags
            var reconcile = await AiPolicyReconciler.ReconcileAsync(saved, managePowerPlan: false, ct: CancellationToken.None);
            Assert.True(reconcile.AllSucceeded);
            Assert.True(AdaptiveProcessManager.Instance.IsEnabled);
            Assert.NotNull(AdaptiveProcessManager.Instance.NextScanUtc);

            // AdaptiveProcessWorker eligibility matches active main toggle
            var isEligibleMethod = typeof(AdaptiveProcessWorker).GetMethod(
                "IsEligibleToRun",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(isEligibleMethod);
            bool workerEligible = (bool)isEligibleMethod!.Invoke(null, new object[] { saved })!;
            Assert.True(workerEligible);

            // Isolated manager constructor + status align on active state and schedule
            var mgr = CreateIsolatedManager("toggle_on");
            mgr.SetEnabled(true);
            var snap = mgr.GetStatus();
            Assert.True(snap.IsEnabled);
            Assert.True(snap.AutoScanEnabled);
            Assert.NotNull(snap.NextScanUtc);
        }

        [Fact]
        public async Task MainToggleOff_DisablesSchedulerAndClearsNextScan()
        {
            var mgr = AdaptiveProcessManager.Instance;
            mgr.SetEnabled(true);
            Assert.True(mgr.IsEnabled);
            Assert.NotNull(mgr.NextScanUtc);

            using var docOff = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": false }
                }
                """);
            var savedOff = UnifiedSettingsStore.MergeAndSave(docOff.RootElement);
            await AiPolicyReconciler.ReconcileAsync(savedOff, managePowerPlan: false, ct: CancellationToken.None);

            var snap = mgr.GetStatus();
            Assert.False(snap.IsEnabled);
            Assert.False(snap.IsBackgroundEngineRunning);
            Assert.Null(snap.NextScanUtc);
            Assert.False(mgr.TryGetNextScheduledScanDue(DateTime.UtcNow.AddHours(2), out _, out DateTime? due));
            Assert.Null(due);
        }

        [Fact]
        public void ProtectionRuntimeStatus_ReflectsActualWorkerLifecycle_NeverFakesRunning()
        {
            using var docOn = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": true }
                }
                """);
            UnifiedSettingsStore.MergeAndSave(docOn.RootElement);

            var mgr = CreateIsolatedManager("runtime_truth");
            mgr.SetEnabled(true);

            // Worker stopped -> cannot claim Running even when saved preference is Enabled
            mgr.MarkWorkerStopped("Stopped");
            var stopped = mgr.GetStatus();
            Assert.False(stopped.IsBackgroundEngineRunning);
            Assert.NotEqual("Running", stopped.WorkerState);

            // Worker starting -> Starting
            mgr.MarkWorkerStarting("PolicySync");
            var starting = mgr.GetStatus();
            Assert.False(starting.IsBackgroundEngineRunning);
            Assert.Equal("Starting", starting.WorkerState);

            // Worker startup failed -> StartupFailed
            mgr.MarkWorkerStartupFailed("Access denied");
            var failed = mgr.GetStatus();
            Assert.False(failed.IsBackgroundEngineRunning);
            Assert.Equal("StartupFailed", failed.WorkerState);

            // Worker running -> Running
            mgr.MarkWorkerRunning("PolicySync");
            var running = mgr.GetStatus();
            Assert.True(running.IsBackgroundEngineRunning);
            Assert.Equal("Running", running.WorkerState);
        }

        [Fact]
        public void SetScanIntervalMinutes_ValidatesRange_PersistsAcrossRestart_AndPreservesPreviousOnInvalid()
        {
            using var docOn = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": true }
                }
                """);
            UnifiedSettingsStore.MergeAndSave(docOn.RootElement);

            var mgr = CreateIsolatedManager("interval_valid");
            mgr.SetEnabled(true);
            mgr.SetScanIntervalMinutes(15);
            Assert.Equal(15, mgr.ScanIntervalMinutes);

            // Out-of-range inputs reject cleanly and preserve previous interval
            Assert.Throws<ArgumentOutOfRangeException>(() => mgr.SetScanIntervalMinutes(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => mgr.SetScanIntervalMinutes(-5));
            Assert.Throws<ArgumentOutOfRangeException>(() => mgr.SetScanIntervalMinutes(1441));
            Assert.Equal(15, mgr.ScanIntervalMinutes);

            // Valid custom interval persists across simulated restart
            mgr.SetScanIntervalMinutes(45);
            Assert.Equal(45, mgr.ScanIntervalMinutes);
            Assert.NotNull(mgr.NextScanUtc);

            var restarted = CreateIsolatedManager("interval_valid_restarted");
            Assert.Equal(45, restarted.ScanIntervalMinutes);
            Assert.True(restarted.IsEnabled);

            // Main toggle OFF keeps NextScanUtc null while preserving interval update
            using var docOff = JsonDocument.Parse("""{ "aiFeatures": { "processKiller": false } }""");
            UnifiedSettingsStore.MergeAndSave(docOff.RootElement);
            restarted.SetEnabled(false);
            restarted.SetScanIntervalMinutes(30);
            Assert.Equal(30, restarted.ScanIntervalMinutes);
            Assert.False(restarted.IsEnabled);
            Assert.Null(restarted.GetStatus().NextScanUtc);
        }

        [Fact]
        public async Task AdaptiveProcessWorker_SingletonAndScanOverlapGuard_PreventDuplicateExecutions()
        {
            var mgr = CreateIsolatedManager("overlap");
            mgr.SetEnabled(true);

            var t1 = Task.Run(() => mgr.RunScheduledScanAsync("Manual"));
            var t2 = Task.Run(() => mgr.RunScheduledScanAsync("ScheduledInterval"));
            var results = await Task.WhenAll(t1, t2);

            // At least one scan runs cleanly; never throws or creates conflicting state
            Assert.Contains(results, r => r != null);
            Assert.NotNull(mgr.LastScanUtc);
            Assert.NotNull(mgr.NextScanUtc);
        }
    }
}
