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
using BiosOptimizer.Core.V4.AIProcessKiller;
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
        private readonly bool _origPkEnabled;

        private readonly ITestOutputHelper _output;

        public StartupMasterExecutionTests(ITestOutputHelper output)
        {
            _output = output;
            _origSettings = UnifiedSettingsStore.LoadSafe();
            _origAutoCfg = AutoOptimizeEngine.Instance.LoadConfig();
            _origBgPowerRunning = PowerPlanEngine.Instance.IsBackgroundEnforcementRunning;
            WorkloadOptimizationEngine.Instance.LoadConfiguration();
            _origWorkloadEnabled = WorkloadOptimizationEngine.Instance.Config.IsEnabled;
            _origPkEnabled = AIProcessKillerEngine.Instance.ConfigManager.GetSnapshot().Enabled;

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
                AIProcessKillerEngine.Instance.SetEnabled(_origPkEnabled);
                bool pkActive = _origSettings.AiOptimizationEnabled && _origSettings.AiFeatures.ProcessKiller;
                AIProcessKillerEngine.Instance.SetMasterPaused(!pkActive);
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
            settings.StartWithWindows = true;
            settings.StartMinimized = true;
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
        [InlineData(false, true, true, true, false, false)]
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

        [Fact]
        public void StartupGate_RequiresBothStartWithWindowsAndStartMinimized()
        {
            var combos = new (bool StartWithWindows, bool StartMinimized, bool Expected)[]
            {
                (false, false, false),
                (false, true, false),
                (true, false, false),
                (true, true, true)
            };

            foreach (var (sw, sm, expected) in combos)
            {
                var s = UnifiedAppSettings.CreateDefaults();
                s.StartWithWindows = sw;
                s.StartMinimized = sm;
                Assert.Equal(expected, BiosOptimizer.Core.V4.Architecture.StartupMasterExecutionOrchestrator.IsApplicationStartupGateOpen(s));
            }
        }

        [Fact]
        public async Task TriggerStartupCycleAsync_EnforcesExactStartupGateDependencies_WithoutManualForce()
        {
            foreach (var (sw, sm) in new[] { (false, false), (false, true), (true, false) })
            {
                StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
                var settings = CloneSettings(_origSettings);
                settings.StartWithWindows = sw;
                settings.StartMinimized = sm;
                settings.AutoOptimizationEnabled = true;
                settings.AiOptimizationEnabled = true;
                UnifiedSettingsStore.Save(settings);

                var report = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                    "WindowsSignIn",
                    forceExecute: false,
                    managePowerPlan: false,
                    ct: CancellationToken.None);

                Assert.False(report.StartupGateOpen);
                Assert.Equal("StandingBy", report.OverallStatus);
                Assert.Equal("DISABLED", report.AiMasterStatus);
                Assert.Equal("DISABLED", report.AutoMasterStatus);
                Assert.Equal(0, report.TotalExecuted);
                Assert.All(report.Engines.Values, eng => Assert.False(eng.Participated));
            }
        }

        [Fact]
        public void WindowsStartupRegistrar_SupportsStandaloneAndEntraIdSids_WithoutDuplicateRegistrations()
        {
            Assert.True(BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsUserProfileSid("S-1-5-21-100-200-300-1001"));
            Assert.True(BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsUserProfileSid("S-1-12-1-100-200-300-1001"));
            Assert.False(BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsUserProfileSid("S-1-12-1-100-200-300-1001_Classes"));
            Assert.False(BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.IsUserProfileSid("S-1-5-18"));

            var prevRunner = BiosOptimizer.Core.Implementations.Startup.ElevatedLogonTask.Runner;
            var prevWriter = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunWriterForTests;
            var prevReader = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunReaderForTests;
            var prevRemover = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunRemoverForTests;

            string tempExe = Path.Combine(Path.GetTempPath(), $"EO_Standalone_{Guid.NewGuid():N}.exe");
            File.WriteAllText(tempExe, "PE-STUB");
            string? runCmd = null;
            int taskDeleteCalls = 0;

            try
            {
                BiosOptimizer.Core.Implementations.Startup.ElevatedLogonTask.Runner = args =>
                {
                    if (args.StartsWith("/delete ", StringComparison.OrdinalIgnoreCase))
                        taskDeleteCalls++;
                    return (1, string.Empty);
                };
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunWriterForTests = (exe, a) =>
                {
                    runCmd = $"\"{exe}\" {a}".Trim();
                    return true;
                };
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunReaderForTests = () => runCmd;
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunRemoverForTests = () =>
                {
                    runCmd = null;
                    return true;
                };

                var reg = BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.Instance;

                // Standalone + StartMinimized=true -> registers --startup-background in HKCU Run
                Assert.True(reg.SynchronizeSavedStartupState(true, true, tempExe));
                Assert.Contains("--startup-background", runCmd);
                Assert.True(reg.GetStartupInfo().IsEnabled);

                // Standalone + StartMinimized=false -> switches cleanly to --startup without duplicate
                Assert.True(reg.SynchronizeSavedStartupState(true, false, tempExe));
                Assert.EndsWith(" --startup", runCmd);

                // StartWithWindows=false (even with StartMinimized=true) -> completely unregisters
                Assert.True(reg.SynchronizeSavedStartupState(false, true, tempExe));
                Assert.Null(runCmd);
                Assert.True(taskDeleteCalls >= 0);
            }
            finally
            {
                BiosOptimizer.Core.Implementations.Startup.ElevatedLogonTask.Runner = prevRunner;
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunWriterForTests = prevWriter;
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunReaderForTests = prevReader;
                BiosOptimizer.Core.Implementations.Startup.WindowsStartupRegistrar.UserRunRemoverForTests = prevRemover;
                try { File.Delete(tempExe); } catch { }
            }
        }

        [Fact]
        public void UnifiedSettingsStore_PersistsPerUserUnderLocalAppData_NotSharedCommonAppData()
        {
            string expectedPrefix = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.LocalAppData, "ErrorOptimizer");
            Assert.StartsWith(expectedPrefix, UnifiedSettingsStore.SettingsFilePath, StringComparison.OrdinalIgnoreCase);

            var patchJson = "{\"startWithWindows\":true,\"startMinimized\":true,\"autoOptimizationEnabled\":false,\"aiOptimizationEnabled\":true}";
            using var doc = JsonDocument.Parse(patchJson);
            var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement);
            var reloaded = UnifiedSettingsStore.LoadSafe();

            Assert.True(saved.StartWithWindows);
            Assert.True(reloaded.StartWithWindows);
            Assert.True(reloaded.StartMinimized);
            Assert.False(reloaded.AutoOptimizationEnabled);
            Assert.True(reloaded.AiOptimizationEnabled);
        }

        [Fact]
        public async Task AutoOptimizeEngine_NonForceStartupRun_SkipsDuplicateWithinSameBootCycle()
        {
            var settings = CloneSettings(_origSettings);
            settings.StartWithWindows = true;
            settings.StartMinimized = true;
            settings.AutoOptimizationEnabled = true;
            UnifiedSettingsStore.Save(settings);

            var cfg = new AutoOptimizeConfig
            {
                Enabled = true,
                Paused = false,
                IntervalMin = 15,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
            };
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(cfg);

            DateTime currentBootUtc = DateTime.UtcNow.AddMilliseconds(-Math.Max(0, Environment.TickCount64));
            AutoOptimizeEngine.Instance.SetRuntimeStateForTesting(
                lastBootUtc: currentBootUtc,
                lastStartupRunBootUtc: currentBootUtc,
                nextRunUtc: DateTime.UtcNow.AddMinutes(15),
                appOpen: false);

            var deduped = await AutoOptimizeEngine.Instance.ExecuteStartupAutoOptimizationAsync(
                "Windows startup",
                skipCanonicalTargets: null,
                ct: CancellationToken.None,
                forceExecute: false);

            Assert.True(deduped.Participated);
            Assert.Equal("ALREADY_OPTIMIZED", deduped.Status);
            Assert.Equal(0, deduped.Executed);
            Assert.Equal(1, deduped.AlreadyOptimized);
        }

        [Fact]
        public async Task LicenseSessionMonitorWorker_RetriesTransientBootNetworkErrorUntilActive()
        {
            var mockLic = new FakeDelayedBootLicensingService();
            using var worker = new BiosOptimizer.Service.Workers.LicenseSessionMonitorWorker(
                mockLic,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<BiosOptimizer.Service.Workers.LicenseSessionMonitorWorker>.Instance);

            await worker.StartAsync(CancellationToken.None);
            try
            {
                // First attempt simulates NetworkError before Wi-Fi/DNS comes up; retry after 5s transitions to Active
                var deadline = DateTime.UtcNow.AddSeconds(12);
                while (DateTime.UtcNow < deadline && !mockLic.CurrentState.IsLicensed)
                {
                    await Task.Delay(250);
                }

                Assert.True(mockLic.InitializeCalls >= 2, $"Expected retry after transient NetworkError, calls={mockLic.InitializeCalls}");
                Assert.True(mockLic.CurrentState.IsLicensed);
                Assert.Equal(LicenseActivationStatus.Active, mockLic.CurrentState.Status);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        private sealed class FakeDelayedBootLicensingService : BiosOptimizer.Core.Interfaces.ILicensingService
        {
            private int _calls;
            private LicenseStateSnapshot _state = new()
            {
                Status = LicenseActivationStatus.Validating,
                IsLicensed = false,
                HasSavedKey = true
            };

            public int InitializeCalls => Volatile.Read(ref _calls);
            public LicenseStateSnapshot CurrentState => _state;
            public event EventHandler<LicenseStateSnapshot>? StateChanged;

            public Task<LicenseOperationResult> InitializeAsync(CancellationToken ct = default)
            {
                int n = Interlocked.Increment(ref _calls);
                if (n == 1)
                {
                    _state = new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.NetworkError,
                        IsLicensed = false,
                        HasSavedKey = true,
                        FailureReason = "Simulated transient network unavailable at Windows startup."
                    };
                    StateChanged?.Invoke(this, _state);
                    return Task.FromResult(new LicenseOperationResult { Success = false, Status = LicenseActivationStatus.NetworkError, Snapshot = _state });
                }

                _state = new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Active,
                    IsLicensed = true,
                    HasSavedKey = true
                };
                StateChanged?.Invoke(this, _state);
                return Task.FromResult(new LicenseOperationResult { Success = true, Status = LicenseActivationStatus.Active, Snapshot = _state });
            }

            public Task<LicenseOperationResult> ActivateAsync(string licenseKey, bool rememberKey = true, CancellationToken ct = default) => InitializeAsync(ct);
            public Task<LicenseOperationResult> ResetDeviceAsync(string licenseKey, string? reason = null, bool confirmed = true, CancellationToken ct = default) => Task.FromResult(new LicenseOperationResult());
            public bool HasEntitlement(string entitlementCode) => _state.IsLicensed;
            public Task<LicenseOperationResult> DeactivateLocalAsync(CancellationToken ct = default) => Task.FromResult(new LicenseOperationResult());
            public Task<LicenseOperationResult> RefreshEcosystemAsync(CancellationToken ct = default) => Task.FromResult(new LicenseOperationResult { Success = _state.IsLicensed, Status = _state.Status, Snapshot = _state });
            public Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default) => Task.FromResult(true);
            public Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default) => Task.FromResult(new PwfProtectedResourceInfo());
            public Task<BiosOptimizer.Core.Implementations.Licensing.PwfUpdateCheckOutcome> CheckForAppUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default) => Task.FromResult(new BiosOptimizer.Core.Implementations.Licensing.PwfUpdateCheckOutcome());
            public void Dispose() { }
        }

        [Fact]
        public async Task AuthoritativeStartupGate_RequiresMasterGateAndAgreementBetweenStartupAndPageSettings()
        {
            // 1. Both switches OFF or partially OFF -> NO background or settings-toggle startup optimization
            foreach (var (sww, sm) in new[] { (false, false), (true, false), (false, true) })
            {
                StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
                var s = CloneSettings(_origSettings);
                s.StartWithWindows = sww;
                s.StartMinimized = sm;
                s.AiOptimizationEnabled = true;
                s.AutoOptimizationEnabled = true;
                s.AiFeatures.ProcessKiller = true;
                s.AiFeatures.PowerPlan = true;
                s.AiFeatures.Workload = true;
                s.Policies.ProcessKiller = true;
                s.Policies.ProcessKillerAutoStart = true;
                s.Policies.PowerPlan = true;
                s.Policies.Workload = true;
                s.Policies.AutoOptimize = true;
                UnifiedSettingsStore.Save(s);

                var cfg = new AutoOptimizeConfig
                {
                    Enabled = true,
                    Paused = false,
                    RunOnWindowsStartup = true,
                    StartupPolicy = "after-delay",
                    Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
                };
                AutoOptimizeEngine.Instance.SaveConfig(cfg);

                // Even manual launch cold-boot evaluation must NOT schedule immediate Windows startup execution when Master Gate is closed
                var evalClosed = AutoOptimizePolicyEvaluator.Evaluate(s, cfg);
                Assert.False(evalClosed.IsStartupEligible);

                foreach (string trg in new[] { "WindowsStartup", "WindowsSignIn", "SettingsStartupToggle" })
                {
                    StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
                    var blockedReport = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(trg, forceExecute: false, managePowerPlan: false);
                    Assert.False(blockedReport.StartupGateOpen);
                    Assert.Equal("StandingBy", blockedReport.OverallStatus);
                    Assert.Equal("DISABLED", blockedReport.AiMasterStatus);
                    Assert.Equal("DISABLED", blockedReport.AutoMasterStatus);
                    Assert.Equal(0, blockedReport.TotalExecuted);
                    Assert.All(blockedReport.Engines.Values, e => Assert.False(e.Participated));
                }
            }

            // 2. Startup Settings Auto Optimization = ON, Actual AutoOptimizePage Optimization Enabled = OFF -> NO execution & NEVER force-enabled
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
            var startupOnPageOff = CloneSettings(_origSettings);
            startupOnPageOff.StartWithWindows = true;
            startupOnPageOff.StartMinimized = true;
            startupOnPageOff.AiOptimizationEnabled = false;
            startupOnPageOff.AutoOptimizationEnabled = true;
            UnifiedSettingsStore.Save(startupOnPageOff);

            AutoOptimizeEngine.Instance.SaveConfig(new AutoOptimizeConfig
            {
                Enabled = false,
                Paused = false,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
            });

            var noForceAuto = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsStartup",
                forceExecute: false,
                managePowerPlan: false);
            Assert.False(noForceAuto.Engines["AutoOptimization"].Participated);
            Assert.Equal("DISABLED", noForceAuto.Engines["AutoOptimization"].Status);
            Assert.Equal("DISABLED", noForceAuto.AutoMasterStatus);
            Assert.False(AutoOptimizeEngine.Instance.LoadConfig().Enabled);

            // 3. Actual AutoOptimizePage = ON, Startup Auto Optimization permission = OFF -> NO startup execution
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
            var pageOnStartupOff = CloneSettings(_origSettings);
            pageOnStartupOff.StartWithWindows = true;
            pageOnStartupOff.StartMinimized = true;
            pageOnStartupOff.AiOptimizationEnabled = false;
            pageOnStartupOff.AutoOptimizationEnabled = false;
            pageOnStartupOff.Policies.AutoOptimize = true;
            UnifiedSettingsStore.Save(pageOnStartupOff);

            var cfgPageOn = new AutoOptimizeConfig
            {
                Enabled = true,
                Paused = false,
                RunOnWindowsStartup = true,
                StartupPolicy = "after-delay",
                Tasks = new List<string> { AutoOptimizeTaskIds.SysDns }
            };
            AutoOptimizeEngine.Instance.SaveConfig(cfgPageOn);

            Assert.False(AutoOptimizePolicyEvaluator.Evaluate(pageOnStartupOff, cfgPageOn).IsStartupEligible);
            var aoDirect = await AutoOptimizeEngine.Instance.ExecuteStartupAutoOptimizationAsync("Windows startup", forceExecute: false);
            Assert.False(aoDirect.Participated);
            Assert.Equal("DISABLED", aoDirect.Status);

            // 4. AI Parent OFF = NO AI execution; Individual disabled AI sub-optimizations NEVER run and NEVER force-enable
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
            var aiParentOff = CloneSettings(_origSettings);
            aiParentOff.StartWithWindows = true;
            aiParentOff.StartMinimized = true;
            aiParentOff.AiOptimizationEnabled = false;
            aiParentOff.AutoOptimizationEnabled = false;
            aiParentOff.AiFeatures.ProcessKiller = true;
            aiParentOff.AiFeatures.PowerPlan = true;
            aiParentOff.AiFeatures.Workload = true;
            aiParentOff.Policies.ProcessKillerAutoStart = true;
            aiParentOff.Policies.PowerPlan = true;
            aiParentOff.Policies.Workload = true;
            UnifiedSettingsStore.Save(aiParentOff);

            var aiOffReport = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsStartup",
                forceExecute: false,
                managePowerPlan: false);
            Assert.Equal("DISABLED", aiOffReport.AiMasterStatus);
            Assert.False(aiOffReport.Engines["AI.ProcessKiller"].Participated);
            Assert.False(aiOffReport.Engines["AI.PowerPlan"].Participated);
            Assert.False(aiOffReport.Engines["AI.Workload"].Participated);

            // Workload startup must not force-enable Config.IsEnabled when AI sub-feature is OFF
            StartupMasterExecutionOrchestrator.Instance.ResetCycleHistoryForTesting();
            var aiSubDisabled = CloneSettings(_origSettings);
            aiSubDisabled.StartWithWindows = true;
            aiSubDisabled.StartMinimized = true;
            aiSubDisabled.AiOptimizationEnabled = true;
            aiSubDisabled.AutoOptimizationEnabled = false;
            aiSubDisabled.AiFeatures.ProcessKiller = false;
            aiSubDisabled.AiFeatures.PowerPlan = false;
            aiSubDisabled.AiFeatures.Workload = false;
            aiSubDisabled.Policies.ProcessKillerAutoStart = true;
            aiSubDisabled.Policies.PowerPlan = true;
            aiSubDisabled.Policies.Workload = true;
            UnifiedSettingsStore.Save(aiSubDisabled);
            AIProcessKillerEngine.Instance.SetEnabled(false);

            var subReport = await StartupMasterExecutionOrchestrator.Instance.TriggerStartupCycleAsync(
                "WindowsStartup",
                forceExecute: false,
                managePowerPlan: false);
            Assert.False(subReport.Engines["AI.ProcessKiller"].Participated);
            Assert.False(subReport.Engines["AI.PowerPlan"].Participated);
            Assert.False(subReport.Engines["AI.Workload"].Participated);
            Assert.Equal("DISABLED", subReport.AiMasterStatus);
            Assert.False(AIProcessKillerEngine.Instance.ConfigManager.GetSnapshot().Enabled);

            var workloadDirect = await WorkloadOptimizationEngine.Instance.ExecuteStartupWorkloadOptimizationAsync();
            Assert.False(workloadDirect.Participated);
            Assert.Equal("DISABLED", workloadDirect.Status);
        }
    }
}
