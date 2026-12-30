#nullable enable
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AIProcessKiller;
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
                AIProcessKillerEngine.Instance.SetMasterPaused(!active);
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
            AIProcessKillerEngine.Instance.SetEnabled(true);
            Assert.True(AIProcessKillerEngine.Instance.ConfigManager.IsEffectiveMonitoringEnabled());

            // Disable Master AI Optimization
            using var docMasterOff = JsonDocument.Parse("""{ "aiOptimizationEnabled": false }""");
            var masterOff = UnifiedSettingsStore.MergeAndSave(docMasterOff.RootElement);
            Assert.False(masterOff.AiOptimizationEnabled);
            // Saved user sub-preference must NEVER be wiped by master-disable
            Assert.True(masterOff.AiFeatures.ProcessKiller);
            Assert.True(masterOff.AiProcessKillerEnabled);

            var reconcileOff = await AiPolicyReconciler.ReconcileAsync(masterOff, managePowerPlan: false);
            Assert.True(reconcileOff.AllSucceeded);
            Assert.False(AIProcessKillerEngine.Instance.ConfigManager.IsEffectiveMonitoringEnabled());
            Assert.True(UnifiedSettingsStore.LoadSafe().AiFeatures.ProcessKiller);

            // Re-enable Master AI -> Process Killer resumes automatically because sub-toggle remained true
            using var docMasterOn = JsonDocument.Parse("""{ "aiOptimizationEnabled": true }""");
            var masterOn = UnifiedSettingsStore.MergeAndSave(docMasterOn.RootElement);
            var reconcileOn = await AiPolicyReconciler.ReconcileAsync(masterOn, managePowerPlan: false);
            Assert.True(reconcileOn.AllSucceeded);
            Assert.True(AIProcessKillerEngine.Instance.ConfigManager.IsEffectiveMonitoringEnabled());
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
                  "startMinimized": true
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
            Assert.True(recovered.StartMinimized);
            Assert.Equal(saved.ConfigVersion, recovered.ConfigVersion);
        }

        [Fact]
        public void ProcessKillerAutoStart_DefaultUpgradeAndMonitoringStates_AreTruthful()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_sync_pk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var defaults = UnifiedAppSettings.CreateDefaults();
                Assert.True(defaults.Policies.ProcessKillerAutoStart);

                var cfgMgr = new AIProcessConfigManager(Path.Combine(tempDir, "pk_cfg.json"), syncUnifiedSettings: true);
                var logger = new AIProcessOptimizationLogger(Path.Combine(tempDir, "pk_logs.jsonl"));
                var startupMgr = new AIProcessStartupManager(cfgMgr, logger);
                using var engine = new AIProcessKillerEngine(configManager: cfgMgr, logger: logger);

                Assert.False(startupMgr.ShouldStartMonitoringOnBoot(defaults, isLicenseActive: true));

                var gatedDefaults = UnifiedAppSettings.CreateDefaults();
                gatedDefaults.StartWithWindows = true;
                gatedDefaults.StartMinimized = true;
                Assert.True(startupMgr.ShouldStartMonitoringOnBoot(gatedDefaults, isLicenseActive: true));

                // Disabling processKillerAutoStart and StartMonitoringOnLogin blocks startup without wiping aiFeatures.processKiller
                cfgMgr.SetStartMonitoringOnLogin(false);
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
                Assert.False(startupMgr.ShouldStartMonitoringOnBoot(savedOff, isLicenseActive: true));

                // Master AI OFF pauses monitoring cleanly
                engine.SetMasterPaused(true);
                var stPaused = engine.GetStatusSnapshot();
                Assert.False(stPaused.IsMonitoring);
                Assert.True(stPaused.IsPausedByMaster);
                Assert.Equal("PausedByMaster", stPaused.MonitoringState);

                // AI Master OFF must block startup eligibility while keeping saved policies.processKillerAutoStart intact
                using var docMasterOff = JsonDocument.Parse("""
                    {
                      "aiOptimizationEnabled": false,
                      "policies": { "processKillerAutoStart": true }
                    }
                    """);
                var masterOff = UnifiedSettingsStore.MergeAndSave(docMasterOff.RootElement);
                Assert.True(masterOff.Policies.ProcessKillerAutoStart);
                Assert.False(startupMgr.ShouldStartMonitoringOnBoot(masterOff, isLicenseActive: true));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
