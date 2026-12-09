#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class SettingsCanonicalSyncTests : IDisposable
    {
        private readonly UnifiedAppSettings _origSettings;
        private readonly AutoOptimizeConfig _origAutoCfg;

        public SettingsCanonicalSyncTests()
        {
            _origSettings = UnifiedSettingsStore.LoadSafe();
            _origAutoCfg = AutoOptimizeEngine.Instance.LoadConfig();
        }

        public void Dispose()
        {
            try { AutoOptimizeEngine.Instance.SaveConfig(_origAutoCfg); } catch { }
            try { UnifiedSettingsStore.Save(_origSettings); } catch { }
            try
            {
                bool active = _origSettings.AiOptimizationEnabled && _origSettings.AiFeatures.ProcessKiller;
                AdaptiveProcessManager.Instance.SetRuntimePausedByMaster(!active);
            }
            catch { }
        }

        [Fact]
        public void UnifiedSettings_AiFeatures_PersistAndSyncProcessKillerAcrossFields()
        {
            using var docOff = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": false, "powerPlan": false, "workload": true }
                }
                """);
            var savedOff = UnifiedSettingsStore.MergeAndSave(docOff.RootElement);
            Assert.False(savedOff.AiFeatures.ProcessKiller);
            Assert.False(savedOff.AiFeatures.PowerPlan);
            Assert.True(savedOff.AiFeatures.Workload);
            Assert.False(savedOff.AiProcessKillerEnabled);
            Assert.False(savedOff.Policies.ProcessKiller);

            // Simulate service restart reload from disk
            var reloaded = UnifiedSettingsStore.LoadSafe();
            Assert.False(reloaded.AiFeatures.ProcessKiller);
            Assert.False(reloaded.AiFeatures.PowerPlan);
            Assert.True(reloaded.AiFeatures.Workload);
            Assert.Equal(savedOff.ConfigVersion, reloaded.ConfigVersion);

            using var docOn = JsonDocument.Parse("""
                {
                  "aiFeatures": { "processKiller": true, "powerPlan": true, "workload": true }
                }
                """);
            var savedOn = UnifiedSettingsStore.MergeAndSave(docOn.RootElement);
            Assert.True(savedOn.AiFeatures.ProcessKiller);
            Assert.True(savedOn.AiProcessKillerEnabled);
            Assert.True(savedOn.Policies.ProcessKiller);
        }

        [Fact]
        public async Task AiMasterDisable_PausesRuntimeWithoutWipingSavedSubFeatures()
        {
            using var docInit = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": true, "powerPlan": false, "workload": false },
                  "policies": { "powerPlan": true, "workload": true }
                }
                """);
            UnifiedSettingsStore.MergeAndSave(docInit.RootElement);
            AdaptiveProcessManager.Instance.SetEnabled(true);
            Assert.True(AdaptiveProcessManager.Instance.IsEnabled);

            // Disable Master AI Optimization
            using var docMasterOff = JsonDocument.Parse("""{ "aiOptimizationEnabled": false }""");
            var masterOff = UnifiedSettingsStore.MergeAndSave(docMasterOff.RootElement);
            Assert.False(masterOff.AiOptimizationEnabled);
            // Saved user sub-preference must NEVER be wiped by master-disable
            Assert.True(masterOff.AiFeatures.ProcessKiller);
            Assert.True(masterOff.AiProcessKillerEnabled);

            var reconcileOff = await AiPolicyReconciler.ReconcileAsync(masterOff, managePowerPlan: false);
            Assert.True(reconcileOff.AllSucceeded);
            Assert.False(AdaptiveProcessManager.Instance.IsEnabled);
            Assert.True(UnifiedSettingsStore.LoadSafe().AiFeatures.ProcessKiller);

            // Re-enable Master AI -> Process Killer resumes automatically because sub-toggle remained true
            using var docMasterOn = JsonDocument.Parse("""{ "aiOptimizationEnabled": true }""");
            var masterOn = UnifiedSettingsStore.MergeAndSave(docMasterOn.RootElement);
            var reconcileOn = await AiPolicyReconciler.ReconcileAsync(masterOn, managePowerPlan: false);
            Assert.True(reconcileOn.AllSucceeded);
            Assert.True(AdaptiveProcessManager.Instance.IsEnabled);
        }

        [Fact]
        public void AutoOptimize_BidirectionalSync_DisableIsNeverResurrectedByPoliciesAutoOptimize()
        {
            // Enable from Settings with restart resumption policy true
            using var docEnable = JsonDocument.Parse("""
                {
                  "autoOptimizationEnabled": true,
                  "monitoringInterval": 45,
                  "policies": { "autoOptimize": true }
                }
                """);
            var enabled = UnifiedSettingsStore.MergeAndSave(docEnable.RootElement);
            Assert.True(enabled.AutoOptimizationEnabled);
            Assert.True(enabled.Policies.AutoOptimize);
            Assert.True(AutoOptimizeEngine.Instance.LoadConfig().Enabled);
            Assert.NotNull(AutoOptimizeEngine.Instance.GetStateSnapshot().NextRunUtc);

            // Disable from Settings while policies.autoOptimize remains true
            using var docDisable = JsonDocument.Parse("""{ "autoOptimizationEnabled": false }""");
            var disabled = UnifiedSettingsStore.MergeAndSave(docDisable.RootElement);
            Assert.False(disabled.AutoOptimizationEnabled);
            Assert.False(AutoOptimizeEngine.Instance.LoadConfig().Enabled);
            Assert.Null(AutoOptimizeEngine.Instance.GetStateSnapshot().NextRunUtc);

            // Enable and then Disable from AutoOptimizeEngine (page-side canonical save)
            var baseCfg = AutoOptimizeEngine.Instance.LoadConfig();
            baseCfg.Enabled = true;
            baseCfg.IntervalMin = 15;
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(baseCfg);
            Assert.True(UnifiedSettingsStore.LoadSafe().AutoOptimizationEnabled);
            Assert.NotNull(AutoOptimizeEngine.Instance.GetStateSnapshot().NextRunUtc);

            // Saving unrelated settings (even with stale monitoringInterval=30) must NOT clobber 15 min AutoOptimize schedule
            using var docUnrelated = JsonDocument.Parse("""{ "detailedLogs": true, "monitoringInterval": 30 }""");
            UnifiedSettingsStore.MergeAndSave(docUnrelated.RootElement);
            Assert.Equal(15, AutoOptimizeEngine.Instance.LoadConfig().IntervalMin);

            baseCfg.Enabled = false;
            AutoOptimizeEngine.Instance.SaveConfigAndSyncUnifiedSettings(baseCfg);
            Assert.False(UnifiedSettingsStore.LoadSafe().AutoOptimizationEnabled);
            Assert.Null(AutoOptimizeEngine.Instance.GetStateSnapshot().NextRunUtc);
        }

        [Fact]
        public void SettingsPersistence_ServiceRestartRecovery_PreservesSafetyDiagnosticsAndTelemetrySettings()
        {
            using var doc = JsonDocument.Parse("""
                {
                  "monitorIntervalSec": 5,
                  "performanceMode": "balanced",
                  "detailedLogs": true,
                  "logRetentionDays": 14,
                  "emulatorDebloaterSafeModeOnly": false,
                  "emulatorAdvancedUninstallEnabled": true,
                  "automaticScanEnabled": false
                }
                """);
            var saved = UnifiedSettingsStore.MergeAndSave(doc.RootElement);

            // Simulate process/service reload
            var recovered = UnifiedSettingsStore.LoadSafe();
            Assert.Equal(5, recovered.MonitorIntervalSec);
            Assert.Equal("balanced", recovered.PerformanceMode);
            Assert.True(recovered.DetailedLogs);
            Assert.Equal(14, recovered.LogRetentionDays);
            Assert.False(recovered.EmulatorDebloaterSafeModeOnly);
            Assert.True(recovered.EmulatorAdvancedUninstallEnabled);
            Assert.False(recovered.AutomaticScanEnabled);
            Assert.Equal(saved.ConfigVersion, recovered.ConfigVersion);
        }

        [Fact]
        public void ProcessKillerAutoStart_DefaultUpgradeAndWorkerStates_AreTruthful()
        {
            // New / upgraded config without processKillerAutoStart defaults to true
            var defaults = UnifiedAppSettings.CreateDefaults();
            Assert.True(defaults.Policies.ProcessKillerAutoStart);
            Assert.True(AdaptiveProcessManager.IsStartupEligible(defaults));

            // Disabling processKillerAutoStart persists and marks startup ineligible without wiping aiFeatures.processKiller
            using var docOff = JsonDocument.Parse("""
                {
                  "aiOptimizationEnabled": true,
                  "aiFeatures": { "processKiller": true },
                  "policies": { "processKillerAutoStart": false }
                }
                """);
            var savedOff = UnifiedSettingsStore.MergeAndSave(docOff.RootElement);
            Assert.False(savedOff.Policies.ProcessKillerAutoStart);
            Assert.True(savedOff.AiFeatures.ProcessKiller);
            Assert.False(AdaptiveProcessManager.IsStartupEligible(savedOff));

            // Even if config IsEnabled was toggled, worker state MUST NOT falsely claim Running until worker actually initializes
            var mgr = new AdaptiveProcessManager();
            mgr.MarkWorkerStopped("Standing by (Auto-start at sign-in disabled)");
            var stDisabled = mgr.GetStatus();
            Assert.False(stDisabled.IsBackgroundEngineRunning);
            Assert.Equal("Disabled", stDisabled.WorkerState);
            Assert.Equal("Disabled", stDisabled.StartupStatusLabel);

            // Re-enable startup policy -> "StartupEnabled" (not "Running"!) until worker initializes
            using var docOn = JsonDocument.Parse("""{ "policies": { "processKillerAutoStart": true } }""");
            UnifiedSettingsStore.MergeAndSave(docOn.RootElement);
            var stArmed = mgr.GetStatus();
            Assert.False(stArmed.IsBackgroundEngineRunning);
            Assert.Equal("StartupEnabled", stArmed.WorkerState);
            Assert.Equal("Startup Enabled", stArmed.StartupStatusLabel);

            // Transition Starting -> Running -> StartupFailed -> Master OFF Disabled
            mgr.MarkWorkerStarting("WindowsSession:SessionLogon");
            var stStarting = mgr.GetStatus();
            Assert.False(stStarting.IsBackgroundEngineRunning);
            Assert.Equal("Starting", stStarting.WorkerState);
            Assert.Equal("Starting", stStarting.StartupStatusLabel);

            mgr.MarkWorkerRunning("WindowsSession:SessionLogon");
            var stRunning = mgr.GetStatus();
            Assert.True(stRunning.IsBackgroundEngineRunning);
            Assert.True(stRunning.InitialDiscoveryCompleted);
            Assert.Equal("Running", stRunning.WorkerState);
            Assert.Equal("Running", stRunning.StartupStatusLabel);
            Assert.Equal("WindowsSession:SessionLogon", stRunning.LastStartupTrigger);

            mgr.MarkWorkerStartupFailed("Simulated discovery exception");
            var stFailed = mgr.GetStatus();
            Assert.False(stFailed.IsBackgroundEngineRunning);
            Assert.Equal("StartupFailed", stFailed.WorkerState);
            Assert.Equal("Startup Failed", stFailed.StartupStatusLabel);

            // AI Master OFF must block startup eligibility while keeping saved policies.processKillerAutoStart intact
            using var docMasterOff = JsonDocument.Parse("""{ "aiOptimizationEnabled": false }""");
            var masterOff = UnifiedSettingsStore.MergeAndSave(docMasterOff.RootElement);
            Assert.True(masterOff.Policies.ProcessKillerAutoStart);
            Assert.False(AdaptiveProcessManager.IsStartupEligible(masterOff));
        }
    }
}
