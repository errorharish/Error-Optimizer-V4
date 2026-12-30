using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Memory;
using Xunit;

namespace BiosOptimizer.Core.Tests;

[CollectionDefinition("AutoOptimizeSerial", DisableParallelization = true)]
public class AutoOptimizeSerialCollection { }

[Collection("AutoOptimizeSerial")]
public class AutoOptimizeE2ETests : IDisposable
{
    private readonly AutoOptimizeConfig _origConfig;
    private readonly UnifiedAppSettings _origSettings;
    private readonly AutoOptimizeRuntimeState _origRuntime;

    public AutoOptimizeE2ETests()
    {
        _origConfig = AutoOptimizeEngine.Instance.LoadConfig();
        _origSettings = UnifiedSettingsStore.LoadSafe();
        _origRuntime = AutoOptimizeEngine.Instance.LoadRuntime();
    }

    public void Dispose()
    {
        try { AutoOptimizeEngine.Instance.SaveConfig(_origConfig); } catch { }
        try { UnifiedSettingsStore.Save(_origSettings); } catch { }
        try
        {
            if (_origRuntime.NextRunUtc.HasValue)
                AutoOptimizeEngine.Instance.SetNextRunUtc(_origRuntime.NextRunUtc);
        }
        catch { }
    }

    [Fact]
    public void SaveConfigAndSyncUnifiedSettings_PersistsScheduleAndRecoversAcrossRestart()
    {
        var cfg = new AutoOptimizeConfig
        {
            Enabled = true,
            Paused = false,
            IntervalMin = 45,
            RunOnWindowsStartup = true,
            StartupPolicy = "after-delay",
            CloseBehavior = "background",
            Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
        };

        var saved = AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg);
        Assert.True(saved.Enabled);
        Assert.Equal(45, saved.IntervalMin);

        var us = UnifiedSettingsStore.LoadSafe();
        Assert.True(us.AutoOptimizationEnabled);
        Assert.Equal(45, us.MonitoringInterval);
        Assert.True(us.Policies.AutoOptimize);

        var snap = AutoOptimizeEngine.Instance.GetStateSnapshot();
        Assert.Equal("Enabled", snap.Status);
        Assert.NotNull(snap.NextRunUtc);

        // Simulate service restart during same boot session: persisted NextRunUtc recovers cleanly
        var recovered = AutoOptimizeEngine.Instance.EvaluateBootAndRecoverRuntime(us);
        Assert.False(recovered.SuspendedByClose);
        Assert.NotNull(recovered.NextRunUtc);

        // Disabling immediately clears NextRunUtc and unsets Enabled
        cfg.Enabled = false;
        var disabled = AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg);
        Assert.False(disabled.Enabled);
        var snapDisabled = AutoOptimizeEngine.Instance.GetStateSnapshot();
        Assert.Equal("Disabled", snapDisabled.Status);
        Assert.Null(snapDisabled.NextRunUtc);
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public async Task PolicyEvaluatorAndEngine_RespectSafeOnly_LightProfile_And_RecycleConfirm()
    {
        var cfg = new AutoOptimizeConfig
        {
            Enabled = true,
            Paused = false,
            SafeOnly = true,
            RecycleConfirm = true,
            SkipRecentTemp = true,
            Profile = "Balanced",
            Tasks = new List<string>
            {
                AutoOptimizeTaskIds.SysShader,
                AutoOptimizeTaskIds.RecycleBin,
                AutoOptimizeTaskIds.SysDns
            }
        };
        AutoOptimizeEngine.Instance.SaveConfig(cfg);

        // Unattended scheduled run must skip LOW-risk SysShader and CONFIRM-risk RecycleBin
        var entry = await AutoOptimizeEngine.Instance.ExecuteAsync("Schedule", cfg.Tasks, manualRecycleConfirmed: false);
        var shader = entry.Tasks.FirstOrDefault(t => t.Id == AutoOptimizeTaskIds.SysShader);
        var recycle = entry.Tasks.FirstOrDefault(t => t.Id == AutoOptimizeTaskIds.RecycleBin);
        var dns = entry.Tasks.FirstOrDefault(t => t.Id == AutoOptimizeTaskIds.SysDns);

        Assert.NotNull(shader);
        Assert.Equal("Skipped", shader!.Outcome);
        Assert.NotNull(recycle);
        Assert.Equal("Skipped", recycle!.Outcome);
        Assert.NotNull(dns);
        Assert.Equal("Completed", dns!.Outcome);

        // Even with SafeOnly = false, Light profile must skip unattended shader cache clearing
        cfg.SafeOnly = false;
        cfg.Profile = "Light";
        AutoOptimizeEngine.Instance.SaveConfig(cfg);
        var lightEntry = await AutoOptimizeEngine.Instance.ExecuteAsync("Schedule", new[] { AutoOptimizeTaskIds.SysShader }, manualRecycleConfirmed: false);
        Assert.Equal("Skipped", lightEntry.Tasks[0].Outcome);
    }

    [Fact]
    public async Task NotifyAppExit_HonorsStopExitRunAndBackgroundPolicies()
    {
        var baseCfg = new AutoOptimizeConfig
        {
            Enabled = true,
            Paused = false,
            IntervalMin = 15,
            CloseBehavior = "stop",
            RecycleConfirm = true,
            Tasks = new List<string> { AutoOptimizeTaskIds.SysDns, AutoOptimizeTaskIds.RecycleBin }
        };
        AutoOptimizeEngine.Instance.SaveConfig(baseCfg);

        var exitStopSnap = await AutoOptimizeEngine.Instance.NotifyAppExitAsync();
        Assert.Equal("Suspended", exitStopSnap.Status);
        Assert.True(exitStopSnap.SuspendedByClose);
        Assert.Null(exitStopSnap.NextRunUtc);

        // Relaunch clears SuspendedByClose
        var relaunchSnap = await AutoOptimizeEngine.Instance.NotifyAppLaunchAsync();
        Assert.False(relaunchSnap.SuspendedByClose);
        Assert.Equal("Enabled", relaunchSnap.Status);
        Assert.NotNull(relaunchSnap.NextRunUtc);

        // Background mode keeps NextRunUtc scheduled after closing
        baseCfg.CloseBehavior = "background";
        AutoOptimizeEngine.Instance.SaveConfig(baseCfg);
        var exitBgSnap = await AutoOptimizeEngine.Instance.NotifyAppExitAsync();
        Assert.False(exitBgSnap.SuspendedByClose);
        Assert.Equal("Enabled", exitBgSnap.Status);
        Assert.NotNull(exitBgSnap.NextRunUtc);
    }

    [Fact]
    public async Task ScanTasksAsync_EnumeratesAll10TasksWithHonestStatus()
    {
        var scan = await AutoOptimizeEngine.Instance.ScanTasksAsync();
        Assert.Equal(10, scan.Count);
        foreach (var id in AutoOptimizeTaskIds.All)
        {
            Assert.Contains(scan, item => item.Id == id);
        }
    }

    [Fact]
    public void WindowsMemoryListProvider_QueriesNativeKernelStandbyMemory()
    {
        var provider = new WindowsMemoryListProvider();
        var snap = provider.GetCurrentSnapshot();
        Assert.True(snap.IsNativeKernelQueried, "NtQuerySystemInformation(80) must succeed with 176+ byte SYSTEM_MEMORY_LIST_INFORMATION struct.");
        Assert.True(snap.StandbyCacheBytes >= 0);
        Assert.True(snap.LowPriorityStandbyBytes >= 0);
        Assert.True(snap.LowPriorityStandbyBytes <= snap.StandbyCacheBytes);
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public async Task ThoroughProfile_UsesAggressiveAgeCutoff_WhileLightAndSkipRecentPreserveRecentFiles()
    {
        var disposableDir = Path.Combine(Path.GetTempPath(), $"eo_prof_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(disposableDir);
        var file2h = Path.Combine(disposableDir, "age_2h.tmp");
        try
        {
            File.WriteAllBytes(file2h, new byte[2048]);
            var ts2h = DateTime.UtcNow.AddHours(-2);
            File.SetCreationTimeUtc(file2h, ts2h);
            File.SetLastWriteTimeUtc(file2h, ts2h);

            // Light with SkipRecentTemp=false still uses -6h conservative cutoff (so 2h file stays intact)
            var lightCfg = new AutoOptimizeConfig
            {
                Enabled = true,
                Profile = "Light",
                SkipRecentTemp = false,
                SafeOnly = false,
                Tasks = new List<string> { AutoOptimizeTaskIds.TempUser }
            };
            AutoOptimizeEngine.Instance.SaveConfig(lightCfg);
            await AutoOptimizeEngine.Instance.ExecuteAsync("Manual", lightCfg.Tasks);
            Assert.True(File.Exists(file2h), "2-hour temp file must be preserved under Light profile (-6h cutoff).");

            // Thorough with SkipRecentTemp=false removes even recent eligible temp files (excluding 24h lock only when SkipRecentTemp=true)
            var thoroughCfg = new AutoOptimizeConfig
            {
                Enabled = true,
                Profile = "Thorough",
                SkipRecentTemp = false,
                SafeOnly = false,
                Tasks = new List<string> { AutoOptimizeTaskIds.TempUser }
            };
            AutoOptimizeEngine.Instance.SaveConfig(thoroughCfg);
            var thoroughEntry = await AutoOptimizeEngine.Instance.ExecuteAsync("Manual", thoroughCfg.Tasks);
            Assert.False(File.Exists(file2h), "2-hour temp file must be removed under Thorough profile when SkipRecentTemp is false.");
            Assert.Equal("OPTIMIZED", thoroughEntry.Tasks[0].Result);
            Assert.True(thoroughEntry.Tasks[0].BytesReclaimed >= 2048);
        }
        finally
        {
            try
            {
                if (Directory.Exists(disposableDir))
                    Directory.Delete(disposableDir, true);
            }
            catch { }
        }
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public async Task ExecuteAsync_PopulatesStructuredEvidence_AndSeparatesScheduledVsManualRuns()
    {
        var disposableDir = Path.Combine(Path.GetTempPath(), $"eo_autoopt_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(disposableDir);
        var agedFile = Path.Combine(disposableDir, "aged_payload.tmp");
        try
        {
            var payload = new byte[4096];
            Array.Fill(payload, (byte)'A');
            File.WriteAllBytes(agedFile, payload);
            var oldUtc = DateTime.UtcNow.AddHours(-48);
            File.SetCreationTimeUtc(agedFile, oldUtc);
            File.SetLastWriteTimeUtc(agedFile, oldUtc);

            var entry1 = await AutoOptimizeEngine.Instance.ExecuteAsync(
                "Manual",
                new List<string> { AutoOptimizeTaskIds.TempUser });

            var task1 = Assert.Single(entry1.Tasks);
            Assert.Equal(AutoOptimizeTaskIds.TempUser, task1.Id);
            Assert.True(task1.Discovered);
            Assert.True(task1.Eligible);
            Assert.True(task1.Started);
            Assert.True(task1.Completed);
            Assert.True(task1.ReadbackVerified);
            Assert.True(task1.ChangesApplied);
            Assert.True(task1.BytesReclaimed >= 4096, $"Expected >=4096 bytes reclaimed, got {task1.BytesReclaimed}");
            Assert.True(task1.ItemsProcessed >= 1);
            Assert.Equal("OPTIMIZED", task1.Result);
            Assert.False(File.Exists(agedFile));
            Assert.False(string.IsNullOrWhiteSpace(task1.BeforeState));
            Assert.False(string.IsNullOrWhiteSpace(task1.AfterState));

            // Scheduled run on an empty disposable/DNS or temp-user scope proves LastScheduledRun stays separate from LastManualRun
            var entry2 = await AutoOptimizeEngine.Instance.ExecuteAsync(
                "Schedule",
                new List<string> { AutoOptimizeTaskIds.SysDns });
            var task2 = Assert.Single(entry2.Tasks);
            Assert.True(task2.Discovered);
            Assert.True(task2.Completed);
            Assert.Contains(task2.Result, new[] { "OPTIMIZED", "ALREADY_OPTIMAL", "NO_CHANGE_REQUIRED", "UNAVAILABLE", "REQUIRES_ADMIN" });

            var snap = AutoOptimizeEngine.Instance.GetStateSnapshot();
            Assert.NotNull(snap.LastManualRun);
            Assert.Equal("Manual", snap.LastManualRun!.Trigger);
            Assert.NotNull(snap.LastScheduledRun);
            Assert.Equal("Schedule", snap.LastScheduledRun!.Trigger);
        }
        finally
        {
            try
            {
                if (Directory.Exists(disposableDir))
                    Directory.Delete(disposableDir, true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task MultiCycleScheduler_RearmsNextRunUtc_AndHandlesIntervalChangePauseResumeDisable()
    {
        var engine = AutoOptimizeEngine.Instance;

        // Test A: 1-minute interval multi-cycle re-arming
        var cfg1m = new AutoOptimizeConfig
        {
            Enabled = true,
            Paused = false,
            IntervalMin = 1,
            Tasks = new List<string> { AutoOptimizeTaskIds.SysDns },
            CloseBehavior = "background"
        };
        var settings = new UnifiedAppSettings { AutoOptimizationEnabled = true };
        engine.SaveConfigAndSyncUnifiedSettings(cfg1m);

        var snap0 = engine.GetStateSnapshot();
        Assert.Equal("Enabled", snap0.Status);
        Assert.NotNull(snap0.NextRunUtc);
        Assert.InRange((snap0.NextRunUtc!.Value - DateTime.UtcNow).TotalSeconds, 45, 70);

        // Cycle 1 becomes due -> executes -> re-arms Cycle 2
        engine.SetNextRunUtc(DateTime.UtcNow.AddSeconds(-2));
        Assert.True(engine.TrySelectDueScheduledRun(settings, out string trig1, out var tasks1));
        var entry1 = await engine.ExecuteAsync(trig1, tasks1);
        Assert.NotNull(entry1);

        var snap1 = engine.GetStateSnapshot();
        Assert.NotNull(snap1.LastRunUtc);
        Assert.NotNull(snap1.NextRunUtc);
        Assert.InRange((snap1.NextRunUtc!.Value - DateTime.UtcNow).TotalSeconds, 45, 70);
        Assert.False(engine.TrySelectDueScheduledRun(settings, out _, out _));

        // Cycle 2 becomes due -> executes -> re-arms Cycle 3
        engine.SetNextRunUtc(DateTime.UtcNow.AddSeconds(-2));
        Assert.True(engine.TrySelectDueScheduledRun(settings, out string trig2, out var tasks2));
        var entry2 = await engine.ExecuteAsync(trig2, tasks2);
        Assert.NotNull(entry2);

        var snap2 = engine.GetStateSnapshot();
        Assert.NotNull(snap2.LastRunUtc);
        Assert.True(snap2.LastRunUtc!.Value >= snap1.LastRunUtc!.Value);
        Assert.NotNull(snap2.NextRunUtc);
        Assert.InRange((snap2.NextRunUtc!.Value - DateTime.UtcNow).TotalSeconds, 45, 70);

        // Test B: Switch interval to 5 minutes -> verify future deadline updates & cycle re-arms at 5 min
        cfg1m.IntervalMin = 5;
        engine.SaveConfigAndSyncUnifiedSettings(cfg1m);
        var snap5m = engine.GetStateSnapshot();
        Assert.Equal(5, snap5m.Config.IntervalMin);
        Assert.NotNull(snap5m.NextRunUtc);
        Assert.InRange((snap5m.NextRunUtc!.Value - DateTime.UtcNow).TotalMinutes, 4.7, 5.2);

        engine.SetNextRunUtc(DateTime.UtcNow.AddSeconds(-2));
        Assert.True(engine.TrySelectDueScheduledRun(settings, out string trig5, out var tasks5));
        await engine.ExecuteAsync(trig5, tasks5);
        var snap5mAfter = engine.GetStateSnapshot();
        Assert.NotNull(snap5mAfter.NextRunUtc);
        Assert.InRange((snap5mAfter.NextRunUtc!.Value - DateTime.UtcNow).TotalMinutes, 4.7, 5.2);

        // Test C: Stale past NextRunUtc recovery in SaveConfig
        engine.SetNextRunUtc(DateTime.UtcNow.AddSeconds(-30));
        engine.SaveConfig(cfg1m);
        var snapRecovered = engine.GetStateSnapshot();
        Assert.NotNull(snapRecovered.NextRunUtc);
        Assert.InRange((snapRecovered.NextRunUtc!.Value - DateTime.UtcNow).TotalMinutes, 4.7, 5.2);

        // Pause -> NextRunUtc cleared, not due
        cfg1m.Paused = true;
        engine.SaveConfig(cfg1m);
        var snapPaused = engine.GetStateSnapshot();
        Assert.Equal("Paused", snapPaused.Status);
        Assert.Null(snapPaused.NextRunUtc);
        Assert.False(engine.TrySelectDueScheduledRun(settings, out _, out _));

        // Resume -> NextRunUtc re-armed in the future
        cfg1m.Paused = false;
        engine.SaveConfig(cfg1m);
        var snapResumed = engine.GetStateSnapshot();
        Assert.Equal("Enabled", snapResumed.Status);
        Assert.NotNull(snapResumed.NextRunUtc);
        Assert.InRange((snapResumed.NextRunUtc!.Value - DateTime.UtcNow).TotalMinutes, 4.7, 5.2);

        // Disable -> NextRunUtc cleared, not due
        cfg1m.Enabled = false;
        engine.SaveConfigAndSyncUnifiedSettings(cfg1m);
        var snapDisabled = engine.GetStateSnapshot();
        Assert.Equal("Disabled", snapDisabled.Status);
        Assert.Null(snapDisabled.NextRunUtc);
        Assert.False(engine.TrySelectDueScheduledRun(settings, out _, out _));

        // Re-enable -> NextRunUtc re-armed
        cfg1m.Enabled = true;
        engine.SaveConfigAndSyncUnifiedSettings(cfg1m);
        var snapReenabled = engine.GetStateSnapshot();
        Assert.Equal("Enabled", snapReenabled.Status);
        Assert.NotNull(snapReenabled.NextRunUtc);
        Assert.InRange((snapReenabled.NextRunUtc!.Value - DateTime.UtcNow).TotalMinutes, 4.7, 5.2);
    }
}
