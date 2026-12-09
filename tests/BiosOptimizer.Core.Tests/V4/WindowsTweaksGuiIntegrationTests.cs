#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.CLI.Adapters;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Detection;
using Microsoft.Win32;
using Xunit;
using UniversalEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class WindowsTweaksGuiIntegrationTests
    {
        private static string ResolveProfilesDir()
        {
            string? cur = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
            {
                string candidate = Path.Combine(cur, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Debloat.json")))
                    return candidate;
                cur = Directory.GetParent(cur)?.FullName;
            }
            return Path.Combine(AppContext.BaseDirectory, "profiles");
        }

        [Fact]
        public async Task RegistryIntelligence_IncludesWindowsTweaksGuiAdditions_WithSingleOwnerAndZeroDuplicates()
        {
            var regEngine = new RegistryTweakEngine(BackupManager.Instance);
            var plan = await regEngine.PlanRegistryTweakAsync();

            var ids = plan.Tweaks.Select(t => t.Id).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            string[] expectedNewIds =
            {
                "tweak.privacy.cloud_search",
                "tweak.privacy.web_search_policy",
                "tweak.privacy.cdp_platform",
                "tweak.privacy.linguistic_collection",
                "tweak.privacy.cloud_optimized_content",
                "tweak.privacy.dynamic_search_box",
                "tweak.ui.logon_acrylic_blur",
                "tweak.ui.dynamic_scrollbars",
                "tweak.ui.no_new_app_alert",
                "tweak.ui.edge_compose_inline",
                "tweak.config.restart_signon",
                "tweak.config.projection_to_pc"
            };

            foreach (string id in expectedNewIds)
            {
                Assert.Contains(id, ids);
                var item = plan.Tweaks.First(t => t.Id == id);
                string canonical = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{item.RootKey}\{item.SubKey}\{item.ValueName}");
                Assert.Equal("RegistryIntelligence", GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canonical));
            }

            // Cross-engine UniversalEligibilityEngine scan must expose zero ownership conflicts
            var uEngine = new UniversalEligibilityEngine(
                new ProfileRepository(ResolveProfilesDir()),
                new EnvironmentDetector(new List<IWorkloadDetector>()),
                new ActionRegistry(),
                BackupManager.Instance,
                new WindowsPackageManager(),
                new ProcessSnapshot());
            var regPlan = uEngine.EvaluateRegistryIntelligence();
            var allItems = regPlan.Items.Concat(regPlan.ExcludedItems).ToList();
            Assert.DoesNotContain(allItems, i =>
                i.Reason.Contains("Authoritative owner is", StringComparison.OrdinalIgnoreCase) ||
                i.Reason.Contains("Cross-page duplication", StringComparison.OrdinalIgnoreCase));
        }

        private sealed class PassthroughSafetyPolicy : ISafetyPolicy
        {
            public bool IsProtectedTarget(string targetName) => false;
        }

        private sealed class PassthroughVerifier : IVerificationEngine
        {
            public bool Verify(string actionId, object expectedState) => true;
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task RegistryIntelligence_RealWindows_ApplyAndRestore_DynamicScrollbars_PreservesOriginalState()
        {
            const string subKey = @"Control Panel\Accessibility";
            const string valueName = "DynamicScrollbars";

            object? originalVal = null;
            bool originallyExisted = false;
            using (var key = Registry.CurrentUser.OpenSubKey(subKey, false))
            {
                if (key != null)
                {
                    originalVal = key.GetValue(valueName, null);
                    originallyExisted = originalVal != null;
                }
            }

            var regEngine = new RegistryTweakEngine(BackupManager.Instance);
            try
            {
                var applyRes = await regEngine.ApplyRegistryTweaksAsync(new List<string> { "tweak.ui.dynamic_scrollbars" });
                Assert.True(applyRes.Success, applyRes.Message);

                using (var verifyKey = Registry.CurrentUser.OpenSubKey(subKey, false))
                {
                    Assert.NotNull(verifyKey);
                    Assert.Equal(0, Convert.ToInt32(verifyKey!.GetValue(valueName)));
                }

                if (applyRes.AppliedCount > 0)
                {
                    var restoreRes = await regEngine.RestoreRegistryTweaksAsync(new List<string> { "tweak.ui.dynamic_scrollbars" });
                    Assert.True(restoreRes.Success, restoreRes.Message);
                }
            }
            finally
            {
                using var restoreKey = Registry.CurrentUser.CreateSubKey(subKey, true);
                if (originallyExisted && originalVal != null)
                    restoreKey?.SetValue(valueName, originalVal, RegistryValueKind.DWord);
                else
                    restoreKey?.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }

        [Fact]
        public void Debloater_DailyUsePreservationGuard_ShieldsEssentialAppsAndCodecs()
        {
            string[] preservedTargets =
            {
                "Microsoft.WindowsCalculator",
                "Microsoft.Windows.Photos",
                "Microsoft.ScreenSketch",
                "Microsoft.ZuneMusic",
                "Microsoft.WindowsCamera",
                "Microsoft.MSPaint",
                "Microsoft.WindowsTerminal",
                "Microsoft.HEVCVideoExtension",
                "Microsoft.AV1VideoExtension",
                "SpotifyAB.SpotifyMusic"
            };

            var handler = new RemoveAppxPackageHandler(
                new WindowsPackageManager(),
                new PassthroughSafetyPolicy(),
                new PassthroughVerifier());
            var ctx = new EnvironmentContext();

            foreach (string target in preservedTargets)
            {
                Assert.True(DebloatBlocklistStore.IsDailyUsePreserved(target), $"Expected '{target}' to be preserved by Debloat Keep-Daily guard.");

                var entry = new OptimizationEntry
                {
                    Id = $"test.preserve.{target}",
                    DisplayName = target,
                    Category = "Bloatware",
                    Action = "RemoveAppxPackage",
                    Target = target,
                    Value = "Removed"
                };

                Assert.Equal(TargetState.Protected, handler.CheckAvailability(entry, ctx));
                var applyRes = handler.Apply(entry);
                Assert.True(applyRes.Status is ResultStatus.Protected or ResultStatus.Blocked);
            }
        }

        [Fact]
        public void DebloatCatalogJson_ExcludesAllDailyUseAppsAndHasUniqueValidAdditions()
        {
            string debloatPath = Path.Combine(ResolveProfilesDir(), "Debloat.json");
            Assert.True(File.Exists(debloatPath));

            using var doc = JsonDocument.Parse(File.ReadAllText(debloatPath));
            var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.True(entries.Count >= 115);

            var ids = entries.Select(e => e.GetProperty("id").GetString() ?? string.Empty).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            Assert.Contains("debloat.appx.microsoft_journal", ids);
            Assert.Contains("debloat.appx.shazam", ids);
            Assert.Contains("debloat.appx.winzip_universal", ids);

            foreach (var entry in entries)
            {
                string action = entry.GetProperty("action").GetString() ?? string.Empty;
                string target = entry.GetProperty("target").GetString() ?? string.Empty;
                if (action.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.False(DebloatBlocklistStore.IsDailyUsePreserved(target),
                        $"Debloat.json must not include preserved daily-use/codec package '{target}'.");
                }
            }
        }

        [Fact]
        public void PowerPlanEngine_IncludesUsb3LinkPowerManagement_AndEnforcesR14BatteryGuard()
        {
            Assert.Equal(new Guid("d4e98f31-5ffe-4ce1-be31-1b38b384c009"), PowerPlanEngine.GUID_USB_3_LINK_POWER_MGMT);

            var batteryDecision = BiosOptimizer.Core.V4.Power.PowerPlanEngine.EvaluatePowerPlanAdjustment(
                isLaptop: true,
                isOnBattery: true,
                userExplicitAggressiveMode: false);
            Assert.False(batteryDecision.AllowAggressivePlan);
        }
    }
}
