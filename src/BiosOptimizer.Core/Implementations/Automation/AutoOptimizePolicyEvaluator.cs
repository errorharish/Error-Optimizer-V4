#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BiosOptimizer.Core.Implementations.Config;

namespace BiosOptimizer.Core.Implementations.Automation;

/// <summary>
/// Evaluated decision produced identically by both the Windows service worker and standalone Host supervisor.
/// </summary>
public sealed record AutoOptimizePolicyEvaluation(
    bool AiEnabled,
    bool PolicyAutoOptimizeEnabled,
    bool ConfigEnabled,
    bool ConfigPaused,
    bool RunOnWindowsStartup,
    bool RunOnLaunch,
    bool IsScheduleEligible,
    bool IsStartupEligible,
    bool DelayStartupByInterval,
    bool ShouldRunOnAppLaunch,
    bool ShouldRunOnAppExit,
    bool ShouldRunScheduledTick,
    IReadOnlyList<string> SelectedTasks,
    string Reason);

/// <summary>
/// Canonical evaluator for Auto Optimize startup, launch, exit, and scheduled interval eligibility.
/// Eliminates policy drift between <c>AutoOptimizeWorker</c> and <c>HostBackgroundSupervisor</c>.
/// </summary>
public static class AutoOptimizePolicyEvaluator
{
    private static readonly HashSet<string> ValidTaskSet = new(AutoOptimizeTaskIds.All, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> FilterValidTasks(IEnumerable<string>? rawTasks)
    {
        if (rawTasks == null)
            return Array.Empty<string>();

        return rawTasks
            .Where(t => !string.IsNullOrWhiteSpace(t) && ValidTaskSet.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static AutoOptimizePolicyEvaluation Evaluate(
        UnifiedAppSettings? settings,
        AutoOptimizeConfig? cfg,
        DateTime? nextRunUtc = null,
        DateTime? nowUtc = null,
        bool suspendedByClose = false)
    {
        var s = settings ?? UnifiedSettingsStore.LoadSafe();
        var c = AutoOptimizeEngine.SanitizeConfig(cfg ?? AutoOptimizeEngine.Instance.LoadConfig());
        DateTime now = nowUtc ?? DateTime.UtcNow;

        IReadOnlyList<string> selectedTasks = FilterValidTasks(c.Tasks);
        bool hasSelectedTasks = selectedTasks.Count > 0;
        bool isScheduleEligible = c.Enabled && !c.Paused && hasSelectedTasks;

        // Auto Optimization is independent of Master AI Optimization, but Windows startup execution
        // requires the Master Startup Gate (Start with Windows + Start Minimized), Startup Auto Optimization
        // permission (AutoOptimizationEnabled), and Actual Auto Optimization Page config (Enabled, !Paused, Tasks).
        bool masterStartupGateOpen = s.StartWithWindows && s.StartMinimized;
        bool isStartupEligible = isScheduleEligible && masterStartupGateOpen && s.AutoOptimizationEnabled;
        bool delayStartupByInterval = string.Equals(c.StartupPolicy, "next-interval", StringComparison.OrdinalIgnoreCase);

        bool shouldRunLaunch = isScheduleEligible && c.RunOnLaunch;
        bool shouldRunExit = isScheduleEligible &&
            string.Equals(c.CloseBehavior, "exit-run", StringComparison.OrdinalIgnoreCase);
        bool shouldRunTick = isScheduleEligible && !suspendedByClose && nextRunUtc.HasValue && now >= nextRunUtc.Value;

        string reason = !hasSelectedTasks
            ? "No Auto Optimize tasks selected."
            : !c.Enabled
                ? "Auto Optimize scheduler is disabled."
                : c.Paused
                    ? "Auto Optimize scheduler is paused."
                    : suspendedByClose
                        ? "Auto Optimize suspended until application relaunches (CloseBehavior)."
                        : "Auto Optimize scheduler is eligible.";

        return new AutoOptimizePolicyEvaluation(
            AiEnabled: s.AiEnabled,
            PolicyAutoOptimizeEnabled: s.Policies.AutoOptimize,
            ConfigEnabled: c.Enabled,
            ConfigPaused: c.Paused,
            RunOnWindowsStartup: c.RunOnWindowsStartup,
            RunOnLaunch: c.RunOnLaunch,
            IsScheduleEligible: isScheduleEligible,
            IsStartupEligible: isStartupEligible,
            DelayStartupByInterval: delayStartupByInterval,
            ShouldRunOnAppLaunch: shouldRunLaunch,
            ShouldRunOnAppExit: shouldRunExit,
            ShouldRunScheduledTick: shouldRunTick,
            SelectedTasks: selectedTasks,
            Reason: reason);
    }
}
