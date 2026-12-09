#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.V4.AdaptiveProcess;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>
    /// Coordinates automatic full execution & verification of both independent Master Startup controls
    /// (AI Optimization -> Process Killer + Power Plan + Workload Optimization; Auto Optimization -> Scheduled Cycle)
    /// across Windows startup, user sign-in, session unlock, and explicit verification runs without duplicate mutations.
    /// </summary>
    public sealed class StartupMasterExecutionOrchestrator
    {
        private static readonly Lazy<StartupMasterExecutionOrchestrator> _instance = new(() => new StartupMasterExecutionOrchestrator());
        public static StartupMasterExecutionOrchestrator Instance => _instance.Value;

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly SemaphoreSlim _cycleGate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly ConcurrentDictionary<string, DateTime> _completedCycleKeys = new(StringComparer.OrdinalIgnoreCase);
        private StartupMasterExecutionReport? _lastReport;

        public string ReportFilePath => Path.Combine(UnifiedSettingsStore.RootDirectory, "startup_execution_report.json");

        public StartupMasterExecutionReport? GetLastReport()
        {
            lock (_stateLock)
            {
                if (_lastReport != null)
                    return _lastReport;
            }

            try
            {
                string readPath = AppEnvironment.ResolveDataReadPath("startup_execution_report.json");
                if (File.Exists(readPath))
                {
                    string json = File.ReadAllText(readPath);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var loaded = JsonSerializer.Deserialize<StartupMasterExecutionReport>(json, _jsonOptions);
                        if (loaded != null)
                        {
                            lock (_stateLock) { _lastReport = loaded; }
                            return loaded;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        public void ResetCycleHistoryForTesting()
        {
            _completedCycleKeys.Clear();
            lock (_stateLock)
            {
                _lastReport = null;
            }
            try
            {
                if (File.Exists(ReportFilePath))
                    File.Delete(ReportFilePath);
            }
            catch { }
        }

        public static bool IsApplicationStartupGateOpen(UnifiedAppSettings? settings) =>
            settings != null && settings.StartWithWindows && settings.StartMinimized;

        private static bool IsAutomaticStartupTrigger(string normalizedTrigger) =>
            !normalizedTrigger.Contains("manual", StringComparison.OrdinalIgnoreCase) &&
            !normalizedTrigger.Contains("settings", StringComparison.OrdinalIgnoreCase) &&
            !normalizedTrigger.Contains("dashboard", StringComparison.OrdinalIgnoreCase);

        public async Task<StartupMasterExecutionReport> TriggerStartupCycleAsync(
            string triggerSource,
            bool forceExecute = false,
            bool managePowerPlan = true,
            Func<Task>? hostRevertWorkloadAsync = null,
            CancellationToken ct = default,
            string? masterScope = null)
        {
            await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var settings = UnifiedSettingsStore.LoadSafe();
                var autoCfg = AutoOptimizeEngine.Instance.LoadConfig();
                DateTime bootUtc = DateTime.UtcNow.AddMilliseconds(-Math.Max(0, Environment.TickCount64));
                string bootBucket = bootUtc.ToString("yyyyMMddHHmm");
                string normalizedTrigger = string.IsNullOrWhiteSpace(triggerSource) ? "WindowsStartup" : triggerSource.Trim();
                string normalizedScope = string.IsNullOrWhiteSpace(masterScope) ? "all" : masterScope.Trim().ToLowerInvariant();
                bool runAiScope = normalizedScope is not "auto";
                bool runAutoScope = normalizedScope is not "ai";
                bool startupGateOpen = IsApplicationStartupGateOpen(settings);
                bool automaticTrigger = IsAutomaticStartupTrigger(normalizedTrigger);

                string triggerKind = ClassifyTriggerKind(normalizedTrigger);
                string configFingerprint = BuildConfigFingerprint(settings, autoCfg);
                string cycleKey = $"{triggerKind}|{bootBucket}|{configFingerprint}";

                if (!forceExecute && normalizedScope == "all" && _completedCycleKeys.TryGetValue(cycleKey, out _))
                {
                    var existing = GetLastReport();
                    if (existing != null)
                        return existing;
                }

                var previous = GetLastReport();
                var report = new StartupMasterExecutionReport
                {
                    CycleKey = cycleKey,
                    BootTimeUtc = bootUtc,
                    TriggeredUtc = DateTime.UtcNow,
                    TriggerSource = normalizedTrigger,
                    AiMasterEnabled = settings.AiOptimizationEnabled,
                    AutoOptimizeMasterEnabled = settings.AutoOptimizationEnabled,
                    StartupGateOpen = startupGateOpen
                };

                if (!forceExecute && automaticTrigger && !startupGateOpen)
                {
                    string gateReason = !settings.StartWithWindows
                        ? "Startup gate closed: Start with Windows is OFF."
                        : "Startup gate closed: Start Minimized is OFF (automatic background optimization cycle disabled).";
                    report.Notes.Add(gateReason);
                    report.AiMasterStatus = "DISABLED";
                    report.AutoMasterStatus = "DISABLED";
                    report.OverallStatus = "StandingBy";
                    foreach (var eid in new[] { "AI.ProcessKiller", "AI.PowerPlan", "AI.Workload", "AutoOptimization" })
                    {
                        report.Engines[eid] = new StartupEngineExecutionSummary
                        {
                            EngineId = eid,
                            Enabled = eid == "AutoOptimization" ? settings.AutoOptimizationEnabled : settings.AiOptimizationEnabled,
                            Participated = false,
                            Status = "DISABLED",
                            Summary = gateReason
                        };
                    }
                    report.CompletedUtc = DateTime.UtcNow;
                    _completedCycleKeys[cycleKey] = report.CompletedUtc;
                    SaveReport(report);
                    AuditLogManager.Write("StartupMaster", normalizedTrigger, "StandingBy", gateReason);
                    return report;
                }

                var executedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // =========================================================================
                // MASTER CONTROL 1: AI OPTIMIZATION (3 independent subordinate engines)
                // =========================================================================
                if (runAiScope)
                {
                    if (settings.AiOptimizationEnabled)
                    {
                        report.Notes.Add("AI Optimization master is ON: executing and verifying Process Killer, Power Plan, and Workload Optimization.");

                        // 1A. AI Process Killer
                        var pkSummary = await ExecuteProcessKillerStartupAsync(
                            settings,
                            executedTargets,
                            isManualTrigger: forceExecute || !automaticTrigger,
                            ct).ConfigureAwait(false);
                        report.Engines["AI.ProcessKiller"] = pkSummary;

                        // 1B. AI Power Plan
                        var powerSummary = await ExecutePowerPlanStartupAsync(settings, managePowerPlan, executedTargets, ct).ConfigureAwait(false);
                        report.Engines["AI.PowerPlan"] = powerSummary;

                        // 1C. AI Workload Optimization
                        var workloadSummary = await ExecuteWorkloadStartupAsync(settings, executedTargets, hostRevertWorkloadAsync, ct).ConfigureAwait(false);
                        report.Engines["AI.Workload"] = workloadSummary;
                    }
                    else
                    {
                        report.Notes.Add("AI Optimization master is OFF: pausing/disabling all 3 subordinate AI engines without altering Auto Optimization.");
                        report.Engines["AI.ProcessKiller"] = await DisableProcessKillerAsync().ConfigureAwait(false);
                        report.Engines["AI.PowerPlan"] = await DisablePowerPlanAsync(managePowerPlan, ct).ConfigureAwait(false);
                        report.Engines["AI.Workload"] = await DisableWorkloadAsync(hostRevertWorkloadAsync, ct).ConfigureAwait(false);
                    }
                }
                else if (previous != null)
                {
                    foreach (var aiKey in new[] { "AI.ProcessKiller", "AI.PowerPlan", "AI.Workload" })
                    {
                        if (previous.Engines.TryGetValue(aiKey, out var prevAi))
                            report.Engines[aiKey] = prevAi;
                    }
                }

                // =========================================================================
                // MASTER CONTROL 2: AUTO OPTIMIZATION (strictly independent of AI Master)
                // =========================================================================
                if (runAutoScope)
                {
                    var autoSummary = await ExecuteAutoOptimizationStartupAsync(
                        settings,
                        autoCfg,
                        normalizedTrigger,
                        forceExecute,
                        executedTargets,
                        report,
                        ct).ConfigureAwait(false);
                    report.Engines["AutoOptimization"] = autoSummary;
                }
                else if (previous != null && previous.Engines.TryGetValue("AutoOptimization", out var prevAuto))
                {
                    report.Engines["AutoOptimization"] = prevAuto;
                }
                else
                {
                    report.Engines["AutoOptimization"] = new StartupEngineExecutionSummary
                    {
                        EngineId = "AutoOptimization",
                        Enabled = settings.AutoOptimizationEnabled,
                        Participated = false,
                        Status = settings.AutoOptimizationEnabled ? "ALREADY_OPTIMIZED" : "DISABLED",
                        Summary = settings.AutoOptimizationEnabled
                            ? "Auto Optimization is enabled and scheduled."
                            : "Disabled because Auto Optimization master is OFF."
                    };
                }

                // Aggregate canonical verification totals across participating engines
                foreach (var eng in report.Engines.Values)
                {
                    report.TotalPlanned += eng.Planned;
                    report.TotalExecuted += eng.Executed;
                    report.TotalVerified += eng.Verified;
                    report.TotalAlreadyOptimized += eng.AlreadyOptimized;
                    report.TotalSkipped += eng.Skipped;
                    report.TotalBlocked += eng.Blocked;
                    report.TotalFailed += eng.Failed;
                }

                report.ExecutedCanonicalTargets = executedTargets.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                report.CompletedUtc = DateTime.UtcNow;

                report.AiMasterStatus = ComputeAiMasterStatus(settings, report);
                report.AutoMasterStatus = ComputeAutoMasterStatus(settings, report);

                var activeEngines = report.Engines.Values.Where(e => e.Participated).ToList();
                if (activeEngines.Count == 0)
                {
                    report.OverallStatus = "StandingBy";
                }
                else if (report.TotalFailed > 0 && report.TotalExecuted == 0 && report.TotalAlreadyOptimized == 0)
                {
                    report.OverallStatus = "Failed";
                }
                else if (report.TotalFailed > 0 || activeEngines.Any(e => e.Status.Equals("PARTIAL", StringComparison.OrdinalIgnoreCase) || e.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase)))
                {
                    report.OverallStatus = "Partial";
                }
                else if (report.TotalExecuted > 0)
                {
                    report.OverallStatus = "Succeeded";
                }
                else
                {
                    report.OverallStatus = "AlreadyOptimized";
                }

                _completedCycleKeys[cycleKey] = report.CompletedUtc;
                SaveReport(report);

                AuditLogManager.Write(
                    "StartupMaster",
                    normalizedTrigger,
                    report.OverallStatus,
                    $"AI={report.AiMasterEnabled}({report.AiMasterStatus}), Auto={report.AutoOptimizeMasterEnabled}({report.AutoMasterStatus}), Gate={startupGateOpen}, Planned={report.TotalPlanned}, Executed={report.TotalExecuted}, Verified={report.TotalVerified}, AlreadyOptimized={report.TotalAlreadyOptimized}, Skipped={report.TotalSkipped}, Blocked={report.TotalBlocked}, Failed={report.TotalFailed}, Dedup={report.DeduplicatedTargetSkips}");

                return report;
            }
            finally
            {
                _cycleGate.Release();
            }
        }

        public static string ComputeAiMasterStatus(UnifiedAppSettings settings, StartupMasterExecutionReport report)
        {
            if (!settings.AiOptimizationEnabled)
                return "DISABLED";

            var expectedKeys = new List<string>();
            if (settings.AiFeatures.ProcessKiller && (settings.Policies.ProcessKillerAutoStart || AdaptiveProcessManager.Instance.HasManualSessionOverride))
                expectedKeys.Add("AI.ProcessKiller");
            if (settings.AiFeatures.PowerPlan && settings.Policies.PowerPlan)
                expectedKeys.Add("AI.PowerPlan");
            if (settings.AiFeatures.Workload && settings.Policies.Workload)
                expectedKeys.Add("AI.Workload");

            if (expectedKeys.Count == 0)
                return "DISABLED";

            foreach (var key in expectedKeys)
            {
                if (!report.Engines.TryGetValue(key, out var eng) || !eng.Participated)
                    return "DEGRADED";

                string st = eng.Status?.ToUpperInvariant() ?? "";
                if (eng.Failed > 0 || st is "FAILED" or "PARTIAL")
                    return "DEGRADED";
            }

            return "ACTIVE";
        }

        private static string ComputeAutoMasterStatus(UnifiedAppSettings settings, StartupMasterExecutionReport report)
        {
            if (!settings.AutoOptimizationEnabled)
                return "DISABLED";

            if (!report.Engines.TryGetValue("AutoOptimization", out var ao))
                return "ACTIVE";

            string st = ao.Status?.ToUpperInvariant() ?? "";
            if (ao.Failed > 0 || st is "FAILED" or "PARTIAL")
                return "DEGRADED";

            return "ACTIVE";
        }

        private static async Task<StartupEngineExecutionSummary> ExecuteProcessKillerStartupAsync(
            UnifiedAppSettings settings,
            HashSet<string> executedTargets,
            bool isManualTrigger,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var pkMgr = AdaptiveProcessManager.Instance;
            if (isManualTrigger && settings.AiFeatures.ProcessKiller)
                pkMgr.SetManualSessionOverride(true);

            bool eligible = settings.AiFeatures.ProcessKiller && (settings.Policies.ProcessKillerAutoStart || pkMgr.HasManualSessionOverride);

            var summary = new StartupEngineExecutionSummary
            {
                EngineId = "AI.ProcessKiller",
                Enabled = settings.AiFeatures.ProcessKiller
            };

            if (!eligible)
            {
                pkMgr.SetManualSessionOverride(false);
                pkMgr.SetRuntimePausedByMaster(true);
                pkMgr.Stop();
                summary.Participated = false;
                summary.Status = "DISABLED";
                summary.Summary = !settings.AiFeatures.ProcessKiller
                    ? "Disabled: AI Process Killer feature toggle is OFF."
                    : "Disabled: AI Process Killer auto-start on sign-in is OFF.";
                sw.Stop();
                summary.DurationMs = sw.ElapsedMilliseconds;
                return summary;
            }

            summary.Participated = true;
            try
            {
                pkMgr.MarkWorkerStarting("StartupOrchestrator");
                pkMgr.SetRuntimePausedByMaster(false);
                pkMgr.Start();
                var (_, _, protectedCount, msgs) = await pkMgr.EnforceUniversalThirdPartyLifecycleAsync().ConfigureAwait(false);
                var pkSum = pkMgr.LastExecutionSummary;
                pkMgr.MarkWorkerRunning("StartupOrchestrator");

                int execServices = (pkSum?.StoppedServicesCount ?? 0) + (pkSum?.ServicesStartupDisabledCount ?? 0);
                int execStartup = pkSum?.StartupModifiedCount ?? 0;
                int execProcs = pkSum?.TerminatedProcessesCount ?? 0;
                int executed = execServices + execStartup + execProcs;
                int alreadyOpt = pkSum?.ServicesAlreadyOptimizedCount ?? 0;
                int skipped = (pkSum?.ServicesConditionalSkippedCount ?? 0)
                            + (pkSum?.ServicesProtectedSkippedCount ?? 0)
                            + (pkSum?.ServicesUnknownSkippedCount ?? 0)
                            + (pkSum?.StartupLedgerSummary?.DeferredActiveAppsCount ?? 0);
                int blocked = pkSum?.ServicesBlockedCount ?? 0;
                int failed = (pkSum?.ServicesFailedCount ?? 0) + (pkSum?.StartupLedgerSummary?.GovernedFailureCount ?? 0);
                int planned = executed + alreadyOpt + skipped + blocked + failed;

                summary.Planned = planned;
                summary.Executed = executed;
                summary.Verified = executed;
                summary.AlreadyOptimized = alreadyOpt;
                summary.Skipped = skipped;
                summary.Blocked = blocked;
                summary.Failed = failed;

                const string svcTarget = "ProcessKiller:ThirdPartyServicesAndStartup";
                const string procTarget = "ProcessKiller:BackgroundProcesses";
                executedTargets.Add(svcTarget);
                executedTargets.Add(procTarget);
                summary.CanonicalTargets.Add(svcTarget);
                summary.CanonicalTargets.Add(procTarget);

                foreach (var m in msgs.Take(10))
                    summary.Details.Add(m);

                // Protected/blocked/skipped targets represent policy safety preservation, not execution failure.
                if (failed > 0 && executed == 0 && alreadyOpt == 0)
                    summary.Status = "FAILED";
                else if (failed > 0)
                    summary.Status = "PARTIAL";
                else if (executed > 0)
                    summary.Status = "SUCCEEDED";
                else
                    summary.Status = "ALREADY_OPTIMIZED";

                summary.Summary = $"AI Process Killer verified ({summary.Status}): procs={execProcs}, services={execServices}, startup={execStartup}, alreadyOptimized={alreadyOpt}, protectedRetained={protectedCount}, blocked={blocked}, failed={failed}.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pkMgr.MarkWorkerStartupFailed(ex.Message);
                summary.Status = "FAILED";
                summary.Failed++;
                summary.Errors.Add(ex.Message);
                summary.Summary = $"AI Process Killer startup workflow failed: {ex.Message}";
            }

            sw.Stop();
            summary.DurationMs = sw.ElapsedMilliseconds;
            return summary;
        }

        private static async Task<StartupEngineExecutionSummary> ExecutePowerPlanStartupAsync(
            UnifiedAppSettings settings,
            bool managePowerPlan,
            HashSet<string> executedTargets,
            CancellationToken ct)
        {
            if (!managePowerPlan)
            {
                return new StartupEngineExecutionSummary
                {
                    EngineId = "AI.PowerPlan",
                    Enabled = settings.AiFeatures.PowerPlan && settings.Policies.PowerPlan,
                    Participated = false,
                    Status = "DISABLED",
                    Summary = "Delegated to Windows Service (Session 0 power governor active)."
                };
            }

            if (!settings.AiFeatures.PowerPlan || !settings.Policies.PowerPlan)
            {
                return await DisablePowerPlanAsync(managePowerPlan: true, ct).ConfigureAwait(false);
            }

            if (executedTargets.Contains("PowerPlan:Scheme"))
            {
                return new StartupEngineExecutionSummary
                {
                    EngineId = "AI.PowerPlan",
                    Enabled = true,
                    Participated = true,
                    Planned = 1,
                    AlreadyOptimized = 1,
                    Status = "ALREADY_OPTIMIZED",
                    Summary = "PowerPlan:Scheme already handled in current startup cycle."
                };
            }

            var result = await PowerPlanEngine.Instance.ExecuteStartupPowerOptimizationAsync(ct).ConfigureAwait(false);
            foreach (var t in result.CanonicalTargets)
                executedTargets.Add(t);
            return result;
        }

        private static async Task<StartupEngineExecutionSummary> ExecuteWorkloadStartupAsync(
            UnifiedAppSettings settings,
            HashSet<string> executedTargets,
            Func<Task>? hostRevertWorkloadAsync,
            CancellationToken ct)
        {
            if (!settings.AiFeatures.Workload || !settings.Policies.Workload)
            {
                return await DisableWorkloadAsync(hostRevertWorkloadAsync, ct).ConfigureAwait(false);
            }

            var result = await WorkloadOptimizationEngine.Instance.ExecuteStartupWorkloadOptimizationAsync(ct).ConfigureAwait(false);
            foreach (var t in result.CanonicalTargets)
                executedTargets.Add(t);
            return result;
        }

        private static Task<StartupEngineExecutionSummary> DisableProcessKillerAsync()
        {
            try
            {
                var pkMgr = AdaptiveProcessManager.Instance;
                pkMgr.SetManualSessionOverride(false);
                pkMgr.SetRuntimePausedByMaster(true);
                pkMgr.Stop();
            }
            catch { }

            return Task.FromResult(new StartupEngineExecutionSummary
            {
                EngineId = "AI.ProcessKiller",
                Enabled = false,
                Participated = false,
                Status = "DISABLED",
                Summary = "Disabled because AI Optimization master is OFF."
            });
        }

        private static async Task<StartupEngineExecutionSummary> DisablePowerPlanAsync(bool managePowerPlan, CancellationToken ct)
        {
            var summary = new StartupEngineExecutionSummary
            {
                EngineId = "AI.PowerPlan",
                Enabled = false,
                Participated = false,
                Status = "DISABLED",
                Summary = "Disabled because AI Power Plan or AI Optimization master is OFF."
            };

            if (!managePowerPlan) return summary;

            try
            {
                PowerPlanEngine.Instance.StopBackgroundEnforcement();
                if (await PowerPlanEngine.Instance.IsCurrentSchemeAiManagedAsync(ct).ConfigureAwait(false))
                {
                    var restored = await PowerPlanEngine.Instance.RestorePreviousPowerPlanAsync(ct).ConfigureAwait(false);
                    summary.Details.Add(restored.Success
                        ? $"Restored previous power plan ({restored.ActiveSchemeName})."
                        : $"Could not restore previous power plan: {restored.Message}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                summary.Errors.Add(ex.Message);
            }

            return summary;
        }

        private static async Task<StartupEngineExecutionSummary> DisableWorkloadAsync(Func<Task>? hostRevertWorkloadAsync, CancellationToken ct)
        {
            var summary = new StartupEngineExecutionSummary
            {
                EngineId = "AI.Workload",
                Enabled = false,
                Participated = false,
                Status = "DISABLED",
                Summary = "Disabled because AI Workload or AI Optimization master is OFF."
            };

            try
            {
                await Task.Run(() =>
                {
                    WorkloadOptimizationEngine.Instance.Stop();
                    WorkloadOptimizationEngine.Instance.RollbackAllWorkloadSessions();
                }, ct).ConfigureAwait(false);

                if (hostRevertWorkloadAsync != null)
                    await hostRevertWorkloadAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                summary.Errors.Add(ex.Message);
            }

            return summary;
        }

        private static async Task<StartupEngineExecutionSummary> ExecuteAutoOptimizationStartupAsync(
            UnifiedAppSettings settings,
            AutoOptimizeConfig autoCfg,
            string normalizedTrigger,
            bool forceExecute,
            HashSet<string> executedTargets,
            StartupMasterExecutionReport report,
            CancellationToken ct)
        {
            var engine = AutoOptimizeEngine.Instance;

            if (!settings.AutoOptimizationEnabled)
            {
                if (autoCfg.Enabled)
                    engine.SyncWithGlobalConfig(false, 0);
                engine.EvaluateBootAndRecoverRuntime(settings);

                report.Notes.Add("Auto Optimization master is OFF: scheduler disabled without affecting AI Optimization.");
                return new StartupEngineExecutionSummary
                {
                    EngineId = "AutoOptimization",
                    Enabled = false,
                    Participated = false,
                    Status = "DISABLED",
                    Summary = "Disabled because Auto Optimization master is OFF."
                };
            }

            if (!autoCfg.Enabled)
            {
                engine.SyncWithGlobalConfig(true, 0);
                autoCfg = engine.LoadConfig();
            }

            var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, autoCfg);
            if (!eval.IsScheduleEligible)
            {
                engine.EvaluateBootAndRecoverRuntime(settings);
                return new StartupEngineExecutionSummary
                {
                    EngineId = "AutoOptimization",
                    Enabled = true,
                    Participated = false,
                    Status = "PARTIAL",
                    Summary = eval.Reason
                };
            }

            if (!forceExecute && eval.DelayStartupByInterval)
            {
                engine.EvaluateBootAndRecoverRuntime(settings);
                return new StartupEngineExecutionSummary
                {
                    EngineId = "AutoOptimization",
                    Enabled = true,
                    Participated = true,
                    Status = "ALREADY_OPTIMIZED",
                    Planned = eval.SelectedTasks.Count,
                    Skipped = eval.SelectedTasks.Count,
                    Summary = $"Scheduler initialized; StartupPolicy='next-interval' scheduled next run in {autoCfg.IntervalMin} min."
                };
            }

            report.Notes.Add($"Auto Optimization master is ON: running startup cycle ({normalizedTrigger}) and arming {autoCfg.IntervalMin}m interval.");
            int beforeDedup = executedTargets.Count;
            var autoSummary = await engine.ExecuteStartupAutoOptimizationAsync(
                MapAutoTriggerLabel(normalizedTrigger),
                executedTargets,
                ct).ConfigureAwait(false);

            foreach (var t in autoSummary.CanonicalTargets)
                executedTargets.Add(t);

            int dedupDelta = Math.Max(0, autoSummary.Skipped - Math.Max(0, eval.SelectedTasks.Count - autoSummary.CanonicalTargets.Count));
            if (autoSummary.Planned > autoSummary.CanonicalTargets.Count && beforeDedup > 0)
            {
                report.DeduplicatedTargetSkips += Math.Max(0, eval.SelectedTasks.Count - autoSummary.CanonicalTargets.Count);
            }
            _ = dedupDelta;

            return autoSummary;
        }

        private static string MapAutoTriggerLabel(string triggerSource)
        {
            if (triggerSource.Contains("sign", StringComparison.OrdinalIgnoreCase))
                return "Windows sign-in";
            if (triggerSource.Contains("unlock", StringComparison.OrdinalIgnoreCase))
                return "Windows unlock";
            return "Windows startup";
        }

        private static string ClassifyTriggerKind(string triggerSource)
        {
            string sidOrSession = UniversalDeviceEligibilityProbe.Current.ResolveActiveUserSid(out _)
                ?? $"sid0-{Process.GetCurrentProcess().SessionId}";

            if (triggerSource.Contains("sign", StringComparison.OrdinalIgnoreCase))
                return $"signin:{sidOrSession}";
            if (triggerSource.Contains("unlock", StringComparison.OrdinalIgnoreCase))
                return $"unlock:{sidOrSession}";
            if (triggerSource.Contains("manual", StringComparison.OrdinalIgnoreCase))
                return $"manual:{Guid.NewGuid():N}";
            return "startup";
        }

        private static string BuildConfigFingerprint(UnifiedAppSettings s, AutoOptimizeConfig a)
        {
            return $"{s.StartWithWindows}|{s.StartMinimized}|{s.AiOptimizationEnabled}|{s.AutoOptimizationEnabled}|{s.AiFeatures.ProcessKiller}|{s.AiFeatures.PowerPlan}|{s.AiFeatures.Workload}|{s.Policies.ProcessKillerAutoStart}|{s.Policies.PowerPlan}|{s.Policies.Workload}|{a.Enabled}|{a.Paused}|{a.StartupPolicy}|{a.IntervalMin}";
        }

        private void SaveReport(StartupMasterExecutionReport report)
        {
            lock (_stateLock)
            {
                _lastReport = report;
            }

            try
            {
                string? dir = Path.GetDirectoryName(ReportFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string tmp = ReportFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(report, _jsonOptions));
                if (File.Exists(ReportFilePath))
                    File.Replace(tmp, ReportFilePath, null, ignoreMetadataErrors: true);
                else
                    File.Move(tmp, ReportFilePath, overwrite: true);
            }
            catch { }
        }
    }
}
