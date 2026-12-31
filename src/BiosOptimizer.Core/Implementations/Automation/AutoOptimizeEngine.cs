#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Storage;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.Implementations.Automation;

/// <summary>
/// Headless recurring maintenance engine implementing all 10 Auto Optimize tasks, running-browser lock guards,
/// 24-hour file age protection, newest crash-dump preservation, overlap synchronization, and atomic config/history stores.
/// </summary>
public sealed class AutoOptimizeEngine
{
    private static readonly Lazy<AutoOptimizeEngine> _instance = new(() => new AutoOptimizeEngine());
    public static AutoOptimizeEngine Instance => _instance.Value;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ValidTaskIds = new(AutoOptimizeTaskIds.All, StringComparer.OrdinalIgnoreCase);

    private readonly object _fileLock = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly SemaphoreSlim _scheduleSignal = new(0, int.MaxValue);

    private bool _isRunning;
    private bool _hasQueuedRun;
    private DateTime? _nextRunUtc;
    private AutoOptimizeActiveRunState? _activeRun;
    private CancellationTokenSource? _activeRunCts;
    private CancellationTokenSource? _queueCts;

    public static string RootDirectory =>
        BiosOptimizer.Core.Common.AppEnvironment.ResolveWritableDataDirectory();

    public static string ConfigPath => Path.Combine(RootDirectory, "auto-optimize.config.json");
    public static string HistoryPath => Path.Combine(RootDirectory, "auto-optimize-history.json");
    public static string RuntimePath => Path.Combine(RootDirectory, "auto-optimize.runtime.json");

    public static string GetTaskDisplayName(string id) => id switch
    {
        AutoOptimizeTaskIds.TempWindows => "Windows temporary files",
        AutoOptimizeTaskIds.TempUser => "Current user temporary files",
        AutoOptimizeTaskIds.TempCrash => "Crash dumps & error reports",
        AutoOptimizeTaskIds.MemStandby => "Empty Standby List",
        AutoOptimizeTaskIds.BrowserChrome => "Google Chrome cache",
        AutoOptimizeTaskIds.BrowserEdge => "Microsoft Edge cache",
        AutoOptimizeTaskIds.BrowserFirefox => "Mozilla Firefox cache",
        AutoOptimizeTaskIds.RecycleBin => "Empty Recycle Bin",
        AutoOptimizeTaskIds.SysShader => "DirectX shader cache",
        AutoOptimizeTaskIds.SysDns => "Flush DNS resolver cache",
        _ => id
    };

    private static DateTime GetCurrentBootTimeUtc()
    {
        try
        {
            return DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        }
        catch
        {
            return DateTime.UtcNow;
        }
    }

    private DateTime _lastHeartbeatUtc = DateTime.MinValue;
    private string _lastHeartbeatOwner = "";
    private bool _lastHeartbeatActive;
    private string? _lastHeartbeatError;
    private DateTime _lastHeartbeatDiskFlushUtc = DateTime.MinValue;
    private AutoOptimizeRuntimeState? _cachedRuntime;
    private (bool Exists, long LastWriteTicks, long Length) _cachedRuntimeStamp;

    public AutoOptimizeRuntimeState LoadRuntime()
    {
        lock (_fileLock)
        {
            try
            {
                var fi = new FileInfo(RuntimePath);
                var stamp = (fi.Exists, fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0L, fi.Exists ? fi.Length : 0L);
                AutoOptimizeRuntimeState rt;
                if (_cachedRuntime != null && _cachedRuntimeStamp == stamp)
                {
                    rt = CloneRuntime(_cachedRuntime);
                }
                else if (!fi.Exists)
                {
                    rt = new AutoOptimizeRuntimeState();
                    _cachedRuntime = CloneRuntime(rt);
                    _cachedRuntimeStamp = stamp;
                }
                else
                {
                    string json = File.ReadAllText(RuntimePath);
                    rt = string.IsNullOrWhiteSpace(json)
                        ? new AutoOptimizeRuntimeState()
                        : (JsonSerializer.Deserialize<AutoOptimizeRuntimeState>(json, _jsonOptions) ?? new AutoOptimizeRuntimeState());
                    _cachedRuntime = CloneRuntime(rt);
                    _cachedRuntimeStamp = stamp;
                }

                if (_lastHeartbeatUtc > (rt.SchedulerHeartbeatUtc ?? DateTime.MinValue))
                {
                    rt.SchedulerHeartbeatUtc = _lastHeartbeatUtc;
                    rt.SchedulerOwner = _lastHeartbeatOwner;
                    rt.SchedulerActive = _lastHeartbeatActive;
                    if (_lastHeartbeatError != null || _lastHeartbeatActive)
                        rt.LastError = _lastHeartbeatError;
                }
                return rt;
            }
            catch
            {
                return new AutoOptimizeRuntimeState();
            }
        }
    }

    private static AutoOptimizeRuntimeState CloneRuntime(AutoOptimizeRuntimeState src) => new()
    {
        NextRunUtc = src.NextRunUtc,
        SuspendedByClose = src.SuspendedByClose,
        AppOpen = src.AppOpen,
        LastBootUtc = src.LastBootUtc,
        LastStartupRunBootUtc = src.LastStartupRunBootUtc,
        SchedulerOwner = src.SchedulerOwner,
        SchedulerActive = src.SchedulerActive,
        SchedulerHeartbeatUtc = src.SchedulerHeartbeatUtc,
        LastError = src.LastError,
        ConfigVersion = src.ConfigVersion
    };

    private void SaveRuntime(AutoOptimizeRuntimeState runtime)
    {
        _nextRunUtc = runtime.NextRunUtc;
        WriteAtomicJson(RuntimePath, runtime);
        var fi = new FileInfo(RuntimePath);
        _cachedRuntime = CloneRuntime(runtime);
        _cachedRuntimeStamp = (fi.Exists, fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0L, fi.Exists ? fi.Length : 0L);
    }

    private AutoOptimizeRuntimeState UpdateRuntime(Action<AutoOptimizeRuntimeState> mutate)
    {
        lock (_fileLock)
        {
            var rt = LoadRuntime();
            mutate(rt);
            SaveRuntime(rt);
            return rt;
        }
    }

    public void SignalScheduleChanged()
    {
        try { _scheduleSignal.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task<bool> WaitForScheduleChangeAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await _scheduleSignal.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void RecordSchedulerHeartbeat(string owner, bool active, string? lastError = null)
    {
        DateTime now = DateTime.UtcNow;
        bool stateChanged;
        bool diskFlushDue;

        lock (_fileLock)
        {
            stateChanged = !string.Equals(_lastHeartbeatOwner, owner, StringComparison.Ordinal) ||
                           _lastHeartbeatActive != active ||
                           !string.Equals(_lastHeartbeatError, lastError, StringComparison.Ordinal);
            diskFlushDue = stateChanged || (now - _lastHeartbeatDiskFlushUtc) >= TimeSpan.FromSeconds(60);

            _lastHeartbeatUtc = now;
            _lastHeartbeatOwner = owner;
            _lastHeartbeatActive = active;
            if (lastError != null || active)
                _lastHeartbeatError = lastError;

            if (!diskFlushDue)
                return;

            _lastHeartbeatDiskFlushUtc = now;
        }

        UpdateRuntime(rt =>
        {
            rt.SchedulerOwner = owner;
            rt.SchedulerActive = active;
            rt.SchedulerHeartbeatUtc = now;
            if (lastError != null || active)
                rt.LastError = lastError;
        });
    }

    public AutoOptimizeConfig LoadConfig()
    {
        lock (_fileLock)
        {
            try
            {
                string readPath = BiosOptimizer.Core.Common.AppEnvironment.ResolveDataReadPath("auto-optimize.config.json");
                if (!File.Exists(readPath))
                    return SanitizeConfig(new AutoOptimizeConfig());

                string json = File.ReadAllText(readPath);
                if (string.IsNullOrWhiteSpace(json))
                    return SanitizeConfig(new AutoOptimizeConfig());

                return SanitizeConfig(JsonSerializer.Deserialize<AutoOptimizeConfig>(json, _jsonOptions));
            }
            catch
            {
                return SanitizeConfig(new AutoOptimizeConfig());
            }
        }
    }

    public AutoOptimizeConfig SaveConfig(AutoOptimizeConfig incoming)
    {
        var prev = LoadConfig();
        var sanitized = SanitizeConfig(incoming);
        WriteAtomicJson(ConfigPath, sanitized);

        UpdateRuntime(rt =>
        {
            rt.ConfigVersion++;
            rt.LastError = null;
            if (sanitized.Enabled && !sanitized.Paused)
            {
                rt.SuspendedByClose = false;
                bool intervalOrStateChanged =
                    !prev.Enabled ||
                    prev.Paused ||
                    prev.IntervalMin != sanitized.IntervalMin ||
                    !rt.NextRunUtc.HasValue ||
                    rt.NextRunUtc.Value < DateTime.UtcNow.AddSeconds(-5);

                if (intervalOrStateChanged)
                {
                    rt.NextRunUtc = DateTime.UtcNow.AddMinutes(sanitized.IntervalMin);
                }
            }
            else if (!sanitized.Enabled)
            {
                rt.SuspendedByClose = false;
                rt.NextRunUtc = null;
            }
            else
            {
                // Paused
                rt.NextRunUtc = null;
            }
        });

        if (!sanitized.Enabled)
        {
            _hasQueuedRun = false;
            try { _queueCts?.Cancel(); } catch { }
            try
            {
                if (_isRunning)
                {
                    if (!string.Equals(_activeRun?.Trigger, "Manual", StringComparison.OrdinalIgnoreCase))
                        _activeRunCts?.Cancel();
                }
            }
            catch { }
        }

        SignalScheduleChanged();
        return sanitized;
    }

    /// <summary>
    /// Atomically saves Auto Optimize configuration and keeps <see cref="Config.UnifiedSettingsStore"/> synchronized
    /// so settings toggles and Auto Optimize configuration share one authoritative truth.
    /// </summary>
    public AutoOptimizeConfig SaveConfigAndSyncUnifiedSettings(AutoOptimizeConfig incoming, string? hostExePath = null)
    {
        var saved = SaveConfig(incoming);
        try
        {
            var us = Config.UnifiedSettingsStore.LoadSafe();
            us.AutoOptimizationEnabled = saved.Enabled;
            us.MonitoringInterval = saved.IntervalMin;
            us.Policies.AutoOptimize = saved.Enabled && saved.RunOnWindowsStartup;
            if (!string.IsNullOrWhiteSpace(hostExePath))
                us.HostExecutablePath = hostExePath;
            Config.UnifiedSettingsStore.Save(us);
        }
        catch { }
        return saved;
    }

    public void SyncWithGlobalConfig(Config.UnifiedAppSettings settings)
    {
        if (settings == null) return;
        SyncWithGlobalConfig(settings.AutoOptimizationEnabled, 0);
    }

    public void SyncWithGlobalConfig(bool enabled, int _intervalMin)
    {
        var cfg = LoadConfig();
        if (enabled && cfg.Tasks.Count == 0)
            throw new InvalidOperationException("Select at least one maintenance task before enabling Auto Optimize.");

        bool changed = false;
        if (cfg.Enabled != enabled)
        {
            cfg.Enabled = enabled;
            if (enabled) cfg.Paused = false;
            changed = true;
        }
        // Note: AutoOptimizeConfig (auto-optimize.config.json) owns IntervalMin cleanly;
        // never let UnifiedSettings.MonitoringInterval overwrite a user's schedule interval.
        if (changed)
        {
            SaveConfig(cfg);
        }
    }

    /// <summary>
    /// Evaluates Windows boot vs service restart recovery without duplicating boot runs on SCM restarts.
    /// </summary>
    public AutoOptimizeRuntimeState EvaluateBootAndRecoverRuntime(Config.UnifiedAppSettings settings)
    {
        var cfg = LoadConfig();
        DateTime bootUtc = GetCurrentBootTimeUtc();

        return UpdateRuntime(rt =>
        {
            bool isColdBoot = !rt.LastBootUtc.HasValue || Math.Abs((bootUtc - rt.LastBootUtc.Value).TotalMinutes) > 2.0;
            var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg, rt.NextRunUtc, DateTime.UtcNow, rt.SuspendedByClose);

            if (isColdBoot)
            {
                rt.LastBootUtc = bootUtc;
                rt.AppOpen = false;

                if (eval.IsStartupEligible)
                {
                    rt.SuspendedByClose = false;
                    // Schedule promptly on cold boot when RunOnWindowsStartup/AutoOptimizationEnabled is active
                    // instead of suppressing after 15 minutes of uptime; "next-interval" explicitly waits for IntervalMin.
                    rt.NextRunUtc = eval.DelayStartupByInterval
                        ? (rt.NextRunUtc ?? DateTime.UtcNow.AddMinutes(cfg.IntervalMin))
                        : DateTime.UtcNow;
                }
                else if (cfg.Enabled && !cfg.Paused)
                {
                    bool keepAliveOnBoot =
                        string.Equals(cfg.CloseBehavior, "background", StringComparison.OrdinalIgnoreCase) ||
                        (settings.AutoOptimizationEnabled && settings.StartWithWindows && settings.StartMinimized);
                    if (keepAliveOnBoot)
                    {
                        rt.SuspendedByClose = false;
                        rt.NextRunUtc ??= DateTime.UtcNow.AddMinutes(cfg.IntervalMin);
                    }
                    else
                    {
                        rt.SuspendedByClose = true;
                        rt.NextRunUtc = null;
                    }
                }
                else
                {
                    rt.SuspendedByClose = false;
                    rt.NextRunUtc = null;
                }
            }
            else
            {
                // Same boot session (service restart/host restart): recover persisted NextRunUtc
                if (cfg.Enabled && !cfg.Paused && !rt.SuspendedByClose)
                {
                    if (!rt.NextRunUtc.HasValue)
                    {
                        rt.NextRunUtc = (eval.IsStartupEligible && !eval.DelayStartupByInterval && rt.LastStartupRunBootUtc != rt.LastBootUtc)
                            ? DateTime.UtcNow
                            : DateTime.UtcNow.AddMinutes(cfg.IntervalMin);
                    }
                }
                else
                {
                    rt.NextRunUtc = null;
                }
            }
        });
    }

    public bool TrySelectDueScheduledRun(
        Config.UnifiedAppSettings settings,
        out string trigger,
        out IReadOnlyList<string> tasks)
    {
        var cfg = LoadConfig();
        var rt = LoadRuntime();
        var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg, rt.NextRunUtc, DateTime.UtcNow, rt.SuspendedByClose);
        tasks = eval.SelectedTasks;

        if (!eval.ShouldRunScheduledTick)
        {
            trigger = string.Empty;
            return false;
        }

        bool isFirstBootStartup =
            eval.IsStartupEligible &&
            !eval.DelayStartupByInterval &&
            rt.LastBootUtc.HasValue &&
            rt.LastStartupRunBootUtc != rt.LastBootUtc;

        if (isFirstBootStartup)
        {
            UpdateRuntime(r => { r.LastStartupRunBootUtc = r.LastBootUtc; });
            trigger = "Windows startup";
        }
        else
        {
            trigger = "Schedule";
        }

        return true;
    }

    public static string GetCanonicalTargetForTask(string taskId) => taskId?.ToLowerInvariant() switch
    {
        AutoOptimizeTaskIds.TempWindows => "FileSystem:CleanupCategories:TempWindows",
        AutoOptimizeTaskIds.TempUser => "FileSystem:CleanupCategories:TempUser",
        AutoOptimizeTaskIds.TempCrash => "FileSystem:CleanupCategories:CrashDumps",
        AutoOptimizeTaskIds.MemStandby => "Memory:StandbyList",
        AutoOptimizeTaskIds.BrowserChrome => "FileSystem:CleanupCategories:BrowserChrome",
        AutoOptimizeTaskIds.BrowserEdge => "FileSystem:CleanupCategories:BrowserEdge",
        AutoOptimizeTaskIds.BrowserFirefox => "FileSystem:CleanupCategories:BrowserFirefox",
        AutoOptimizeTaskIds.RecycleBin => "FileSystem:CleanupCategories:RecycleBin",
        AutoOptimizeTaskIds.SysShader => "FileSystem:CleanupCategories:Shader",
        AutoOptimizeTaskIds.SysDns => "Network:DNS",
        _ => $"AutoOptimize:{taskId}"
    };

    /// <summary>
    /// Executes an Auto Optimization startup/sign-in cycle automatically when enabled, enforcing target deduplication
    /// and canonical verification counts, and ensuring subsequent interval runs remain scheduled.
    /// </summary>
    public async Task<StartupEngineExecutionSummary> ExecuteStartupAutoOptimizationAsync(
        string triggerSource,
        IReadOnlySet<string>? skipCanonicalTargets = null,
        CancellationToken ct = default,
        bool forceExecute = true)
    {
        var sw = Stopwatch.StartNew();
        var cfg = LoadConfig();
        var settings = Config.UnifiedSettingsStore.LoadSafe();
        EvaluateBootAndRecoverRuntime(settings);

        var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg);
        var summary = new StartupEngineExecutionSummary
        {
            EngineId = "AutoOptimization",
            Enabled = eval.ConfigEnabled && settings.AutoOptimizationEnabled
        };

        bool isAutomaticStartupTrigger =
            !string.IsNullOrWhiteSpace(triggerSource) &&
            !triggerSource.Contains("Manual", StringComparison.OrdinalIgnoreCase) &&
            !triggerSource.Contains("Settings", StringComparison.OrdinalIgnoreCase);

        if (!forceExecute && isAutomaticStartupTrigger &&
            (!settings.StartWithWindows || !settings.StartMinimized || !settings.AutoOptimizationEnabled || !eval.IsStartupEligible))
        {
            summary.Enabled = false;
            summary.Participated = false;
            summary.Status = "DISABLED";
            summary.Summary = !settings.StartWithWindows || !settings.StartMinimized
                ? "Disabled: Master Startup Gate (Start with Windows + Start Minimized) is closed."
                : (!settings.AutoOptimizationEnabled
                    ? "Disabled: Startup Auto Optimization permission is OFF."
                    : eval.Reason);
            sw.Stop();
            summary.DurationMs = sw.ElapsedMilliseconds;
            return summary;
        }

        if (!forceExecute)
        {
            var rt = LoadRuntime();
            DateTime bootUtc = GetCurrentBootTimeUtc();
            if (isAutomaticStartupTrigger &&
                rt.LastStartupRunBootUtc.HasValue &&
                Math.Abs((rt.LastStartupRunBootUtc.Value - bootUtc).TotalMinutes) <= 2.0)
            {
                summary.Participated = true;
                summary.Planned = eval.SelectedTasks.Count;
                summary.AlreadyOptimized = eval.SelectedTasks.Count;
                summary.Status = "ALREADY_OPTIMIZED";
                summary.CanonicalTargets = eval.SelectedTasks.Select(GetCanonicalTargetForTask).ToList();
                summary.Summary = $"Auto Optimization already executed for the current Windows boot cycle; next interval scheduled in {cfg.IntervalMin}m.";
                sw.Stop();
                summary.DurationMs = sw.ElapsedMilliseconds;
                return summary;
            }
        }

        if (!settings.AutoOptimizationEnabled || !eval.IsScheduleEligible)
        {
            summary.Enabled = false;
            summary.Participated = false;
            summary.Status = !settings.AutoOptimizationEnabled || !eval.ConfigEnabled ? "DISABLED" : "PARTIAL";
            summary.Summary = !settings.AutoOptimizationEnabled
                ? "Disabled: Startup Auto Optimization permission is OFF."
                : eval.Reason;
            sw.Stop();
            summary.DurationMs = sw.ElapsedMilliseconds;
            return summary;
        }

        summary.Participated = true;

        var tasksToRun = new List<string>();
        int dedupSkipped = 0;
        var canonicalTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var taskId in eval.SelectedTasks)
        {
            string target = GetCanonicalTargetForTask(taskId);
            if (skipCanonicalTargets != null && skipCanonicalTargets.Contains(target))
            {
                dedupSkipped++;
                summary.Details.Add($"Task '{taskId}' ({target}) skipped: already handled in this startup cycle.");
                continue;
            }
            tasksToRun.Add(taskId);
            canonicalTargets.Add(target);
        }

        if (tasksToRun.Count == 0)
        {
            summary.Planned = eval.SelectedTasks.Count;
            summary.Skipped = dedupSkipped;
            summary.Status = "ALREADY_OPTIMIZED";
            summary.Summary = $"All {dedupSkipped} Auto Optimization task(s) were deduplicated or skipped.";
            sw.Stop();
            summary.DurationMs = sw.ElapsedMilliseconds;
            return summary;
        }

        string normalizedTrigger = string.IsNullOrWhiteSpace(triggerSource)
            ? "Windows startup"
            : triggerSource;
        var entry = await ExecuteAsync(normalizedTrigger, tasksToRun, manualRecycleConfirmed: false, externalCt: ct).ConfigureAwait(false);

        UpdateRuntime(rt =>
        {
            rt.LastBootUtc ??= GetCurrentBootTimeUtc();
            rt.LastStartupRunBootUtc = rt.LastBootUtc;
            var latest = LoadConfig();
            if (latest.Enabled && !latest.Paused && !rt.SuspendedByClose)
                rt.NextRunUtc = DateTime.UtcNow.AddMinutes(latest.IntervalMin);
        });
        SignalScheduleChanged();

        summary.Planned = entry.Planned + dedupSkipped;
        summary.Executed = entry.Executed;
        summary.Verified = entry.Verified;
        summary.AlreadyOptimized = entry.AlreadyOptimized;
        summary.Skipped = entry.Skipped + dedupSkipped;
        summary.Blocked = entry.Blocked;
        summary.Failed = entry.Failed;
        summary.CanonicalTargets = canonicalTargets.ToList();

        foreach (var t in entry.Tasks)
        {
            summary.Details.Add($"{t.Id}: {t.Status} ({t.Reason})");
            if (string.Equals(t.Outcome, "Failed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.FailureReason))
                summary.Errors.Add($"{t.Id}: {t.FailureReason}");
        }

        if (summary.Failed > 0 && summary.Executed == 0 && summary.AlreadyOptimized == 0)
            summary.Status = "FAILED";
        else if (summary.Failed > 0)
            summary.Status = "PARTIAL";
        else if (summary.Executed > 0)
            summary.Status = "SUCCEEDED";
        else
            summary.Status = "ALREADY_OPTIMIZED";

        summary.Summary = $"Auto Optimization ({normalizedTrigger}): planned={summary.Planned}, executed={summary.Executed}, verified={summary.Verified}, alreadyOptimized={summary.AlreadyOptimized}, skipped={summary.Skipped}, blocked={summary.Blocked}, failed={summary.Failed}. Next interval in {cfg.IntervalMin}m.";
        sw.Stop();
        summary.DurationMs = sw.ElapsedMilliseconds;
        return summary;
    }

    public async Task<AutoOptimizeStateSnapshot> NotifyAppLaunchAsync(CancellationToken ct = default)
    {
        var cfg = LoadConfig();
        var settings = Config.UnifiedSettingsStore.LoadSafe();
        UpdateRuntime(rt =>
        {
            rt.AppOpen = true;
            if (cfg.Enabled && !cfg.Paused)
            {
                rt.SuspendedByClose = false;
                rt.NextRunUtc ??= DateTime.UtcNow.AddMinutes(cfg.IntervalMin);
            }
        });

        var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg);
        if (eval.ShouldRunOnAppLaunch && !_isRunning)
        {
            await ExecuteAsync("App launch", eval.SelectedTasks, manualRecycleConfirmed: false, externalCt: ct).ConfigureAwait(false);
        }

        SignalScheduleChanged();
        return GetStateSnapshot();
    }

    public async Task<AutoOptimizeStateSnapshot> NotifyAppExitAsync(CancellationToken ct = default)
    {
        var cfg = LoadConfig();
        var settings = Config.UnifiedSettingsStore.LoadSafe();
        var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg);

        if (cfg.Enabled && !cfg.Paused && eval.ShouldRunOnAppExit)
        {
            // Never bypass Ask-before-emptying-Recycle-Bin on automatic app exit runs
            await ExecuteAsync("App exit", eval.SelectedTasks, manualRecycleConfirmed: false, externalCt: ct).ConfigureAwait(false);
        }

        UpdateRuntime(rt =>
        {
            rt.AppOpen = false;
            if (cfg.Enabled && !cfg.Paused)
            {
                bool keepBg = string.Equals(cfg.CloseBehavior, "background", StringComparison.OrdinalIgnoreCase);
                rt.SuspendedByClose = !keepBg;
                if (!keepBg)
                    rt.NextRunUtc = null;
                else
                    rt.NextRunUtc ??= DateTime.UtcNow.AddMinutes(cfg.IntervalMin);
            }
        });

        SignalScheduleChanged();
        return GetStateSnapshot();
    }

    public List<AutoOptimizeHistoryEntry> LoadHistory()
    {
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(HistoryPath))
                    return new List<AutoOptimizeHistoryEntry>();

                string json = File.ReadAllText(HistoryPath);
                if (string.IsNullOrWhiteSpace(json))
                    return new List<AutoOptimizeHistoryEntry>();

                return JsonSerializer.Deserialize<List<AutoOptimizeHistoryEntry>>(json, _jsonOptions)
                    ?? new List<AutoOptimizeHistoryEntry>();
            }
            catch
            {
                return new List<AutoOptimizeHistoryEntry>();
            }
        }
    }

    public void ClearHistory()
    {
        WriteAtomicJson(HistoryPath, new List<AutoOptimizeHistoryEntry>());
    }

    public void SetNextRunUtc(DateTime? nextUtc)
    {
        UpdateRuntime(rt => { rt.NextRunUtc = nextUtc; });
        SignalScheduleChanged();
    }

    public AutoOptimizeRuntimeState SetRuntimeStateForTesting(
        DateTime? lastBootUtc,
        DateTime? lastStartupRunBootUtc,
        DateTime? nextRunUtc,
        bool appOpen = false)
    {
        return UpdateRuntime(rt =>
        {
            rt.LastBootUtc = lastBootUtc;
            rt.LastStartupRunBootUtc = lastStartupRunBootUtc;
            rt.NextRunUtc = nextRunUtc;
            rt.AppOpen = appOpen;
        });
    }

    public AutoOptimizeStateSnapshot GetStateSnapshot()
    {
        var cfg = LoadConfig();
        var rt = LoadRuntime();
        var history = LoadHistory();

        DateTime? effectiveNext = rt.NextRunUtc ?? _nextRunUtc;
        if (cfg.Enabled && !cfg.Paused && !rt.SuspendedByClose && !effectiveNext.HasValue)
        {
            effectiveNext = DateTime.UtcNow.AddMinutes(cfg.IntervalMin);
            UpdateRuntime(r => { r.NextRunUtc = effectiveNext; });
        }
        else if (!cfg.Enabled || cfg.Paused || rt.SuspendedByClose)
        {
            effectiveNext = null;
        }

        string status = _isRunning
            ? "Running"
            : !cfg.Enabled
                ? "Disabled"
                : cfg.Paused
                    ? "Paused"
                    : rt.SuspendedByClose
                        ? "Suspended"
                        : "Enabled";

        bool heartbeatFresh = rt.SchedulerHeartbeatUtc.HasValue &&
            (DateTime.UtcNow - rt.SchedulerHeartbeatUtc.Value).TotalSeconds < 60;

        var unavailable = new List<string>();
        try
        {
            if (!Memory.WindowsMemoryListProvider.Instance.IsSupported)
                unavailable.Add("Empty Standby List requires Administrator / Windows Service (SeProfileSingleProcessPrivilege)");
        }
        catch { }

        return new AutoOptimizeStateSnapshot
        {
            Config = cfg,
            Status = status,
            IsRunning = _isRunning,
            Queued = _hasQueuedRun,
            SchedulerActive = rt.SchedulerActive && heartbeatFresh,
            SchedulerOwner = heartbeatFresh ? rt.SchedulerOwner : "Stopped",
            SchedulerHeartbeatUtc = rt.SchedulerHeartbeatUtc,
            SuspendedByClose = rt.SuspendedByClose,
            LastError = rt.LastError,
            ConfigVersion = rt.ConfigVersion,
            NextRunUtc = effectiveNext,
            LastRunUtc = history.FirstOrDefault()?.TimestampUtc,
            LastScheduledRun = history.FirstOrDefault(h => !string.Equals(h.Trigger, "Manual", StringComparison.OrdinalIgnoreCase)),
            LastManualRun = history.FirstOrDefault(h => string.Equals(h.Trigger, "Manual", StringComparison.OrdinalIgnoreCase)),
            ActiveRun = _activeRun == null ? null : CloneActiveRun(_activeRun),
            History = history,
            UnavailableFeatures = unavailable
        };
    }

    private static AutoOptimizeActiveRunState CloneActiveRun(AutoOptimizeActiveRunState src) => new()
    {
        RunId = src.RunId,
        Trigger = src.Trigger,
        StartedAtUtc = src.StartedAtUtc,
        CompletedTasks = src.CompletedTasks,
        TotalTasks = src.TotalTasks,
        CurrentTaskId = src.CurrentTaskId,
        CurrentTaskName = src.CurrentTaskName,
        Items = src.Items.Select(i => new AutoOptimizeActiveRunItem
        {
            TaskId = i.TaskId,
            Name = i.Name,
            State = i.State,
            Status = i.Status,
            ReclaimedBytes = i.ReclaimedBytes,
            FilesDeleted = i.FilesDeleted,
            Note = i.Note
        }).ToList()
    };

    public bool CancelActiveRun()
    {
        try
        {
            _hasQueuedRun = false;
            try { _queueCts?.Cancel(); } catch { }
            _activeRunCts?.Cancel();
            return _isRunning;
        }
        catch
        {
            return false;
        }
    }

    public async Task<List<AutoTaskScanInfo>> ScanTasksAsync(CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var cfg = LoadConfig();
            var cutoffUtc = ResolveTempCutoffUtc(cfg);
            var list = new List<AutoTaskScanInfo>();

            foreach (var id in AutoOptimizeTaskIds.All)
            {
                ct.ThrowIfCancellationRequested();
                list.Add(ScanSingleTask(id, cutoffUtc));
            }

            return list;
        }, ct).ConfigureAwait(false);
    }

    private static DateTime ResolveTempCutoffUtc(AutoOptimizeConfig cfg)
    {
        if (cfg.SkipRecentTemp)
            return DateTime.UtcNow.AddHours(-24);
        if (string.Equals(cfg.Profile, "Light", StringComparison.OrdinalIgnoreCase))
            return DateTime.UtcNow.AddHours(-6);
        if (string.Equals(cfg.Profile, "Balanced", StringComparison.OrdinalIgnoreCase))
            return DateTime.UtcNow.AddHours(-1);
        return DateTime.MaxValue;
    }

    public async Task<AutoOptimizeHistoryEntry> ExecuteAsync(
        string trigger,
        IReadOnlyList<string>? overrideTasks = null,
        bool manualRecycleConfirmed = false,
        CancellationToken externalCt = default,
        Action<AutoOptimizeStateSnapshot>? onProgress = null)
    {
        if (Licensing.LicenseRevocationRecoveryCoordinator.Instance.IsAuthorizationLocked)
        {
            return new AutoOptimizeHistoryEntry
            {
                Trigger = trigger,
                Status = "Blocked",
                Skipped = 1,
                Tasks = new List<AutoTaskExecutionDetail>
                {
                    new()
                    {
                        Id = "scheduler",
                        Outcome = "Blocked",
                        Status = "LICENSE_REVOCATION_LOCKED",
                        Blocked = true,
                        Reason = "Auto Optimize blocked because license authorization is locked for revocation/recovery."
                    }
                }
            };
        }

        var cfg = LoadConfig();

        if (!_runGate.Wait(0))
        {
            if (cfg.Overlap.Equals("queue", StringComparison.OrdinalIgnoreCase) && !_hasQueuedRun)
            {
                _hasQueuedRun = true;
                _queueCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                try
                {
                    await _runGate.WaitAsync(_queueCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _hasQueuedRun = false;
                    return new AutoOptimizeHistoryEntry
                    {
                        Trigger = trigger,
                        Status = "Cancelled",
                        Cancelled = 1,
                        Tasks = new List<AutoTaskExecutionDetail>
                        {
                            new() { Id = "scheduler", Outcome = "Cancelled", Status = "CANCELLED", Reason = "Queued run cancelled before execution started." }
                        }
                    };
                }
                finally
                {
                    _hasQueuedRun = false;
                    _queueCts?.Dispose();
                    _queueCts = null;
                }
                cfg = LoadConfig();
            }
            else
            {
                return new AutoOptimizeHistoryEntry
                {
                    Trigger = trigger,
                    Status = "Skipped",
                    Skipped = 1,
                    Tasks = new List<AutoTaskExecutionDetail>
                    {
                        new() { Id = "scheduler", Outcome = "Skipped", Reason = "Skipped overlapping run because another Auto Optimize pass is already running." }
                    }
                };
            }
        }

        _isRunning = true;
        _activeRunCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _activeRunCts.Token;
        var sw = Stopwatch.StartNew();
        bool runtimeRearmed = false;

        try
        {
            var selectedTasks = (overrideTasks ?? (IReadOnlyList<string>)cfg.Tasks)
                .Where(t => ValidTaskIds.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (selectedTasks.Count == 0)
            {
                sw.Stop();
                return new AutoOptimizeHistoryEntry
                {
                    TimestampUtc = DateTime.UtcNow,
                    Trigger = trigger,
                    Status = "Skipped",
                    Skipped = 0,
                    DurationMs = sw.ElapsedMilliseconds,
                    Tasks = new List<AutoTaskExecutionDetail>
                    {
                        new() { Id = "scheduler", Outcome = "Skipped", Reason = "No Auto Optimize tasks are selected." }
                    }
                };
            }

            _activeRun = new AutoOptimizeActiveRunState
            {
                Trigger = trigger,
                StartedAtUtc = DateTime.UtcNow,
                TotalTasks = selectedTasks.Count,
                CompletedTasks = 0,
                Items = selectedTasks.Select(id => new AutoOptimizeActiveRunItem
                {
                    TaskId = id,
                    Name = GetTaskDisplayName(id),
                    State = "Pending"
                }).ToList()
            };
            onProgress?.Invoke(GetStateSnapshot());

            bool unattended = !trigger.Equals("Manual", StringComparison.OrdinalIgnoreCase);
            bool isLightProfile = string.Equals(cfg.Profile, "Light", StringComparison.OrdinalIgnoreCase);
            var details = new List<AutoTaskExecutionDetail>();
            DateTime tempCutoffUtc = ResolveTempCutoffUtc(cfg);

            for (int idx = 0; idx < selectedTasks.Count; idx++)
            {
                string taskId = selectedTasks[idx];
                var runItem = _activeRun.Items[idx];

                if (ct.IsCancellationRequested)
                {
                    runItem.State = "Cancelled";
                    runItem.Status = "CANCELLED";
                    runItem.Note = "Cancelled before task execution.";
                    _activeRun.CompletedTasks++;
                    details.Add(new AutoTaskExecutionDetail { Id = taskId, Outcome = "Cancelled", Status = "CANCELLED", Verified = false, Reason = runItem.Note });
                    continue;
                }

                // Task-level guardrails matching autoOptimize.ts planRun() + Profile policy
                if (taskId.Equals(AutoOptimizeTaskIds.SysShader, StringComparison.OrdinalIgnoreCase) && unattended && (cfg.SafeOnly || isLightProfile))
                {
                    runItem.State = "Skipped";
                    runItem.Status = "SKIPPED";
                    runItem.Note = isLightProfile && !cfg.SafeOnly
                        ? "Light profile — shader cache clearing deferred to Manual or Balanced/Thorough profile."
                        : "Safe-only mode — LOW-risk shader task skipped during unattended run.";
                    _activeRun.CompletedTasks++;
                    details.Add(new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Skipped",
                        Status = "SKIPPED",
                        Result = "SKIPPED",
                        Discovered = true,
                        Eligible = false,
                        Started = false,
                        Completed = true,
                        ChangesApplied = false,
                        ReadbackVerified = true,
                        Verified = false,
                        FailureReason = runItem.Note,
                        Reason = runItem.Note
                    });
                    onProgress?.Invoke(GetStateSnapshot());
                    continue;
                }

                if (taskId.Equals(AutoOptimizeTaskIds.RecycleBin, StringComparison.OrdinalIgnoreCase))
                {
                    if (unattended && cfg.RecycleConfirm)
                    {
                        var (rbBytes, rbItems) = new StorageCleanerEngine().GetRecycleBinInfo();
                        string rbState = $"{rbItems} item(s) ({StorageCleanupCategory.FormatBytes(rbBytes)})";
                        runItem.State = "Skipped";
                        runItem.Status = "SKIPPED";
                        runItem.Note = "Needs confirmation — skipped during unattended run.";
                        _activeRun.CompletedTasks++;
                        details.Add(new AutoTaskExecutionDetail
                        {
                            Id = taskId,
                            Outcome = "Skipped",
                            Status = "SKIPPED",
                            Result = "SKIPPED",
                            Discovered = true,
                            Eligible = false,
                            Started = false,
                            Completed = true,
                            ChangesApplied = false,
                            ItemsSkipped = rbItems,
                            BeforeState = rbState,
                            AfterState = rbState,
                            ReadbackVerified = true,
                            Verified = false,
                            FailureReason = runItem.Note,
                            Reason = runItem.Note
                        });
                        onProgress?.Invoke(GetStateSnapshot());
                        continue;
                    }
                    if (!unattended && cfg.RecycleConfirm && !manualRecycleConfirmed)
                    {
                        var (rbBytes, rbItems) = new StorageCleanerEngine().GetRecycleBinInfo();
                        string rbState = $"{rbItems} item(s) ({StorageCleanupCategory.FormatBytes(rbBytes)})";
                        runItem.State = "Skipped";
                        runItem.Status = "SKIPPED";
                        runItem.Note = "Recycle Bin emptying not explicitly confirmed.";
                        _activeRun.CompletedTasks++;
                        details.Add(new AutoTaskExecutionDetail
                        {
                            Id = taskId,
                            Outcome = "Skipped",
                            Status = "SKIPPED",
                            Result = "SKIPPED",
                            Discovered = true,
                            Eligible = false,
                            Started = false,
                            Completed = true,
                            ChangesApplied = false,
                            ItemsSkipped = rbItems,
                            BeforeState = rbState,
                            AfterState = rbState,
                            ReadbackVerified = true,
                            Verified = false,
                            FailureReason = runItem.Note,
                            Reason = runItem.Note
                        });
                        onProgress?.Invoke(GetStateSnapshot());
                        continue;
                    }
                }

                _activeRun.CurrentTaskId = taskId;
                _activeRun.CurrentTaskName = runItem.Name;
                runItem.State = "Running";
                runItem.Note = "Discovering & executing...";
                onProgress?.Invoke(GetStateSnapshot());

                AutoTaskExecutionDetail outcome;
                try
                {
                    outcome = await ExecuteTaskAsync(taskId, tempCutoffUtc, cfg.Profile, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    outcome = new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Cancelled",
                        Status = "CANCELLED",
                        Result = "CANCELLED",
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = false,
                        ReadbackVerified = false,
                        Verified = false,
                        FailureReason = "Operation cancelled.",
                        Reason = "Task execution cancelled."
                    };
                }
                catch (Exception ex)
                {
                    outcome = new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Failed",
                        Status = "FAILED",
                        Result = "FAILED",
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = false,
                        ReadbackVerified = false,
                        Verified = false,
                        FailureReason = ex.Message,
                        Reason = $"Task failed: {ex.Message}"
                    };
                }
                details.Add(outcome);

                runItem.State = outcome.Outcome;
                runItem.Status = !string.IsNullOrEmpty(outcome.Result) ? outcome.Result : outcome.Status;
                runItem.ReclaimedBytes = outcome.ReclaimedBytes;
                runItem.FilesDeleted = outcome.ItemsProcessed > 0 ? outcome.ItemsProcessed : outcome.FilesDeleted;
                runItem.Note = outcome.Reason;
                _activeRun.CompletedTasks++;
                onProgress?.Invoke(GetStateSnapshot());
            }

            _activeRun.CurrentTaskId = null;
            _activeRun.CurrentTaskName = null;
            sw.Stop();

            int completed = details.Count(d => d.Outcome == "Completed");
            int blockedCount = details.Count(d => d.Blocked);
            int cancelled = details.Count(d => d.Outcome == "Cancelled");
            int failed = details.Count(d => d.Outcome == "Failed" && !d.Blocked);
            int alreadyOptCount = details.Count(d => d.AlreadyOptimized && !d.ChangesApplied && !d.Blocked);
            int executedCount = details.Count(d => d.ChangesApplied && !d.AlreadyOptimized && !d.Blocked);
            int verifiedCount = details.Count(d => d.Verified && d.ChangesApplied && !d.AlreadyOptimized && !d.Blocked);
            int explicitSkipped = details.Count(d => d.Outcome == "Skipped" && !d.Blocked);
            int noChangeSkipped = details.Count(d =>
                d.Outcome == "Completed" &&
                !d.ChangesApplied &&
                !d.AlreadyOptimized &&
                !d.Blocked);
            int skipped = explicitSkipped + noChangeSkipped;
            string status = cancelled > 0
                ? "Cancelled"
                : completed == 0 && failed > 0
                    ? "Failed"
                    : completed == 0 && blockedCount == 0
                        ? "Skipped"
                        : explicitSkipped > 0 || failed > 0 || blockedCount > 0
                            ? "Partial"
                            : "Completed";

            var entry = new AutoOptimizeHistoryEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Trigger = trigger,
                Status = status,
                Planned = selectedTasks.Count,
                Completed = completed,
                Executed = executedCount,
                Verified = verifiedCount,
                AlreadyOptimized = alreadyOptCount,
                Blocked = blockedCount,
                Failed = failed,
                Skipped = skipped,
                Cancelled = cancelled,
                TotalReclaimedBytes = details.Sum(d => d.ReclaimedBytes),
                DurationMs = sw.ElapsedMilliseconds,
                Tasks = details
            };

            AppendHistory(entry);
            AuditLogManager.Write("AutoOptimize", trigger, status,
                $"Planned={entry.Planned}, Executed={executedCount}, Verified={verifiedCount}, AlreadyOptimized={alreadyOptCount}, Skipped={skipped}, Blocked={blockedCount}, Failed={failed}, Reclaimed={StorageCleanupCategory.FormatBytes(entry.TotalReclaimedBytes)}, Elapsed={entry.DurationMs}ms.");

            var latestCfg = LoadConfig();
            UpdateRuntime(rt =>
            {
                rt.LastError = failed > 0 ? $"{failed} task(s) failed during {trigger} run." : null;
                if (latestCfg.Enabled && !latestCfg.Paused && !rt.SuspendedByClose)
                    rt.NextRunUtc = DateTime.UtcNow.AddMinutes(latestCfg.IntervalMin);
                else if (!latestCfg.Enabled || latestCfg.Paused || rt.SuspendedByClose)
                    rt.NextRunUtc = null;
            });
            runtimeRearmed = true;

            SignalScheduleChanged();
            return entry;
        }
        finally
        {
            if (!runtimeRearmed)
            {
                try
                {
                    var latestCfg = LoadConfig();
                    UpdateRuntime(rt =>
                    {
                        if (latestCfg.Enabled && !latestCfg.Paused && !rt.SuspendedByClose)
                            rt.NextRunUtc = DateTime.UtcNow.AddMinutes(latestCfg.IntervalMin);
                        else
                            rt.NextRunUtc = null;
                    });
                    SignalScheduleChanged();
                }
                catch { }
            }
            _activeRun = null;
            _isRunning = false;
            _activeRunCts?.Dispose();
            _activeRunCts = null;
            _runGate.Release();
        }
    }

    private AutoTaskScanInfo ScanSingleTask(string id, DateTime tempCutoffUtc)
    {
        switch (id)
        {
            case AutoOptimizeTaskIds.TempWindows:
            {
                string winTemp = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "Temp");
                var (bytes, count) = MeasureDirectory(winTemp, tempCutoffUtc);
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = bytes, FileCount = count, StatusNote = $"{count} eligible files" };
            }
            case AutoOptimizeTaskIds.TempUser:
            {
                long total = 0; int count = 0;
                foreach (var dir in ResolveUserTempDirectories())
                {
                    var (b, c) = MeasureDirectory(dir, tempCutoffUtc);
                    total += b; count += c;
                }
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = total, FileCount = count, StatusNote = $"{count} eligible files" };
            }
            case AutoOptimizeTaskIds.TempCrash:
            {
                var files = EnumerateCrashDumpsOrderedNewestFirst();
                var candidates = files.Skip(1).ToList(); // Preserve newest 1 dump!
                return new AutoTaskScanInfo
                {
                    Id = id,
                    EstimatedBytes = candidates.Sum(f => f.Length),
                    FileCount = candidates.Count,
                    StatusNote = files.Count > 0 ? $"Preserving newest dump; {candidates.Count} older dump(s)" : "No crash dumps"
                };
            }
            case AutoOptimizeTaskIds.MemStandby:
            {
                var scan = new RamCleanupEngine().Scan();
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = scan.TotalSizeInBytes, FileCount = scan.FileCount, StatusNote = "Standby list purge ready" };
            }
            case AutoOptimizeTaskIds.BrowserChrome:
            {
                if (!IsBrowserInstalled("chrome"))
                {
                    return new AutoTaskScanInfo
                    {
                        Id = id,
                        EstimatedBytes = 0,
                        FileCount = 0,
                        BrowserRunning = false,
                        Installed = false,
                        StatusNote = "Google Chrome is not installed on this PC"
                    };
                }
                bool running = IsProcessRunning("chrome");
                var (b, c) = MeasurePaths(ResolveChromiumCacheDirectories(@"Google\Chrome\User Data"));
                return new AutoTaskScanInfo
                {
                    Id = id,
                    EstimatedBytes = b,
                    FileCount = c,
                    BrowserRunning = running,
                    Installed = true,
                    StatusNote = running ? "Chrome is running — will skip" : $"{c} cache files"
                };
            }
            case AutoOptimizeTaskIds.BrowserEdge:
            {
                if (!IsBrowserInstalled("msedge"))
                {
                    return new AutoTaskScanInfo
                    {
                        Id = id,
                        EstimatedBytes = 0,
                        FileCount = 0,
                        BrowserRunning = false,
                        Installed = false,
                        StatusNote = "Microsoft Edge is not installed on this PC"
                    };
                }
                bool running = IsProcessRunning("msedge");
                var (b, c) = MeasurePaths(ResolveChromiumCacheDirectories(@"Microsoft\Edge\User Data"));
                return new AutoTaskScanInfo
                {
                    Id = id,
                    EstimatedBytes = b,
                    FileCount = c,
                    BrowserRunning = running,
                    Installed = true,
                    StatusNote = running ? "Edge is running — will skip" : $"{c} cache files"
                };
            }
            case AutoOptimizeTaskIds.BrowserFirefox:
            {
                if (!IsBrowserInstalled("firefox"))
                {
                    return new AutoTaskScanInfo
                    {
                        Id = id,
                        EstimatedBytes = 0,
                        FileCount = 0,
                        BrowserRunning = false,
                        Installed = false,
                        StatusNote = "Mozilla Firefox is not installed on this PC"
                    };
                }
                bool running = IsProcessRunning("firefox");
                var (b, c) = MeasurePaths(ResolveFirefoxCacheDirectories());
                return new AutoTaskScanInfo
                {
                    Id = id,
                    EstimatedBytes = b,
                    FileCount = c,
                    BrowserRunning = running,
                    Installed = true,
                    StatusNote = running ? "Firefox is running — will skip" : $"{c} cache files"
                };
            }
            case AutoOptimizeTaskIds.RecycleBin:
            {
                var (b, c) = new StorageCleanerEngine().GetRecycleBinInfo();
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = b, FileCount = c, StatusNote = $"{c} item(s) in Recycle Bin" };
            }
            case AutoOptimizeTaskIds.SysShader:
            {
                var scan = new ShaderCacheCleanerEngine().Scan();
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = scan.TotalSizeInBytes, FileCount = scan.FileCount, StatusNote = $"{scan.FileCount} shader cache files" };
            }
            case AutoOptimizeTaskIds.SysDns:
                return new AutoTaskScanInfo { Id = id, EstimatedBytes = 0, FileCount = 0, StatusNote = "DNS resolver flush ready" };
            default:
                return new AutoTaskScanInfo { Id = id };
        }
    }

    private async Task<AutoTaskExecutionDetail> ExecuteTaskAsync(string taskId, DateTime tempCutoffUtc, string profile, CancellationToken ct)
    {
        return await Task.Run(async () =>
        {
            using var targetLease = TargetExecutionCoordinator.Instance.TryAcquire(GetCanonicalTargetForTask(taskId), TimeSpan.FromSeconds(5));
            if (targetLease == null)
            {
                return new AutoTaskExecutionDetail
                {
                    Id = taskId,
                    Outcome = "Skipped",
                    Status = "BLOCKED",
                    Result = "BLOCKED",
                    Discovered = true,
                    Eligible = true,
                    Started = false,
                    Completed = false,
                    ChangesApplied = false,
                    Blocked = true,
                    ReadbackVerified = false,
                    Verified = false,
                    FailureReason = "Canonical target is currently locked by another optimization engine.",
                    Reason = "Skipped due to active canonical target lock contention."
                };
            }

            bool isLight = string.Equals(profile, "Light", StringComparison.OrdinalIgnoreCase);
            bool isThorough = string.Equals(profile, "Thorough", StringComparison.OrdinalIgnoreCase);

            BiosOptimizer.Core.Common.HostIsolation.DemandHostMutation($"cleanup task {taskId}");

            switch (taskId)
            {
                case AutoOptimizeTaskIds.TempWindows:
                {
                    string winTemp = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "Temp");
                    var (beforeTotalFiles, _, beforeEligFiles, beforeEligBytes) = MeasureDirectoryDetailed(winTemp, tempCutoffUtc);
                    string beforeState = $"{beforeTotalFiles} file(s) total, {beforeEligFiles} eligible ({StorageCleanupCategory.FormatBytes(beforeEligBytes)})";

                    if (beforeTotalFiles == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, FilesDeleted = 0, ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = "Windows temporary directory already clean (0 files present)."
                        };
                    }

                    if (beforeEligFiles == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "NO_CHANGE_REQUIRED", Result = "NO_CHANGE_REQUIRED",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, FilesDeleted = 0, ItemsProcessed = 0, ItemsSkipped = beforeTotalFiles,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = false,
                            Reason = $"No eligible files older than cutoff ({beforeTotalFiles} recent file(s) safely preserved)."
                        };
                    }

                    var (bytes, deleted, skipped) = CleanDirectoryWithAgeFilter(winTemp, tempCutoffUtc, ct);
                    var (afterTotalFiles, _, afterEligFiles, afterEligBytes) = MeasureDirectoryDetailed(winTemp, tempCutoffUtc);
                    string afterState = $"{afterTotalFiles} file(s) total, {afterEligFiles} eligible ({StorageCleanupCategory.FormatBytes(afterEligBytes)})";
                    bool readbackOk = afterEligFiles < beforeEligFiles || deleted > 0 || afterTotalFiles == 0;
                    string res = deleted > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Completed",
                        Status = res,
                        Result = res,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = true,
                        ChangesApplied = deleted > 0,
                        ReclaimedBytes = bytes,
                        FilesDeleted = deleted,
                        ItemsProcessed = deleted,
                        ItemsSkipped = skipped,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = readbackOk,
                        Verified = readbackOk,
                        AlreadyOptimized = false,
                        Reason = deleted > 0
                            ? $"Removed {deleted} Windows temp file(s) ({StorageCleanupCategory.FormatBytes(bytes)} reclaimed){(skipped > 0 ? $", preserved {skipped} in-use/recent file(s)" : "")}."
                            : $"No removable files deleted ({skipped} in-use/recent file(s) safely preserved)."
                    };
                }
                case AutoOptimizeTaskIds.TempUser:
                {
                    var dirs = ResolveUserTempDirectories().ToList();
                    var (beforeTotalFiles, _, beforeEligFiles, beforeEligBytes) = MeasureDirectoriesDetailed(dirs, tempCutoffUtc);
                    string beforeState = $"{beforeTotalFiles} file(s) total, {beforeEligFiles} eligible ({StorageCleanupCategory.FormatBytes(beforeEligBytes)})";

                    if (beforeTotalFiles == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, FilesDeleted = 0, ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = "User temporary directories already clean (0 files present)."
                        };
                    }

                    if (beforeEligFiles == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "NO_CHANGE_REQUIRED", Result = "NO_CHANGE_REQUIRED",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, FilesDeleted = 0, ItemsProcessed = 0, ItemsSkipped = beforeTotalFiles,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = false,
                            Reason = $"No eligible user temp files older than cutoff ({beforeTotalFiles} recent file(s) safely preserved)."
                        };
                    }

                    long totalBytes = 0; int totalDeleted = 0; int totalSkipped = 0;
                    foreach (var dir in dirs)
                    {
                        var (b, d, s) = CleanDirectoryWithAgeFilter(dir, tempCutoffUtc, ct);
                        totalBytes += b; totalDeleted += d; totalSkipped += s;
                    }

                    var (afterTotalFiles, _, afterEligFiles, afterEligBytes) = MeasureDirectoriesDetailed(dirs, tempCutoffUtc);
                    string afterState = $"{afterTotalFiles} file(s) total, {afterEligFiles} eligible ({StorageCleanupCategory.FormatBytes(afterEligBytes)})";
                    bool readbackOk = afterEligFiles < beforeEligFiles || totalDeleted > 0 || afterTotalFiles == 0;
                    string res = totalDeleted > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Completed",
                        Status = res,
                        Result = res,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = true,
                        ChangesApplied = totalDeleted > 0,
                        ReclaimedBytes = totalBytes,
                        FilesDeleted = totalDeleted,
                        ItemsProcessed = totalDeleted,
                        ItemsSkipped = totalSkipped,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = readbackOk,
                        Verified = readbackOk,
                        AlreadyOptimized = false,
                        Reason = totalDeleted > 0
                            ? $"Removed {totalDeleted} user temp file(s) ({StorageCleanupCategory.FormatBytes(totalBytes)} reclaimed){(totalSkipped > 0 ? $", preserved {totalSkipped} in-use/recent file(s)" : "")}."
                            : $"No removable files deleted ({totalSkipped} in-use/recent file(s) safely preserved)."
                    };
                }
                case AutoOptimizeTaskIds.TempCrash:
                {
                    var ordered = EnumerateCrashDumpsOrderedNewestFirst(includeSystemWer: isThorough);
                    long eligBytes = ordered.Skip(1).Sum(f => { try { return f.Length; } catch { return 0L; } });
                    int eligCount = Math.Max(0, ordered.Count - 1);
                    string beforeState = $"{ordered.Count} dump(s), {eligCount} older eligible ({StorageCleanupCategory.FormatBytes(eligBytes)})";

                    if (ordered.Count <= 1)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, FilesDeleted = 0, ItemsProcessed = 0, ItemsSkipped = ordered.Count,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = ordered.Count == 1
                                ? $"Preserved newest diagnostic dump ({ordered[0].Name}); 0 older dumps to delete."
                                : "Crash dump directories already clean (0 dumps present)."
                        };
                    }

                    long reclaimed = 0; int deleted = 0; int skipped = 1; // newest preserved
                    foreach (var fi in ordered.Skip(1))
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            long len = fi.Length;
                            if ((fi.Attributes & FileAttributes.ReadOnly) != 0) fi.Attributes &= ~FileAttributes.ReadOnly;
                            fi.Delete();
                            if (!File.Exists(fi.FullName))
                            {
                                reclaimed += len;
                                deleted++;
                            }
                            else skipped++;
                        }
                        catch { skipped++; }
                    }

                    var afterOrdered = EnumerateCrashDumpsOrderedNewestFirst(includeSystemWer: isThorough);
                    string afterState = $"{afterOrdered.Count} dump(s) remaining";
                    string res = deleted > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Completed",
                        Status = res,
                        Result = res,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = true,
                        ChangesApplied = deleted > 0,
                        ReclaimedBytes = reclaimed,
                        FilesDeleted = deleted,
                        ItemsProcessed = deleted,
                        ItemsSkipped = skipped,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = afterOrdered.Count <= ordered.Count,
                        Verified = true,
                        AlreadyOptimized = false,
                        Reason = deleted > 0
                            ? $"Removed {deleted} older crash dump(s) ({StorageCleanupCategory.FormatBytes(reclaimed)} reclaimed); preserved newest dump ({ordered[0].Name})."
                            : $"Preserved active/newest crash dump ({ordered[0].Name})."
                    };
                }
                case AutoOptimizeTaskIds.MemStandby:
                {
                    var memProvider = Memory.WindowsMemoryListProvider.Instance;
                    var before = memProvider.GetCurrentSnapshot();
                    string beforeState = before.IsNativeKernelQueried
                        ? $"Standby: {StorageCleanupCategory.FormatBytes(before.StandbyCacheBytes)} (LowPri: {StorageCleanupCategory.FormatBytes(before.LowPriorityStandbyBytes)}), Available: {before.AvailableFormatted}"
                        : $"Native standby query unavailable; Available: {before.AvailableFormatted}";

                    if (!memProvider.IsSupported)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Failed", Status = "REQUIRES_ADMIN", Result = "REQUIRES_ADMIN",
                            Discovered = true, Eligible = false, Started = false, Completed = false, ChangesApplied = false, Blocked = true,
                            ReclaimedBytes = 0, ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = false,
                            Verified = false, FailureReason = "Administrator / SeProfileSingleProcessPrivilege required to purge Standby Memory List.",
                            Reason = "Requires Administrator / Windows Service (SeProfileSingleProcessPrivilege)."
                        };
                    }

                    long relevantBefore = isLight && memProvider.IsLowPriorityStandbySupported
                        ? before.LowPriorityStandbyBytes
                        : before.StandbyCacheBytes;

                    if (before.IsNativeKernelQueried && relevantBefore >= 0 && relevantBefore < 4L * 1024 * 1024)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = $"Standby list already minimal ({StorageCleanupCategory.FormatBytes(relevantBefore)})."
                        };
                    }

                    var memPressure = V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                    bool highPressureUnprotected = !memPressure.IsActiveWorkloadProtected && memPressure.PhysicalLoadPercent >= 80.0;
                    if (!highPressureUnprotected && (!memProvider.IsLowPriorityStandbySupported || before.LowPriorityStandbyBytes < 4L * 1024 * 1024))
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = memPressure.IsActiveWorkloadProtected
                                ? $"Protected workload active ({memPressure.ActiveWorkloadName}); low-priority standby already minimal ({StorageCleanupCategory.FormatBytes(before.LowPriorityStandbyBytes)})."
                                : $"Memory utilization healthy ({memPressure.PhysicalLoadPercent:F0}% used); low-priority standby already minimal ({StorageCleanupCategory.FormatBytes(before.LowPriorityStandbyBytes)})."
                        };
                    }

                    bool useLowPriOnly = !highPressureUnprotected || isLight || memProvider.IsLowPriorityStandbySupported;
                    var purgeRes = await memProvider.ExecuteStandbyPurgeAsync(lowPriorityOnly: useLowPriOnly, ct).ConfigureAwait(false);
                    var after = purgeRes.After ?? memProvider.GetCurrentSnapshot();
                    long standbyReclaimed = (before.IsNativeKernelQueried && after.IsNativeKernelQueried && before.StandbyCacheBytes >= 0 && after.StandbyCacheBytes >= 0)
                        ? Math.Max(0, before.StandbyCacheBytes - after.StandbyCacheBytes)
                        : 0;
                    string afterState = after.IsNativeKernelQueried
                        ? $"Standby: {StorageCleanupCategory.FormatBytes(after.StandbyCacheBytes)}, Available: {after.AvailableFormatted}"
                        : $"Available: {after.AvailableFormatted}";

                    if (!purgeRes.Succeeded)
                    {
                        string failRes = purgeRes.SummaryMessage.Contains("privilege", StringComparison.OrdinalIgnoreCase) ? "REQUIRES_ADMIN" : "FAILED";
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Failed", Status = failRes, Result = failRes,
                            Discovered = true, Eligible = true, Started = true, Completed = false, ChangesApplied = false,
                            ReclaimedBytes = 0, BeforeState = beforeState, AfterState = afterState, ReadbackVerified = after.IsNativeKernelQueried,
                            Verified = false, FailureReason = purgeRes.ErrorDetails ?? purgeRes.SummaryMessage, Reason = purgeRes.SummaryMessage
                        };
                    }

                    string outcomeResult = standbyReclaimed > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";
                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Completed",
                        Status = outcomeResult,
                        Result = outcomeResult,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = true,
                        ChangesApplied = standbyReclaimed > 0,
                        ReclaimedBytes = standbyReclaimed,
                        ItemsProcessed = standbyReclaimed > 0 ? 1 : 0,
                        ItemsSkipped = 0,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = after.IsNativeKernelQueried,
                        Verified = after.IsNativeKernelQueried,
                        AlreadyOptimized = standbyReclaimed == 0,
                        Reason = standbyReclaimed > 0
                            ? $"Standby cache purged ({StorageCleanupCategory.FormatBytes(before.StandbyCacheBytes)} -> {StorageCleanupCategory.FormatBytes(after.StandbyCacheBytes)}; {StorageCleanupCategory.FormatBytes(standbyReclaimed)} verified reclaimed)."
                            : $"Standby flush completed with no net reduction ({beforeState})."
                    };
                }
                case AutoOptimizeTaskIds.BrowserChrome:
                    return CleanBrowserTask(taskId, "chrome", "Google Chrome", "chrome", ResolveChromiumCacheDirectories(@"Google\Chrome\User Data", isThorough), ct);
                case AutoOptimizeTaskIds.BrowserEdge:
                    return CleanBrowserTask(taskId, "msedge", "Microsoft Edge", "msedge", ResolveChromiumCacheDirectories(@"Microsoft\Edge\User Data", isThorough), ct);
                case AutoOptimizeTaskIds.BrowserFirefox:
                    return CleanBrowserTask(taskId, "firefox", "Mozilla Firefox", "firefox", ResolveFirefoxCacheDirectories(), ct);
                case AutoOptimizeTaskIds.RecycleBin:
                {
                    var cleaner = new StorageCleanerEngine();
                    var (beforeBytes, beforeItems) = cleaner.GetRecycleBinInfo();
                    string beforeState = $"{beforeItems} item(s) ({StorageCleanupCategory.FormatBytes(beforeBytes)})";

                    if (beforeItems == 0 && beforeBytes == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true, Reason = "Recycle Bin is already empty (0 items)."
                        };
                    }

                    var (ok, freed, msg) = cleaner.EmptyRecycleBin();
                    var (afterBytes, afterItems) = cleaner.GetRecycleBinInfo();
                    string afterState = $"{afterItems} item(s) ({StorageCleanupCategory.FormatBytes(afterBytes)})";
                    int removed = Math.Max(0, beforeItems - afterItems);
                    string res = !ok ? "FAILED" : (removed > 0 || freed > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED");

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = ok ? "Completed" : "Failed",
                        Status = res,
                        Result = res,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = ok,
                        ChangesApplied = ok && (removed > 0 || freed > 0),
                        ReclaimedBytes = ok ? freed : 0,
                        FilesDeleted = removed,
                        ItemsProcessed = removed,
                        ItemsSkipped = afterItems,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = true,
                        Verified = ok,
                        AlreadyOptimized = false,
                        FailureReason = ok ? null : msg,
                        Reason = msg
                    };
                }
                case AutoOptimizeTaskIds.SysShader:
                {
                    var shader = new ShaderCacheCleanerEngine();
                    var beforeScan = shader.Scan();
                    string beforeState = $"{beforeScan.FileCount} shader file(s) ({StorageCleanupCategory.FormatBytes(beforeScan.TotalSizeInBytes)})";

                    if (beforeScan.FileCount == 0 && beforeScan.TotalSizeInBytes == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ReclaimedBytes = 0, BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true, Reason = "DirectX / GPU shader caches already clean (0 files present)."
                        };
                    }

                    var (freed, deleted, skipped) = shader.CleanDetailed(ct);
                    var afterScan = shader.Scan();
                    string afterState = $"{afterScan.FileCount} shader file(s) ({StorageCleanupCategory.FormatBytes(afterScan.TotalSizeInBytes)})";
                    string res = deleted > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = "Completed",
                        Status = res,
                        Result = res,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = true,
                        ChangesApplied = deleted > 0,
                        ReclaimedBytes = freed,
                        FilesDeleted = deleted,
                        ItemsProcessed = deleted,
                        ItemsSkipped = skipped,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = afterScan.FileCount <= beforeScan.FileCount,
                        Verified = true,
                        AlreadyOptimized = false,
                        Reason = deleted > 0
                            ? $"Cleared {deleted} shader cache file(s) ({StorageCleanupCategory.FormatBytes(freed)} reclaimed){(skipped > 0 ? $", preserved {skipped} in-use file(s)" : "")}."
                            : $"Shader cache maintained ({skipped} locked file(s) safely preserved)."
                    };
                }
                case AutoOptimizeTaskIds.SysDns:
                {
                    if (!IsDnsCacheServiceRunning())
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Failed", Status = "UNAVAILABLE", Result = "UNAVAILABLE",
                            Discovered = true, Eligible = false, Started = false, Completed = false, ChangesApplied = false,
                            BeforeState = "Dnscache service stopped", AfterState = "Dnscache service stopped", ReadbackVerified = true,
                            Verified = false, FailureReason = "Windows DNS Client (Dnscache) service is not running.",
                            Reason = "Windows DNS Client service is unavailable."
                        };
                    }

                    int beforeCount = QueryDnsCacheEntryCount();
                    string beforeState = $"{beforeCount} cached DNS record(s)";

                    if (beforeCount == 0)
                    {
                        return new AutoTaskExecutionDetail
                        {
                            Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                            Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                            ItemsProcessed = 0, ItemsSkipped = 0,
                            BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                            Verified = true, AlreadyOptimized = true,
                            Reason = "DNS resolver cache already clean (0 cached records)."
                        };
                    }

                    var res = await new NetworkOptimizerEngine(BackupManager.Instance, new NetworkDiagnosticsService())
                        .FlushDnsCacheDetailedAsync().ConfigureAwait(false);
                    int afterCount = QueryDnsCacheEntryCount();
                    string afterState = $"{afterCount} cached DNS record(s)";
                    int flushed = Math.Max(0, beforeCount - afterCount);
                    bool readbackVerified = res.Success && afterCount < beforeCount;
                    string resultLabel = !res.Success ? "FAILED" : (flushed > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED");

                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId,
                        Outcome = res.Success ? "Completed" : "Failed",
                        Status = resultLabel,
                        Result = resultLabel,
                        Discovered = true,
                        Eligible = true,
                        Started = true,
                        Completed = res.Success,
                        ChangesApplied = res.Success && flushed > 0,
                        ItemsProcessed = flushed,
                        ItemsSkipped = afterCount,
                        BeforeState = beforeState,
                        AfterState = afterState,
                        ReadbackVerified = res.Success && afterCount <= beforeCount,
                        Verified = res.Success,
                        FailureReason = res.Success ? null : res.Message,
                        Reason = res.Success
                            ? $"Flushed DNS resolver cache ({beforeCount} -> {afterCount} entries{(readbackVerified ? ", verified" : "")})."
                            : res.Message
                    };
                }
                default:
                    return new AutoTaskExecutionDetail
                    {
                        Id = taskId, Outcome = "Skipped", Status = "UNAVAILABLE", Result = "UNAVAILABLE",
                        Discovered = false, Eligible = false, Completed = true, ReadbackVerified = false,
                        FailureReason = "Unknown task ID.", Reason = "Unknown task ID."
                    };
            }
        }, ct).ConfigureAwait(false);
    }

    private static AutoTaskExecutionDetail CleanBrowserTask(
        string taskId, string browserKey, string browserDisplay, string processName, IEnumerable<string> cacheDirsEnum, CancellationToken ct)
    {
        if (!IsBrowserInstalled(browserKey))
        {
            return new AutoTaskExecutionDetail
            {
                Id = taskId, Outcome = "Skipped", Status = "UNAVAILABLE", Result = "UNAVAILABLE",
                Discovered = false, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                BeforeState = "Not installed", AfterState = "Not installed", ReadbackVerified = true,
                Verified = false, FailureReason = $"{browserDisplay} is not installed on this PC.",
                Reason = $"{browserDisplay} is not installed on this PC."
            };
        }

        var cacheDirs = cacheDirsEnum.ToList();
        var (beforeBytes, beforeFiles) = MeasurePaths(cacheDirs);
        string beforeState = $"{beforeFiles} cache file(s) ({StorageCleanupCategory.FormatBytes(beforeBytes)})";

        if (IsProcessRunning(processName))
        {
            return new AutoTaskExecutionDetail
            {
                Id = taskId, Outcome = "Skipped", Status = "SKIPPED", Result = "SKIPPED",
                Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                ItemsSkipped = beforeFiles, BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                Verified = false, FailureReason = $"{browserDisplay} is currently running — skipped to preserve active session.",
                Reason = $"{browserDisplay} is currently running — skipped to prevent file access contention."
            };
        }

        if (beforeFiles == 0 && beforeBytes == 0)
        {
            return new AutoTaskExecutionDetail
            {
                Id = taskId, Outcome = "Completed", Status = "ALREADY_OPTIMAL", Result = "ALREADY_OPTIMAL",
                Discovered = true, Eligible = false, Started = false, Completed = true, ChangesApplied = false,
                BeforeState = beforeState, AfterState = beforeState, ReadbackVerified = true,
                Verified = true, AlreadyOptimized = true,
                Reason = $"{browserDisplay} cache already clean (0 files present)."
            };
        }

        long bytes = 0; int deleted = 0; int skipped = 0;
        foreach (var dir in cacheDirs)
        {
            var (b, d, s) = CleanDirectoryWithAgeFilter(dir, DateTime.MaxValue, ct);
            bytes += b; deleted += d; skipped += s;
        }

        var (afterBytes, afterFiles) = MeasurePaths(cacheDirs);
        string afterState = $"{afterFiles} cache file(s) ({StorageCleanupCategory.FormatBytes(afterBytes)})";
        string res = deleted > 0 ? "OPTIMIZED" : "NO_CHANGE_REQUIRED";

        return new AutoTaskExecutionDetail
        {
            Id = taskId,
            Outcome = "Completed",
            Status = res,
            Result = res,
            Discovered = true,
            Eligible = true,
            Started = true,
            Completed = true,
            ChangesApplied = deleted > 0,
            ReclaimedBytes = bytes,
            FilesDeleted = deleted,
            ItemsProcessed = deleted,
            ItemsSkipped = skipped,
            BeforeState = beforeState,
            AfterState = afterState,
            ReadbackVerified = afterFiles < beforeFiles || deleted > 0 || afterFiles == 0,
            Verified = true,
            AlreadyOptimized = false,
            Reason = deleted > 0
                ? $"Removed {deleted} {browserDisplay} cache file(s) ({StorageCleanupCategory.FormatBytes(bytes)} reclaimed){(skipped > 0 ? $", preserved {skipped} locked file(s)" : "")}."
                : $"{browserDisplay} cache maintained ({skipped} locked file(s) preserved)."
        };
    }

    public static bool IsBrowserInstalled(string browserKey)
    {
        try
        {
            string key = browserKey.ToLowerInvariant().Trim();
            switch (key)
            {
                case "firefox":
                case "browser-firefox":
                case "mozilla":
                    return CheckFirefoxInstalled();

                case "chrome":
                case "browser-chrome":
                case "googlechrome":
                    return CheckChromeInstalled();

                case "edge":
                case "msedge":
                case "browser-edge":
                    return CheckEdgeInstalled();

                case "brave":
                case "browser-brave":
                    return CheckBraveInstalled();

                case "opera":
                case "browser-opera":
                    return CheckOperaInstalled();

                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool AnyUserHiveHasSubKey(string subKeyPath)
    {
        try
        {
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ||
                    sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    using var k = Registry.Users.OpenSubKey($@"{sid}\{subKeyPath}");
                    if (k != null) return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    private static bool CheckFirefoxInstalled()
    {
        string[] regKeys = new[]
        {
            @"SOFTWARE\Mozilla\Mozilla Firefox",
            @"SOFTWARE\Clients\StartMenuInternet\FIREFOX.EXE",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\firefox.exe"
        };
        foreach (var rk in regKeys)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            if (AnyUserHiveHasSubKey(rk)) return true;
        }

        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (File.Exists(Path.Combine(prog, "Mozilla Firefox", "firefox.exe"))) return true;
        if (File.Exists(Path.Combine(progX86, "Mozilla Firefox", "firefox.exe"))) return true;
        if (File.Exists(Path.Combine(local, "Mozilla Firefox", "firefox.exe"))) return true;

        foreach (var profile in ResolveUserProfileDirs())
        {
            if (File.Exists(Path.Combine(profile, "AppData", "Local", "Mozilla Firefox", "firefox.exe")))
                return true;
        }

        return false;
    }

    private static bool CheckChromeInstalled()
    {
        string[] regKeys = new[]
        {
            @"SOFTWARE\Google\Chrome",
            @"SOFTWARE\Clients\StartMenuInternet\Google Chrome",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe"
        };
        foreach (var rk in regKeys)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            if (AnyUserHiveHasSubKey(rk)) return true;
        }

        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (File.Exists(Path.Combine(prog, "Google", "Chrome", "Application", "chrome.exe"))) return true;
        if (File.Exists(Path.Combine(progX86, "Google", "Chrome", "Application", "chrome.exe"))) return true;
        if (File.Exists(Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"))) return true;

        foreach (var profile in ResolveUserProfileDirs())
        {
            if (File.Exists(Path.Combine(profile, "AppData", "Local", "Google", "Chrome", "Application", "chrome.exe")))
                return true;
        }

        return false;
    }

    private static bool CheckEdgeInstalled()
    {
        string[] regKeys = new[]
        {
            @"SOFTWARE\Microsoft\Edge",
            @"SOFTWARE\Clients\StartMenuInternet\Microsoft Edge",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"
        };
        foreach (var rk in regKeys)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(rk);
                if (k != null) return true;
            }
            catch { }
            if (AnyUserHiveHasSubKey(rk)) return true;
        }

        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        if (File.Exists(Path.Combine(progX86, "Microsoft", "Edge", "Application", "msedge.exe"))) return true;
        if (File.Exists(Path.Combine(prog, "Microsoft", "Edge", "Application", "msedge.exe"))) return true;

        foreach (var profile in ResolveUserProfileDirs())
        {
            if (File.Exists(Path.Combine(profile, "AppData", "Local", "Microsoft", "Edge", "Application", "msedge.exe")))
                return true;
        }

        return false;
    }

    private static bool CheckBraveInstalled()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\BraveSoftware\Brave");
            if (k != null) return true;
        }
        catch { }
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\brave.exe");
            if (k != null) return true;
        }
        catch { }

        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (File.Exists(Path.Combine(prog, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"))) return true;
        if (File.Exists(Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"))) return true;

        return false;
    }

    private static bool CheckOperaInstalled()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\opera.exe");
            if (k != null) return true;
        }
        catch { }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (File.Exists(Path.Combine(local, "Programs", "Opera", "opera.exe"))) return true;
        if (File.Exists(Path.Combine(prog, "Opera", "opera.exe"))) return true;

        return false;
    }

    private static bool IsProcessRunning(string processName)
    {
        try
        {
            return Process.GetProcessesByName(processName).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> ResolveUserProfileDirs()
    {
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string current = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(current) && Directory.Exists(current)) list.Add(current);

        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(usersRoot))
                {
                    string name = Path.GetFileName(dir);
                    if (name.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                        continue;
                    list.Add(dir);
                }
            }
        }
        catch { }

        return list.ToList();
    }

    private static IEnumerable<string> ResolveUserTempDirectories()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string currentTemp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        if (Directory.Exists(currentTemp)) dirs.Add(currentTemp);

        foreach (var profile in ResolveUserProfileDirs())
        {
            string t = Path.Combine(profile, "AppData", "Local", "Temp");
            if (Directory.Exists(t)) dirs.Add(t);
        }
        return dirs;
    }

    private static IEnumerable<string> ResolveChromiumCacheDirectories(string relativeUserDataPath, bool thorough = false)
    {
        var dirs = new List<string>();
        var subDirs = thorough
            ? new[] { "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "DawnGraphiteCache", "DawnWebGPUCache" }
            : new[] { "Cache", "Code Cache", "GPUCache" };
        foreach (var user in ResolveUserProfileDirs())
        {
            string userData = Path.Combine(user, "AppData", "Local", relativeUserDataPath);
            if (!Directory.Exists(userData)) continue;

            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(userData))
                {
                    string folderName = Path.GetFileName(profileDir);
                    if (!folderName.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                        !folderName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var sub in subDirs)
                    {
                        string candidate = Path.Combine(profileDir, sub);
                        if (Directory.Exists(candidate)) dirs.Add(candidate);
                    }
                }
            }
            catch { }
        }
        return dirs;
    }

    private static IEnumerable<string> ResolveFirefoxCacheDirectories()
    {
        var dirs = new List<string>();
        foreach (var user in ResolveUserProfileDirs())
        {
            string profiles = Path.Combine(user, "AppData", "Local", "Mozilla", "Firefox", "Profiles");
            if (!Directory.Exists(profiles)) continue;

            try
            {
                foreach (var p in Directory.EnumerateDirectories(profiles))
                {
                    foreach (var sub in new[] { "cache2", "startupCache", "shader-cache" })
                    {
                        string candidate = Path.Combine(p, sub);
                        if (Directory.Exists(candidate)) dirs.Add(candidate);
                    }
                }
            }
            catch { }
        }
        return dirs;
    }

    private static List<FileInfo> EnumerateCrashDumpsOrderedNewestFirst(bool includeSystemWer = false)
    {
        var list = new List<FileInfo>();
        string winDir = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

        string memDmp = Path.Combine(winDir, "MEMORY.DMP");
        if (File.Exists(memDmp))
        {
            try { list.Add(new FileInfo(memDmp)); } catch { }
        }

        var roots = new List<string> { Path.Combine(winDir, "Minidump") };
        if (includeSystemWer)
        {
            string progDataWer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "WER", "ReportQueue");
            if (Directory.Exists(progDataWer)) roots.Add(progDataWer);
        }
        foreach (var profile in ResolveUserProfileDirs())
        {
            roots.Add(Path.Combine(profile, "AppData", "Local", "CrashDumps"));
            roots.Add(Path.Combine(profile, "AppData", "Local", "Temp", "WER"));
        }

        foreach (var r in roots)
        {
            if (!Directory.Exists(r)) continue;
            foreach (var f in StorageCleanerEngine.SafeEnumerateFiles(r))
            {
                try { list.Add(new FileInfo(f)); } catch { }
            }
        }

        return list.OrderByDescending(f => f.LastWriteTimeUtc).ToList();
    }

    private static (long bytes, int count) MeasurePaths(IEnumerable<string> dirs)
    {
        long total = 0; int count = 0;
        foreach (var d in dirs)
        {
            var (b, c) = MeasureDirectory(d, DateTime.MaxValue);
            total += b; count += c;
        }
        return (total, count);
    }

    private static (int totalFiles, long totalBytes, int eligFiles, long eligBytes) MeasureDirectoryDetailed(string dir, DateTime lastWriteCutoffUtc)
    {
        if (!Directory.Exists(dir)) return (0, 0, 0, 0);
        int totalFiles = 0, eligFiles = 0;
        long totalBytes = 0, eligBytes = 0;
        foreach (var f in StorageCleanerEngine.SafeEnumerateFiles(dir))
        {
            try
            {
                var fi = new FileInfo(f);
                long len = fi.Length;
                totalFiles++;
                totalBytes += len;
                if (lastWriteCutoffUtc == DateTime.MaxValue || fi.LastWriteTimeUtc <= lastWriteCutoffUtc)
                {
                    eligFiles++;
                    eligBytes += len;
                }
            }
            catch { }
        }
        return (totalFiles, totalBytes, eligFiles, eligBytes);
    }

    private static (int totalFiles, long totalBytes, int eligFiles, long eligBytes) MeasureDirectoriesDetailed(IEnumerable<string> dirs, DateTime lastWriteCutoffUtc)
    {
        int totalFiles = 0, eligFiles = 0;
        long totalBytes = 0, eligBytes = 0;
        foreach (var d in dirs)
        {
            var (tf, tb, ef, eb) = MeasureDirectoryDetailed(d, lastWriteCutoffUtc);
            totalFiles += tf;
            totalBytes += tb;
            eligFiles += ef;
            eligBytes += eb;
        }
        return (totalFiles, totalBytes, eligFiles, eligBytes);
    }

    private static bool IsDnsCacheServiceRunning()
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController("Dnscache");
            return sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
        }
        catch
        {
            return true;
        }
    }

    private static int QueryDnsCacheEntryCount()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(@"root\StandardCimv2", "SELECT Entry FROM MSFT_DNSClientCache");
            using var results = searcher.Get();
            int count = 0;
            foreach (var _ in results) count++;
            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static (long bytes, int count) MeasureDirectory(string dir, DateTime lastWriteCutoffUtc)
    {
        var (_, _, eligFiles, eligBytes) = MeasureDirectoryDetailed(dir, lastWriteCutoffUtc);
        return (eligBytes, eligFiles);
    }

    private static (long bytes, int deleted, int skipped) CleanDirectoryWithAgeFilter(string dir, DateTime lastWriteCutoffUtc, CancellationToken ct)
    {
        if (!Directory.Exists(dir)) return (0, 0, 0);
        long reclaimed = 0; int deleted = 0; int skipped = 0;
        foreach (var f in StorageCleanerEngine.SafeEnumerateFiles(dir, ct))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var fi = new FileInfo(f);
                if (lastWriteCutoffUtc != DateTime.MaxValue && fi.LastWriteTimeUtc > lastWriteCutoffUtc)
                {
                    skipped++;
                    continue;
                }

                long len = fi.Length;
                if ((fi.Attributes & FileAttributes.ReadOnly) != 0) fi.Attributes &= ~FileAttributes.ReadOnly;
                fi.Delete();

                if (!File.Exists(f))
                {
                    reclaimed += len;
                    deleted++;
                }
                else
                {
                    skipped++;
                }
            }
            catch
            {
                skipped++;
            }
        }
        return (reclaimed, deleted, skipped);
    }

    private void AppendHistory(AutoOptimizeHistoryEntry entry)
    {
        var list = LoadHistory();
        list.Insert(0, entry);
        if (list.Count > 100) list.RemoveRange(100, list.Count - 100);
        WriteAtomicJson(HistoryPath, list);
    }

    private void WriteAtomicJson<T>(string path, T value)
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory(RootDirectory);
            string tmp = path + $".{Environment.ProcessId}.tmp";
            string json = JsonSerializer.Serialize(value, _jsonOptions);
            File.WriteAllText(tmp, json);
            try
            {
                if (File.Exists(path))
                    File.Replace(tmp, path, null, ignoreMetadataErrors: true);
                else
                    File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static AutoOptimizeConfig SanitizeConfig(AutoOptimizeConfig? raw)
    {
        var c = raw ?? new AutoOptimizeConfig();
        return new AutoOptimizeConfig
        {
            Enabled = c.Enabled,
            Paused = c.Paused,
            Tasks = (c.Tasks ?? new List<string>())
                .Where(t => ValidTaskIds.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            IntervalMin = Math.Clamp(c.IntervalMin <= 0 ? 30 : c.IntervalMin, 1, 1440),
            RunOnLaunch = c.RunOnLaunch,
            CloseBehavior = c.CloseBehavior is "exit-run" or "background" ? c.CloseBehavior : "stop",
            RunOnWindowsStartup = c.RunOnWindowsStartup,
            StartupPolicy = c.StartupPolicy == "next-interval" ? "next-interval" : "after-delay",
            Overlap = c.Overlap == "queue" ? "queue" : "skip",
            SafeOnly = c.SafeOnly,
            SkipRecentTemp = c.SkipRecentTemp,
            RecycleConfirm = c.RecycleConfirm,
            Profile = c.Profile is "Light" or "Thorough" ? c.Profile : "Balanced"
        };
    }
}
