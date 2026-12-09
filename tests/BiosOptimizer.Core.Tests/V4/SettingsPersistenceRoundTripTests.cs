#nullable enable
using System;
using System.IO;
using System.Text.Json;
using BiosOptimizer.Core.Implementations.Automation;
using BiosOptimizer.Core.Implementations.Config;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Backend half of "every setting persists and reads back": every key the frontend sends as a
    /// backend-owned setting (SERVICE_KEYS) must be consumed by UnifiedSettingsStore.MergeAndSave, be written
    /// to disk (verified by re-reading the raw file, i.e. what a restart would load), and invalid values must
    /// be normalised to a safe default rather than persisted verbatim.
    /// Mock-free but file-backed; it never touches OS configuration.
    /// </summary>
    [Collection("UnifiedSettingsSerial")]
    public sealed class SettingsPersistenceRoundTripTests : IDisposable
    {
        private readonly UnifiedAppSettings _orig;
        private readonly AutoOptimizeConfig _origAuto;

        public SettingsPersistenceRoundTripTests()
        {
            _orig = UnifiedSettingsStore.LoadSafe();
            _origAuto = AutoOptimizeEngine.Instance.LoadConfig();
        }

        public void Dispose()
        {
            try { AutoOptimizeEngine.Instance.SaveConfig(_origAuto); } catch { }
            try { UnifiedSettingsStore.Save(_orig); } catch { }
        }

        private static UnifiedAppSettings Patch(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return UnifiedSettingsStore.MergeAndSave(doc.RootElement);
        }

        /// <summary>What a fresh process would load: parse the persisted file directly.</summary>
        private static UnifiedAppSettings ReadFromDisk()
        {
            string raw = File.ReadAllText(UnifiedSettingsStore.SettingsFilePath);
            var parsed = JsonSerializer.Deserialize<UnifiedAppSettings>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return UnifiedSettingsStore.Sanitize(parsed);
        }

        [Fact]
        public void EveryBackendOwnedBooleanSetting_PersistsBothDirections_AndSurvivesReloadFromDisk()
        {
            string[] boolKeys =
            {
                "autoBackup", "detailedLogs", "confirmMedium", "confirmHigh", "backgroundServiceEnabled",
                "adaptiveHardwareDetectionEnabled", "automaticScanEnabled", "automaticExecutionEnabled",
                "emulatorDebloaterSafeModeOnly", "emulatorAdvancedUninstallEnabled"
            };

            foreach (bool value in new[] { true, false })
            {
                foreach (string key in boolKeys)
                {
                    string v = value ? "true" : "false";
                    var saved = Patch("{\"" + key + "\": " + v + "}");
                    var disk = ReadFromDisk();
                    Assert.Equal(value, Get(saved, key));
                    Assert.True(value == Get(disk, key), $"'{key}'={value} was not persisted to disk");
                }
            }
        }

        private static bool Get(UnifiedAppSettings s, string key) => key switch
        {
            "autoBackup" => s.AutoBackup,
            "detailedLogs" => s.DetailedLogs,
            "confirmMedium" => s.ConfirmMedium,
            "confirmHigh" => s.ConfirmHigh,
            "backgroundServiceEnabled" => s.BackgroundServiceEnabled,
            "adaptiveHardwareDetectionEnabled" => s.AdaptiveHardwareDetectionEnabled,
            "automaticScanEnabled" => s.AutomaticScanEnabled,
            "automaticExecutionEnabled" => s.AutomaticExecutionEnabled,
            "emulatorDebloaterSafeModeOnly" => s.EmulatorDebloaterSafeModeOnly,
            "emulatorAdvancedUninstallEnabled" => s.EmulatorAdvancedUninstallEnabled,
            _ => throw new ArgumentException(key)
        };

        [Fact]
        public void EnumeratedSettings_PersistAllowedValues_AndNormaliseInvalidOnes()
        {
            // Allowed values persist verbatim (and from disk).
            Patch("""{"performanceMode":"high","monitorIntervalSec":5,"logRetentionDays":30}""");
            var disk = ReadFromDisk();
            Assert.Equal("high", disk.PerformanceMode);
            Assert.Equal(5, disk.MonitorIntervalSec);
            Assert.Equal(30, disk.LogRetentionDays);

            // Invalid values are never persisted verbatim: they fall back to the safe default.
            var bad = Patch("""{"performanceMode":"ludicrous","monitorIntervalSec":-4,"logRetentionDays":9999}""");
            var def = UnifiedAppSettings.CreateDefaults();
            Assert.Equal(def.PerformanceMode, bad.PerformanceMode);
            Assert.Equal(def.MonitorIntervalSec, bad.MonitorIntervalSec);
            Assert.Equal(def.LogRetentionDays, bad.LogRetentionDays);
            var diskBad = ReadFromDisk();
            Assert.Equal(def.PerformanceMode, diskBad.PerformanceMode);
            Assert.Equal(def.MonitorIntervalSec, diskBad.MonitorIntervalSec);
            Assert.Equal(def.LogRetentionDays, diskBad.LogRetentionDays);
        }

        [Fact]
        public void WrongTypedValues_AreIgnored_NotCoercedOrPersisted()
        {
            Patch("""{"autoBackup":true,"detailedLogs":false,"performanceMode":"balanced"}""");
            var before = ReadFromDisk();

            // Strings where booleans are expected, numbers where strings are expected, null, wrong shapes.
            Patch("""{"autoBackup":"yes","detailedLogs":1,"confirmHigh":null,"performanceMode":42,"policies":"on","aiFeatures":[1,2]}""");
            var after = ReadFromDisk();

            Assert.Equal(before.AutoBackup, after.AutoBackup);
            Assert.Equal(before.DetailedLogs, after.DetailedLogs);
            Assert.Equal(before.ConfirmHigh, after.ConfirmHigh);
            Assert.Equal(before.PerformanceMode, after.PerformanceMode);
            Assert.Equal(before.Policies.PowerPlan, after.Policies.PowerPlan);
            Assert.Equal(before.AiFeatures.Workload, after.AiFeatures.Workload);
        }

        [Fact]
        public void StartMinimizedAndTray_AreConsolidated_AndPersistTogether()
        {
            Patch("""{"startMinimized":true,"runInSystemTray":true}""");
            var on = ReadFromDisk();
            Assert.True(on.StartMinimized);
            Assert.True(on.RunInSystemTray);

            Patch("""{"startMinimized":false,"runInSystemTray":false}""");
            var off = ReadFromDisk();
            Assert.False(off.StartMinimized);
            Assert.False(off.RunInSystemTray);
        }

        [Fact]
        public void PartialPatch_NeverResetsUnrelatedSettings()
        {
            Patch("""{"autoBackup":false,"detailedLogs":true,"logRetentionDays":14,"performanceMode":"low"}""");
            Patch("""{"confirmMedium":false}""");
            var s = ReadFromDisk();
            Assert.False(s.AutoBackup);
            Assert.True(s.DetailedLogs);
            Assert.Equal(14, s.LogRetentionDays);
            Assert.Equal("low", s.PerformanceMode);
            Assert.False(s.ConfirmMedium);
        }

        [Fact]
        public void ConfigVersion_IsMonotonic_AcrossSaves()
        {
            int v1 = Patch("""{"autoBackup":true}""").ConfigVersion;
            int v2 = Patch("""{"autoBackup":false}""").ConfigVersion;
            Assert.True(v2 > v1);
            Assert.Equal(v2, ReadFromDisk().ConfigVersion);
        }
    }
}
