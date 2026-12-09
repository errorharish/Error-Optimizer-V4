#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class StartupMasterExecutionTests : IDisposable
    {
        private readonly UnifiedAppSettings _origSettings;
        private readonly AutoOptimizeConfig _origAutoCfg;
        private readonly string _origPowerSchemeGuid;
        private readonly bool _origBgPowerRunning;
        private readonly bool _origWorkloadEnabled;

        private readonly ITestOutputHelper _output;

        public StartupMasterExecutionTests(ITestOutputHelper output)
        {
            _output = output;
            _origSettings = UnifiedSettingsStore.LoadSafe();
            _origAutoCfg = AutoOptimizeEngine.Instance.LoadConfig();
            _origBgPowerRunning = PowerPlanEngine.Instance.IsBackgroundEnforcementRunning;
            WorkloadOptimizationEngine.Instance.LoadConfiguration();
            _origWorkloadEnabled = WorkloadOptimizationEngine.Instance.Config.IsEnabled;

            try
            {
                var active = PowerPlanEngine.Instance.GetActiveSchemeAsync(CancellationToken.None).GetAwaiter().GetResult();
                _origPowerSchemeGuid = active.guid ?? string.Empty;
            }
            catch
            {
                _origPowerSchemeGuid = string.Empty;
            }

            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
        }

        public void Dispose()
        {
            try { StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting(); } catch { }
            try { AutoOptimizeEngine.Instance.SaveConfig(_origAutoCfg); } catch { }
            try { UnifiedSettingsStore.Save(_origSettings); } catch { }

            try
            {
                if (!_origBgPowerRunning)
                    PowerPlanEngine.Instance.StopBackgroundEnforcement();
                if (!string.IsNullOrWhiteSpace(_origPowerSchemeGuid))
                    PowerPlanEngine.Instance.RestorePreviousPowerPlanAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch { }

            try
            {
                if (!_origWorkloadEnabled)
                {
                    WorkloadOptimizationEngine.Instance.Stop();
                    WorkloadOptimizationEngine.Instance.RollbackAllWorkloadSessions();
                }
            }
            catch { }

            try
            {
                bool pkActive = _origSettings.AiOptimizationEnabled && _origSettings.AiFeatures.ProcessKiller;
                AdaptiveProcessManager.Instance.SetRuntimePausedByMaster(!pkActive);
            }
            catch { }
        }

        private static UnifiedAppSettings CloneSettings(UnifiedAppSettings source)
        {
            var json = JsonSerializer.Serialize(source);
            return JsonSerializer.Deserialize<UnifiedAppSettings>(json) ?? UnifiedAppSettings.CreateDefaults();
        }

        [Fact]
        public void DefaultSettings_EnableAllThreeAiPolicies_SoMasterAiRunsFullWorkflow()
        {
            var defaults = UnifiedAppSettings.CreateDefaults();
            Assert.True(defaults.Policies.ProcessKiller);
            Assert.True(defaults.Policies.ProcessKillerAutoStart);
            Assert.True(defaults.Policies.PowerPlan);
            Assert.True(defaults.Policies.Workload);
        }

        [BiosOptimizer.Tests.Isolation.LiveTheory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task MasterControls_AllFourCombinations_ExecuteVerifyAndIsolateIndependently(bool aiOn, bool autoOn)
        {
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();

            var settings = CloneSettings(_origSettings);
            settings.AiOptimizationEnabled = aiOn;
            settings.AutoOptimizationEnabled = autoOn;
            settings.AiProcessKillerEnabled = true;
            settings.AiFeatures.ProcessKiller = true;
            settings.AiFeatures.PowerPlan = true;
            settings.AiFeatures.Workload = true;
            settings.Policies.ProcessKiller = true;
            settings.Policies.ProcessKillerAutoStart = true;
            settings.Policies.PowerPlan = true;
            settings.Policies.Workload = true;
            settings.Policies.AutoOptimize = true;
            UnifiedSettingsStore.Save(settings);

            var autoCfg = new AutoOptimizeConfig
            {
                Enabled = autoOn,
                Paused = false,
                IntervalMin = 5,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                CloseBehavior = "background",
                SafeOnly = true,
                RecycleConfirm = true,
                SkipRecentTemp = true,
                Profile = "Balanced",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns, AutoOptimizeTaskIds.TempWindows }
            };
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(autoCfg);

            var report = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsSignIn",
                forceExecute: true,
                managePowerPlan: true,
                ct: CancellationToken.None);

            Assert.Equal(aiOn, report.AiMasterEnabled);
            Assert.Equal(autoOn, report.AutoOptimizeMasterEnabled);
            Assert.True(report.Engines.ContainsKey("AI.ProcessKiller"));
            Assert.True(report.Engines.ContainsKey("AI.PowerPlan"));
            Assert.True(report.Engines.ContainsKey("AI.Workload"));
            Assert.True(report.Engines.ContainsKey("AutoOptimization"));

            var pk = report.Engines["AI.ProcessKiller"];
            var pp = report.Engines["AI.PowerPlan"];
            var wl = report.Engines["AI.Workload"];
            var ao = report.Engines["AutoOptimization"];

            if (aiOn)
            {
                Assert.True(pk.Participated, $"AI.ProcessKiller did not participate: {pk.Summary}");
                Assert.True(pp.Participated, $"AI.PowerPlan did not participate: {pp.Summary}");
                Assert.True(wl.Participated, $"AI.Workload did not participate: {wl.Summary}");

                Assert.NotEqual("DISABLED", pk.Status);
                Assert.NotEqual("DISABLED", pp.Status);
                Assert.NotEqual("DISABLED", wl.Status);
                Assert.Equal(0, report.TotalFailed);
                Assert.Equal("ACTIVE", report.AiMasterStatus);

                // AI Power Plan must have verified active Windows power scheme & armed background governor
                Assert.True(pp.Planned >= 1);
                Assert.True(pp.Verified + pp.AlreadyOptimized >= 1, $"AI Power Plan reported no verified or already-optimized state: {pp.Summary}");
                Assert.True(PowerPlanEngine.Instance.IsBackgroundEnforcementRunning);
                Assert.True(await PowerPlanEngine.Instance.IsCurrentSchemeAiManagedAsync(CancellationToken.None));

                // AI Workload monitor & configuration active
                Assert.True(WorkloadOptimizationEngine.Instance.Config.IsEnabled);
            }
            else
            {
                Assert.False(pk.Participated);
                Assert.Equal("DISABLED", pk.Status);
                Assert.False(pp.Participated);
                Assert.Equal("DISABLED", pp.Status);
                Assert.False(wl.Participated);
                Assert.Equal("DISABLED", wl.Status);
                Assert.Equal("DISABLED", report.AiMasterStatus);
                Assert.False(PowerPlanEngine.Instance.IsBackgroundEnforcementRunning);
                Assert.False(WorkloadOptimizationEngine.Instance.Config.IsEnabled);
            }

            if (autoOn)
            {
                Assert.True(ao.Enabled);
                Assert.True(ao.Participated, $"AutoOptimization did not participate: {ao.Summary}");
                Assert.NotEqual("DISABLED", ao.Status);
                Assert.Equal("ACTIVE", report.AutoMasterStatus);
                Assert.Equal(2, ao.Planned);
                Assert.Equal(2, ao.Executed + ao.AlreadyOptimized + ao.Skipped + ao.Blocked + ao.Failed);

                // Interval timer must remain armed for subsequent maintenance runs
                var snap = AutoOptimizeEngine.Instance.GetStateSnapshot();
                Assert.True(snap.Config.Enabled);
                Assert.NotNull(snap.NextRunUtc);
                Assert.NotNull(snap.LastRunUtc);
            }
            else
            {
                Assert.False(ao.Enabled);
                Assert.False(ao.Participated);
                Assert.Equal("DISABLED", ao.Status);
                Assert.Equal("DISABLED", report.AutoMasterStatus);
                Assert.Null(AutoOptimizeEngine.Instance.GetStateSnapshot().NextRunUtc);
            }

            if (!aiOn && !autoOn)
            {
                Assert.Equal("StandingBy", report.OverallStatus);
                Assert.Equal(0, report.TotalExecuted);
            }
            else
            {
                Assert.NotEqual("StandingBy", report.OverallStatus);
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task AiPowerPlan_SecondStartupRun_DetectsAlreadyOptimizedWithoutRedundantWrites()
        {
            var first = await PowerPlanEngine.Instance.ExecuteStartupPowerOptimizationAsync(CancellationToken.None);
            Assert.True(first.Participated);
            Assert.NotEqual("FAILED", first.Status);

            var second = await PowerPlanEngine.Instance.ExecuteStartupPowerOptimizationAsync(CancellationToken.None);
            Assert.True(second.Participated);
            Assert.Equal(0, second.Executed);
            Assert.True(second.AlreadyOptimized >= 1, $"Expected AlreadyOptimized >= 1, got {second.AlreadyOptimized} ({second.Summary})");
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task TriggerDeduplication_PreventsDuplicateStartupExecutionPerCycle()
        {
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();

            var settings = CloneSettings(_origSettings);
            settings.StartWithWindows = true;
            settings.StartMinimized = true;
            settings.AiOptimizationEnabled = true;
            settings.AutoOptimizationEnabled = false;
            settings.AiFeatures.ProcessKiller = false;
            settings.AiFeatures.PowerPlan = true;
            settings.AiFeatures.Workload = true;
            settings.Policies.PowerPlan = true;
            settings.Policies.Workload = true;
            UnifiedSettingsStore.Save(settings);

            var run1 = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync("WindowsStartup", forceExecute: false);
            var run2 = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync("WindowsStartup", forceExecute: false);

            // Exact same timestamp/report returned for duplicate WindowsStartup signal in same boot + config
            Assert.Equal(run1.TriggeredUtc, run2.TriggeredUtc);
            Assert.Equal(run1.CycleKey, run2.CycleKey);
        }

        [Fact]
        public async Task AutoOptimizeEngine_RespectsCanonicalTargetLockContention_And_Deduplication()
        {
            var cfg = new AutoOptimizeConfig
            {
                Enabled = true,
                Paused = false,
                IntervalMin = 5,
                RunOnWindowsStartup = true,
                StartupPolicy = "immediate",
                SafeOnly = true,
                RecycleConfirm = true,
                Profile = "Balanced",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns, AutoOptimizeTaskIds.TempWindows }
            };
            var settings = CloneSettings(_origSettings);
            settings.AiOptimizationEnabled = false;
            settings.AutoOptimizationEnabled = true;
            UnifiedSettingsStore.Save(settings);
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg);

            // Simulate another engine holding DNS canonical lock while AutoOptimize skips pre-handled TempWindows
            using var lockLease = TargetExecutionCoordinator.Instance.TryAcquire(
                AutoOptimizeEngine.GetCanonicalTargetForTask(AutoOptimizeTaskIds.SysDns),
                TimeSpan.FromSeconds(1));
            Assert.NotNull(lockLease);

            var skipSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                AutoOptimizeEngine.GetCanonicalTargetForTask(AutoOptimizeTaskIds.TempWindows)
            };

            var summary = await AutoOptimizeEngine.Instance.ExecuteStartupAutoOptimizationAsync(
                "Windows startup",
                skipCanonicalTargets: skipSet,
                ct: CancellationToken.None);

            // 1 deduplicated (TempWindows) + 1 skipped wait or executed after 5s timeout?
            // Note: Wait(5s) fails when same thread or background thread holds SemaphoreSlim(1,1) ONLY if held across the await!
            Assert.True(summary.Participated);
            Assert.Equal(2, summary.Planned);
            Assert.True(summary.Skipped >= 1);
            Assert.True(summary.Blocked >= 1, $"Expected lock contention Blocked >= 1, got {summary.Blocked} ({summary.Summary})");
        }

        [Fact]
        public void AutoOptimize_StartupPolicyAfterDelay_RemainsEligibleIndependentOfAiMasterAndUptime()
        {
            var settings = CloneSettings(_origSettings);
            settings.AiOptimizationEnabled = false;
            settings.AutoOptimizationEnabled = true;
            settings.Policies.AutoOptimize = false;

            var cfg = new AutoOptimizeConfig
            {
                Enabled = true,
                Paused = false,
                IntervalMin = 10,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
            };
            AutoOptimizeEngine.Instance.SaveConfig(cfg);

            // Force cold-boot detection in runtime
            AutoOptimizeEngine.Instance.SetRuntimeStateForTesting(
                lastBootUtc: DateTime.UtcNow.AddDays(-1),
                lastStartupRunBootUtc: null,
                nextRunUtc: null,
                appOpen: false);

            var eval = AutoOptimizePolicyEvaluator.Evaluate(settings, cfg);
            Assert.True(eval.IsStartupEligible);
            Assert.False(eval.DelayStartupByInterval);

            var recovered = AutoOptimizeEngine.Instance.EvaluateBootAndRecoverRuntime(settings);
            Assert.NotNull(recovered.NextRunUtc);
            Assert.NotEqual(recovered.LastBootUtc, recovered.LastStartupRunBootUtc);

            // Even if host UI is open and PC uptime > 15m, due tick must trigger Windows startup once
            AutoOptimizeEngine.Instance.SetRuntimeStateForTesting(
                lastBootUtc: recovered.LastBootUtc,
                lastStartupRunBootUtc: null,
                nextRunUtc: DateTime.UtcNow.AddSeconds(-1),
                appOpen: true);
            bool due = AutoOptimizeEngine.Instance.TrySelectDueScheduledRun(settings, out string trigger, out var tasks);
            Assert.True(due);
            Assert.Equal("Windows startup", trigger);
            Assert.Contains(AutoOptimizeTaskIds.SysDns, tasks);
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task AiSubFeatureIsolation_SkipsDisabledPowerPlan_WhileRunningEnabledEngines()
        {
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();

            var settings = CloneSettings(_origSettings);
            settings.StartWithWindows = true;
            settings.StartMinimized = true;
            settings.AiOptimizationEnabled = true;
            settings.AutoOptimizationEnabled = false;
            settings.AiFeatures.ProcessKiller = true;
            settings.AiFeatures.PowerPlan = false;
            settings.AiFeatures.Workload = true;
            settings.Policies.ProcessKiller = true;
            settings.Policies.ProcessKillerAutoStart = true;
            settings.Policies.PowerPlan = false;
            settings.Policies.Workload = true;
            UnifiedSettingsStore.Save(settings);

            var report = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsStartup",
                forceExecute: true,
                managePowerPlan: true);

            Assert.True(report.Engines["AI.ProcessKiller"].Participated);
            Assert.False(report.Engines["AI.PowerPlan"].Participated);
            Assert.Equal("DISABLED", report.Engines["AI.PowerPlan"].Status);
            Assert.True(report.Engines["AI.Workload"].Participated);
            Assert.False(report.Engines["AutoOptimization"].Participated);
        }

        [BiosOptimizer.Tests.Isolation.LiveTheory]
        [InlineData(false, false, true, true, false, false)]
        [InlineData(true, false, true, true, false, false)]
        [InlineData(true, true, false, false, false, false)]
        [InlineData(true, true, true, false, true, false)]
        [InlineData(true, true, false, true, false, true)]
        [InlineData(true, true, true, true, true, true)]
        public async Task StartupGate_SixMatrixTruthTable_ControlsAutomaticExecution(
            bool startWithWindows,
            bool startMinimized,
            bool aiOn,
            bool autoOn,
            bool expectAiExecuted,
            bool expectAutoExecuted)
        {
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();

            var settings = CloneSettings(_origSettings);
            settings.StartWithWindows = startWithWindows;
            settings.StartMinimized = startMinimized;
            settings.RunInSystemTray = startMinimized;
            settings.AiOptimizationEnabled = aiOn;
            settings.AutoOptimizationEnabled = autoOn;
            settings.AiFeatures.ProcessKiller = true;
            settings.AiFeatures.PowerPlan = true;
            settings.AiFeatures.Workload = true;
            settings.Policies.ProcessKiller = true;
            settings.Policies.ProcessKillerAutoStart = true;
            settings.Policies.PowerPlan = true;
            settings.Policies.Workload = true;
            settings.Policies.AutoOptimize = true;
            UnifiedSettingsStore.Save(settings);

            var autoCfg = new AutoOptimizeConfig
            {
                Enabled = autoOn,
                Paused = false,
                IntervalMin = 5,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                CloseBehavior = "background",
                SafeOnly = true,
                RecycleConfirm = true,
                SkipRecentTemp = true,
                Profile = "Balanced",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns, AutoOptimizeTaskIds.TempWindows }
            };
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(autoCfg);

            var report = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsSignIn",
                forceExecute: false,
                managePowerPlan: true,
                ct: CancellationToken.None);

            Assert.Equal(startWithWindows && startMinimized, report.StartupGateOpen);
            Assert.Equal(expectAiExecuted, report.Engines["AI.ProcessKiller"].Participated);
            Assert.Equal(expectAiExecuted, report.Engines["AI.PowerPlan"].Participated);
            Assert.Equal(expectAiExecuted, report.Engines["AI.Workload"].Participated);
            Assert.Equal(expectAutoExecuted, report.Engines["AutoOptimization"].Participated);
            Assert.Equal(expectAiExecuted ? "ACTIVE" : "DISABLED", report.AiMasterStatus);
            Assert.Equal(expectAutoExecuted ? "ACTIVE" : "DISABLED", report.AutoMasterStatus);
        }

        [Fact]
        public void MasterStatusAggregation_ProtectedTargetsStayActive_GenuineFailuresReportDegraded()
        {
            var settings = UnifiedAppSettings.CreateDefaults();
            settings.AiOptimizationEnabled = true;
            settings.AiFeatures.ProcessKiller = true;
            settings.AiFeatures.PowerPlan = true;
            settings.AiFeatures.Workload = true;
            settings.Policies.ProcessKillerAutoStart = true;
            settings.Policies.PowerPlan = true;
            settings.Policies.Workload = true;

            var cleanProtectedReport = new StartupMasterExecutionReport();
            cleanProtectedReport.Engines["AI.ProcessKiller"] = new StartupEngineExecutionSummary
            {
                EngineId = "AI.ProcessKiller",
                Enabled = true,
                Participated = true,
                Status = "ALREADY_OPTIMIZED",
                Blocked = 7,
                Skipped = 262,
                Failed = 0
            };
            cleanProtectedReport.Engines["AI.PowerPlan"] = new StartupEngineExecutionSummary
            {
                EngineId = "AI.PowerPlan",
                Enabled = true,
                Participated = true,
                Status = "SUCCEEDED"
            };
            cleanProtectedReport.Engines["AI.Workload"] = new StartupEngineExecutionSummary
            {
                EngineId = "AI.Workload",
                Enabled = true,
                Participated = true,
                Status = "ALREADY_OPTIMIZED"
            };

            Assert.Equal("ACTIVE", StartupMasterExecutionOrchestrator.ComputeAiMasterStatus(settings, cleanProtectedReport));

            cleanProtectedReport.Engines["AI.ProcessKiller"].Status = "FAILED";
            cleanProtectedReport.Engines["AI.ProcessKiller"].Failed = 1;
            Assert.Equal("DEGRADED", StartupMasterExecutionOrchestrator.ComputeAiMasterStatus(settings, cleanProtectedReport));
        }

        [BiosOptimizer.Tests.Isolation.LiveFact(Skip = "Live acceptance test for the removed Windows Service pipe; it executes real optimizations. Verify in the running application.")]
        public async Task LiveServiceIpc_AllFourCombinations_ExecuteAndVerifyOverNamedPipe()
        {
            static async Task<IpcResponse> SendIpcAsync(IpcMessageType type, string? payload, int timeoutMs = 15000)
            {
                using var pipe = new NamedPipeClientStream(".", "BiosOptimizer_IPC_v2_default", PipeDirection.InOut);
                using var cts = new CancellationTokenSource(timeoutMs);
                await pipe.ConnectAsync(3000, cts.Token);

                var msg = new IpcMessage { Type = type, Payload = payload };
                byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg) + "\n");
                await pipe.WriteAsync(bytes, 0, bytes.Length, cts.Token);
                await pipe.FlushAsync(cts.Token);

                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 16384, leaveOpen: true);
                string? line;
                while ((line = await reader.ReadLineAsync(cts.Token)) != null)
                {
                    var resp = JsonSerializer.Deserialize<IpcResponse>(line);
                    if (resp != null && !resp.IsProgress)
                        return resp;
                }
                throw new IOException($"Pipe closed before receiving non-progress response for {type}.");
            }

            // Verify deployed BiosOptimizer.Service pipe is reachable
            var bootReportResp = await SendIpcAsync(IpcMessageType.GetStartupExecutionStatus, null, 10000);
            Assert.True(bootReportResp.Success, $"GetStartupExecutionStatus failed: {bootReportResp.ErrorMessage}");
            _output.WriteLine($"Service boot/current report JSON len={bootReportResp.Data?.Length ?? 0}");

            var origAutoJson = JsonSerializer.Serialize(_origAutoCfg);
            var origSettingsJson = JsonSerializer.Serialize(_origSettings);

            try
            {
                var combos = new (bool ai, bool auto)[]
                {
                    (false, false),
                    (true, false),
                    (false, true),
                    (true, true)
                };

                foreach (var (ai, auto) in combos)
                {
                    var patch = JsonSerializer.Serialize(new
                    {
                        aiOptimizationEnabled = ai,
                        autoOptimizationEnabled = auto,
                        aiFeatures = new { processKiller = true, powerPlan = true, workload = true },
                        policies = new { processKiller = true, processKillerAutoStart = true, powerPlan = true, workload = true, autoOptimize = true }
                    });

                    var saveResp = await SendIpcAsync(IpcMessageType.SaveUnifiedSettings, patch, 20000);
                    Assert.True(saveResp.Success, $"SaveUnifiedSettings({ai},{auto}) failed: {saveResp.ErrorMessage}");

                    if (auto)
                    {
                        var aoCfg = new AutoOptimizeConfig
                        {
                            Enabled = true,
                            Paused = false,
                            IntervalMin = 5,
                            RunOnWindowsStartup = true,
                            StartupPolicy = "after-delay",
                            CloseBehavior = "background",
                            SafeOnly = true,
                            RecycleConfirm = true,
                            SkipRecentTemp = true,
                            Profile = "Balanced",
                            Tasks = new List<string> { AutoOptimizeTaskIds.SysDns, AutoOptimizeTaskIds.TempWindows }
                        };
                        var aoSave = await SendIpcAsync(IpcMessageType.SaveAutoOptimizeConfig, JsonSerializer.Serialize(aoCfg), 10000);
                        Assert.True(aoSave.Success, $"SaveAutoOptimizeConfig failed: {aoSave.ErrorMessage}");
                    }

                    var execResp = await SendIpcAsync(
                        IpcMessageType.ExecuteStartupMasterWorkflows,
                        "{\"trigger\":\"ManualStartupSimulation\",\"forceExecute\":true}",
                        90000);
                    Assert.True(execResp.Success, $"ExecuteStartupMasterWorkflows({ai},{auto}) failed: {execResp.ErrorMessage}");
                    Assert.False(string.IsNullOrWhiteSpace(execResp.Data));

                    var report = JsonSerializer.Deserialize<StartupMasterExecutionReport>(
                        execResp.Data!,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    Assert.NotNull(report);
                    Assert.Equal(ai, report!.AiMasterEnabled);
                    Assert.Equal(auto, report.AutoOptimizeMasterEnabled);

                    var pk = report.Engines["AI.ProcessKiller"];
                    var pp = report.Engines["AI.PowerPlan"];
                    var wl = report.Engines["AI.Workload"];
                    var ao = report.Engines["AutoOptimization"];

                    Assert.Equal(ai && report.AiMasterEnabled, pk.Participated);
                    Assert.Equal(ai, pp.Participated);
                    Assert.Equal(ai, wl.Participated);
                    Assert.Equal(auto, ao.Participated);

                    _output.WriteLine(
                        $"IPC COMBO(AI={ai},Auto={auto}): Overall={report.OverallStatus} | " +
                        $"PK={pk.Status}(p={pk.Planned},e={pk.Executed},v={pk.Verified},ao={pk.AlreadyOptimized}) | " +
                        $"PP={pp.Status}(p={pp.Planned},e={pp.Executed},v={pp.Verified},ao={pp.AlreadyOptimized}) | " +
                        $"WL={wl.Status}(p={wl.Planned},e={wl.Executed},v={wl.Verified},ao={wl.AlreadyOptimized}) | " +
                        $"AUTO={ao.Status}(p={ao.Planned},e={ao.Executed},v={ao.Verified},ao={ao.AlreadyOptimized},s={ao.Skipped})");
                }
            }
            finally
            {
                try { await SendIpcAsync(IpcMessageType.SaveUnifiedSettings, origSettingsJson, 20000); } catch { }
                try { await SendIpcAsync(IpcMessageType.SaveAutoOptimizeConfig, origAutoJson, 15000); } catch { }
            }
        }
    }
}
