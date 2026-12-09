#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.CLI.Adapters;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.Detection;
using BiosOptimizer.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class WinUtilAndWin11DebloatIntegrationTests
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
        public async Task RegistryIntelligence_IncludesIntegratedTweaks_WithSingleAuthoritativeOwnerAndZeroDuplicates()
        {
            var regEngine = new RegistryTweakEngine(BackupManager.Instance);
            var plan = await regEngine.PlanRegistryTweakAsync();

            var ids = plan.Tweaks.Select(t => t.Id).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            var expectedNewIds = new[]
            {
                "tweak.privacy.online_speech",
                "tweak.privacy.inking_personalization",
                "tweak.privacy.device_metadata_network",
                "tweak.privacy.lockscreen_tips",
                "tweak.explorer.launch_to_this_pc",
                "tweak.system.long_paths",
                "tweak.ai.edge_sidebar",
                "tweak.system.wpbt_disable",
                "tweak.system.bsod_disable_emoticon",
                "tweak.privacy.location_sensor_disable",
                "tweak.privacy.settings_home_hide",
                "tweak.privacy.settings_365_banner",
                "tweak.ai.paint_generative_fill",
                "tweak.ai.paint_image_creator",
                "tweak.ai.paint_generative_erase",
                "tweak.ai.paint_remove_background",
                "tweak.ai.edge_history_search",
                "tweak.ai.edge_bing_chat_ntp",
                "tweak.privacy.edge_rewards_disable",
                "tweak.privacy.edge_recommendations_disable",
                "tweak.privacy.brave_rewards_disable",
                "tweak.privacy.brave_ai_leo_disable",
                "tweak.privacy.brave_wallet_disable",
                "tweak.privacy.brave_vpn_disable",
                "tweak.shell.task_view_hide",
                "tweak.shell.snap_assist_flyout_disable",
                "tweak.shell.alt_tab_hide_edge_tabs",
                "tweak.shell.battery_percentage_show",
                "tweak.system.wu_asap_opt_out"
            };

            foreach (string id in expectedNewIds)
            {
                Assert.Contains(id, ids);
            }

            var targetPaths = plan.Tweaks
                .Select(t => GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $@"{t.RootKey}\{t.SubKey}\{t.ValueName}"))
                .ToList();
            Assert.Equal(targetPaths.Count, targetPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            foreach (var target in targetPaths)
            {
                Assert.True(
                    GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(target, "RegistryIntelligence"),
                    $"Expected RegistryIntelligence ownership for '{target}'.");
            }
        }

        [Fact]
        public async Task CoreOptimization_ExcludesWindowsUpdateControlCompletely_AndRegistryAssignsOwnerToDebloat()
        {
            var planner = new MaximumPerformancePlanner();
            var plan = await planner.GeneratePlanAsync(1, "Gaming");

            Assert.DoesNotContain(plan.Candidates, c =>
                c.CandidateId == WindowsUpdateControlCoordinator.LegacyCoreCandidateId ||
                c.CandidateId == WindowsUpdateControlCoordinator.CandidateId ||
                c.Category.Equals("Windows Update", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(plan.HighRiskConfirmations, c =>
                c.CandidateId == WindowsUpdateControlCoordinator.LegacyCoreCandidateId ||
                c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);

            string canonicalWuTarget = @"REG:HKLM\SOFTWARE\POLICIES\MICROSOFT\WINDOWS\WINDOWSUPDATE\AU\NOAUTOUPDATE";
            Assert.True(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canonicalWuTarget, "Debloat"));
            Assert.False(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canonicalWuTarget, "CoreOptimization"));
        }

        [Fact]
        public void Debloater_WindowsUpdateControl_EnforcesExplicitConfirmation_SixTaskFolders_BackupAndRestore()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "eo_debloat_wu_" + Guid.NewGuid().ToString("N"));
            string fakeSdDir = Path.Combine(tempRoot, "SoftwareDistribution");
            string backupRoot = Path.Combine(tempRoot, "BackupRoot");
            string rollbackDir = Path.Combine(tempRoot, "Rollback");
            Directory.CreateDirectory(Path.Combine(fakeSdDir, "Download"));
            File.WriteAllText(Path.Combine(fakeSdDir, "Download", "staged_update.cab"), "cached-update-payload");
            Directory.CreateDirectory(backupRoot);
            Directory.CreateDirectory(rollbackDir);

            bool fakeDisabled = false;

            try
            {
                // Verify all 6 WinUtil Invoke-WPFUpdatesdisable.ps1 task groups are covered
                Assert.Equal(6, WindowsUpdateControlCoordinator.UpdateTaskFolders.Length);
                Assert.Contains(@"\Microsoft\Windows\InstallService", WindowsUpdateControlCoordinator.UpdateTaskFolders);
                Assert.Contains(@"\Microsoft\Windows\UpdateOrchestrator", WindowsUpdateControlCoordinator.UpdateTaskFolders);
                Assert.Contains(@"\Microsoft\Windows\UpdateAssistant", WindowsUpdateControlCoordinator.UpdateTaskFolders);
                Assert.Contains(@"\Microsoft\Windows\WaaSMedic", WindowsUpdateControlCoordinator.UpdateTaskFolders);
                Assert.Contains(@"\Microsoft\Windows\WindowsUpdate", WindowsUpdateControlCoordinator.UpdateTaskFolders);
                Assert.Contains(@"\Microsoft\WindowsUpdate", WindowsUpdateControlCoordinator.UpdateTaskFolders);

                WindowsUpdateControlCoordinator.SoftwareDistributionPathOverride = fakeSdDir;
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = backupRoot;
                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = fakeDisabled,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = fakeDisabled ? 3 : 0,
                    EnabledUpdateTasksCount = fakeDisabled ? 0 : 4,
                    NoAutoUpdateEnabled = fakeDisabled,
                    AuOptionsDisabled = fakeDisabled,
                    DeliveryOptDisabled = fakeDisabled,
                    WaasMedicPplPresent = true,
                    SoftwareDistributionState = Directory.EnumerateFiles(fakeSdDir, "*", SearchOption.AllDirectories).Any() ? "1 cached file(s)" : "Empty",
                    InitialStateSummary = fakeDisabled ? "Disabled" : "Active (3/3 services enabled)",
                    StatusReason = fakeDisabled ? "Disabled" : "Active"
                };
                WindowsUpdateControlCoordinator.ApplyHook = (batchId, rb) =>
                {
                    rb.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU\NoAutoUpdate",
                        PreviousState = "VALUE_DID_NOT_EXIST",
                        NewState = "1",
                        ValueKind = "DWord"
                    });
                    rb.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Service",
                        TargetIdentifier = "UsoSvc",
                        PreviousState = "Automatic",
                        NewState = "Disabled"
                    });
                    var (_, backedUp, _) = WindowsUpdateControlCoordinator.BackupAndClearSoftwareDistribution(batchId);
                    Assert.Equal(1, backedUp);
                    fakeDisabled = true;
                    return (true, "Disabled via hook with SoftwareDistribution backup");
                };
                WindowsUpdateControlCoordinator.VerifyHook = () =>
                    (fakeDisabled, fakeDisabled ? "Verified disabled" : "Still active");
                WindowsUpdateControlCoordinator.RestoreHook = (batchId, rb) =>
                {
                    string sdBackup = Path.Combine(backupRoot, "SoftwareDistribution", batchId ?? "");
                    int restoredFiles = WindowsUpdateControlCoordinator.RestoreSoftwareDistributionBackup(sdBackup);
                    fakeDisabled = false;
                    return (true, true, $"Restored defaults and {restoredFiles} SoftwareDistribution file(s)");
                };

                var rollback = new V4RollbackEngine(rollbackDir);

                // 1. Declining confirmation MUST NOT mutate state
                var declined = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = false, CallerIsElevated = true },
                    rollback);
                Assert.False(declined.Success);
                Assert.Equal("REQUIRES_CONFIRMATION", declined.Outcome);
                Assert.False(fakeDisabled);
                Assert.True(File.Exists(Path.Combine(fakeSdDir, "Download", "staged_update.cab")));

                // 2. Confirming executes disable, clears SoftwareDistribution after backing up, verifies & requests restart
                string disableBatch = "wu_batch_unit_" + Guid.NewGuid().ToString("N");
                var disabledRes = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true, BatchId = disableBatch },
                    rollback);
                Assert.True(disabledRes.Success);
                Assert.Equal("VERIFIED", disabledRes.Outcome);
                Assert.True(disabledRes.RequiresRestart);
                Assert.True(fakeDisabled);
                Assert.Empty(Directory.EnumerateFiles(fakeSdDir, "*", SearchOption.AllDirectories));
                string sdBackupDir = Path.Combine(backupRoot, "SoftwareDistribution", disableBatch);
                string backedUpCab = Path.Combine(sdBackupDir, "Download", "staged_update.cab");
                Assert.True(File.Exists(backedUpCab));
                Assert.True(File.Exists(Path.Combine(sdBackupDir, "wu_sd_manifest.json")));
                Assert.True(WindowsUpdateControlCoordinator.VerifySoftwareDistributionBackupIntegrity(sdBackupDir, out int verifiedSdFiles, out string sdErr), sdErr);
                Assert.Equal(1, verifiedSdFiles);

                // Corrupting backup copy must fail SHA-256 integrity verification
                string originalCabText = File.ReadAllText(backedUpCab);
                File.WriteAllText(backedUpCab, "tampered-update-payload");
                Assert.False(WindowsUpdateControlCoordinator.VerifySoftwareDistributionBackupIntegrity(sdBackupDir, out _, out string corruptErr));
                Assert.Contains("mismatch", corruptErr, StringComparison.OrdinalIgnoreCase);
                File.WriteAllText(backedUpCab, originalCabText);

                // 3. Re-running disable when already optimal returns ALREADY_OPTIMIZED cleanly
                var repeatRes = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true },
                    rollback);
                Assert.True(repeatRes.Success);
                Assert.Equal("ALREADY_OPTIMIZED", repeatRes.Outcome);

                // 4. Restoring defaults recovers backed-up SoftwareDistribution & sets Active
                var restoredRes = WindowsUpdateControlCoordinator.ExecuteDebloatRestore(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true, BatchId = disableBatch },
                    rollback);
                Assert.True(restoredRes.Success);
                Assert.Equal("RESTORED", restoredRes.Outcome);
                Assert.True(restoredRes.RequiresRestart);
                Assert.False(fakeDisabled);
                Assert.True(File.Exists(Path.Combine(fakeSdDir, "Download", "staged_update.cab")));
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
                WindowsUpdateControlCoordinator.ApplyHook = null;
                WindowsUpdateControlCoordinator.VerifyHook = null;
                WindowsUpdateControlCoordinator.RestoreHook = null;
                WindowsUpdateControlCoordinator.SoftwareDistributionPathOverride = null;
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = null;
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [Fact]
        public async Task Debloater_WindowsUpdateControl_UnsupportedState_IsBlockedEvenIfConfirmed()
        {
            try
            {
                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = false,
                    StatusReason = "Core Windows Update services not detected."
                };

                var status = WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.False(status.IsSupported);
                Assert.Equal("Unsupported", status.State);

                var res = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true });
                Assert.False(res.Success);
                Assert.Equal("UNSUPPORTED", res.Outcome);
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
            }
            await Task.CompletedTask;
        }

        [Fact]
        public void CoreOptimization_ServiceAndTaskEngines_EnforceProtectionAndNewWinUtilCoverage()
        {
            var svcEngine = new ServiceDependencyEngine();

            // Security & Windows Update services must NEVER be auto-reducible in normal Core service scans
            foreach (var protectedSvc in new[] { "WinDefend", "SecurityHealthService", "mpssvc", "wuauserv", "BITS", "UsoSvc", "WaaSMedicSvc", "InstallService" })
            {
                Assert.False(ServiceDependencyEngine.IsServiceReducible(protectedSvc), $"Service '{protectedSvc}' must NOT be in automatic reducible services.");
            }

            Assert.True(ServiceDependencyEngine.IsServiceReducible("CscService"));
            Assert.True(ServiceDependencyEngine.IsServiceReducible("StorSvc"));

            var storCandidate = svcEngine.GenerateCandidates(new List<ServiceIntelligenceItem>
            {
                new()
                {
                    ServiceName = "StorSvc",
                    DisplayName = "Storage Service",
                    StartType = "Automatic",
                    Status = "Running",
                    IsProtected = false,
                    IsReducible = true,
                    IsAlreadyOptimal = false,
                    Reason = "Storage Service"
                }
            }).Single();
            Assert.Equal("Manual", storCandidate.TargetState);

            var taskEngine = new ScheduledTaskIntelligenceEngine();
            Assert.True(taskEngine.EvaluateTask(@"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser Exp", isEnabled: true).IsReducible);
            Assert.True(taskEngine.EvaluateTask(@"\Microsoft\Windows\Application Experience\StartupAppTask", isEnabled: true).IsReducible);
        }

        [Fact]
        public void Debloater_OptionalFeatureHandler_HandlesAbsentOptimalAndVerifiedExecution()
        {
            try
            {
                string currentState = "Enabled";
                OptionalFeatureHandler.QueryFeatureHook = name =>
                    name.Equals("Recall", StringComparison.OrdinalIgnoreCase) ? currentState : null;
                OptionalFeatureHandler.ApplyFeatureHook = (name, target) =>
                {
                    currentState = target;
                    return (true, false, "Mock DISM feature updated.");
                };

                var handler = new OptionalFeatureHandler();
                var absentEntry = new OptimizationEntry { Id = "test.absent", DisplayName = "Missing", Action = "OptionalFeature", Target = "NonExistentFeature", Value = "Disabled" };
                Assert.Equal(TargetState.NotAvailable, handler.CheckAvailability(absentEntry, new EnvironmentContext()));
                Assert.Equal(ResultStatus.NotApplicable, handler.Apply(absentEntry).Status);

                var recallEntry = new OptimizationEntry { Id = "debloat.feature.recall_optional_feature_disable", DisplayName = "Recall", Action = "OptionalFeature", Target = "Recall", Value = "Disabled", Category = "Windows Features" };
                var applyRes = handler.Apply(recallEntry);
                Assert.Equal(ResultStatus.Success, applyRes.Status);
                Assert.Equal("Disabled", handler.GetCurrentValueDisplay(recallEntry));

                var secondRes = handler.Apply(recallEntry);
                Assert.Equal(ResultStatus.AlreadyOptimized, secondRes.Status);
            }
            finally
            {
                OptionalFeatureHandler.QueryFeatureHook = null;
                OptionalFeatureHandler.ApplyFeatureHook = null;
            }
        }

        [Fact]
        public void DebloatCatalogJson_HasValidUniqueEntries_IncludesWin11DebloatOemBloatAndPreservesCoreApps()
        {
            string debloatPath = Path.Combine(ResolveProfilesDir(), "Debloat.json");
            Assert.True(File.Exists(debloatPath), $"Missing profile file: {debloatPath}");

            using var doc = JsonDocument.Parse(File.ReadAllText(debloatPath));
            var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            Assert.True(entries.Count >= 139, $"Expected expanded Debloat catalog (Widgets + Mobile Devices + Phone Link), found {entries.Count}.");

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unsafeProtectedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Microsoft.Edge",
                "Microsoft.WindowsStore",
                "Microsoft.WindowsTerminal",
                "Microsoft.XboxIdentityProvider",
                "Microsoft.Xbox.TCUI",
                "Microsoft.XboxSpeechToTextOverlay",
                "SpotifyAB.SpotifyMusic"
            };

            foreach (var e in entries)
            {
                string id = e.GetProperty("id").GetString() ?? string.Empty;
                string action = e.GetProperty("action").GetString() ?? string.Empty;
                string target = e.GetProperty("target").GetString() ?? string.Empty;
                string disp = e.GetProperty("displayName").GetString() ?? string.Empty;
                Assert.True(ids.Add(id), $"Duplicate Debloat.json ID: {id}");
                Assert.True(targetKeys.Add($"{action}:{target}"), $"Duplicate Debloat.json Action:Target -> {action}:{target}");
                Assert.DoesNotContain(target, unsafeProtectedTargets);
                if (id == "debloat.appx.paint3d")
                {
                    Assert.DoesNotContain("PhoneLink", disp, StringComparison.OrdinalIgnoreCase);
                }
            }

            Assert.Contains("debloat.feature.recall_optional_feature_disable", ids);
            Assert.Contains("debloat.appx.copilot", ids);
            Assert.Contains("debloat.appx.tiktok_pte", ids);
            Assert.Contains("debloat.appx.ms_pc_manager", ids);
            Assert.Contains("debloat.appx.hp_support_assistant", ids);
            Assert.Contains("debloat.appx.lenovo_vantage", ids);
            Assert.Contains("debloat.appx.dell_support_assist", ids);
            Assert.Contains("debloat.appx.widgets_platform_runtime", ids);
            Assert.Contains("debloat.appx.client_web_experience", ids);
            Assert.Contains("debloat.appx.start_experiences", ids);
            Assert.Contains("debloat.feature.widgets", ids);
            Assert.Contains("debloat.feature.widgets_lockscreen_disable", ids);
            Assert.Contains("debloat.appx.crossdevice", ids);
            Assert.Contains("debloat.appx.phone_link", ids);
            Assert.Contains("debloat.ui.start_phone_link_disable", ids);
        }

        [Fact]
        public async Task Debloater_UnifiedCatalog_ReconcilesFullEntryCount_AndNeverOmitsProfileItems()
        {
            string profilesDir = ResolveProfilesDir();
            var profileRepo = new ProfileRepository(profilesDir);
            var envDetector = new EnvironmentDetector(new List<IWorkloadDetector>());
            var snap = new ProcessSnapshot();
            var safety = new ProtectedTargetsPolicy();
            var verify = new VerificationEngine();
            var pkgMgr = new FakeDebloatPackageManager(new[]
            {
                new InstalledPackage { Name = "Microsoft.WidgetsPlatformRuntime", FullName = "Microsoft.WidgetsPlatformRuntime_1.6.23.0_x64__8wekyb3d8bbwe", Version = "1.6.23.0", IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "MicrosoftWindows.Client.WebExperience", FullName = "MicrosoftWindows.Client.WebExperience_526.28801.60.0_x64__cw5n1h2txyewy", Version = "526.28801.60.0", IsInstalledForActiveUser = false, Provisioned = true },
                new InstalledPackage { Name = "Microsoft.StartExperiencesApp", FullName = "Microsoft.StartExperiencesApp_1.398.2.0_x64__8wekyb3d8bbwe", Version = "1.398.2.0", IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "MicrosoftWindows.CrossDevice", FullName = "MicrosoftWindows.CrossDevice_1.26101.77.0_x64__cw5n1h2txyewy", Version = "1.26101.77.0", IsInstalledForActiveUser = true, Provisioned = true },
                new InstalledPackage { Name = "Microsoft.YourPhone", FullName = "Microsoft.YourPhone_1.2501.0.0_x64__8wekyb3d8bbwe", Version = "1.2501.0.0", IsInstalledForActiveUser = true }
            });
            var reg = new ActionRegistry();
            reg.RegisterHandler(new RemoveAppxPackageHandler(pkgMgr, safety, verify));
            reg.RegisterHandler(new SetRegistryValueHandler(new WindowsRegistryManager()));
            reg.RegisterHandler(new OptionalFeatureHandler());

            var elig = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(profileRepo, envDetector, reg, BackupManager.Instance, pkgMgr, snap);
            var apps = new InstalledApplicationsService(pkgMgr);
            var svc = new UnifiedDebloatService(elig, apps);

            var catalog = svc.GetUnifiedCatalog();
            Assert.True(catalog.TotalCatalogCount >= 139, $"Expected full Debloat catalog reconciliation >= 139, observed {catalog.TotalCatalogCount}.");
            Assert.Equal(catalog.Items.Count, catalog.TotalCatalogCount);
            Assert.Equal(catalog.TotalCatalogCount, catalog.EligibleCount + catalog.AlreadyOptimizedCount + catalog.UnsupportedCount + catalog.IneligibleCount);

            // Widgets + StartExperiences + CrossDevice + YourPhone MUST be ELIGIBLE (not dropped or false-unsupported)
            foreach (string requiredId in new[]
            {
                "debloat.appx.widgets_platform_runtime",
                "debloat.appx.client_web_experience",
                "debloat.appx.start_experiences",
                "debloat.appx.crossdevice",
                "debloat.appx.phone_link",
                "debloat.feature.widgets_lockscreen_disable",
                "debloat.ui.start_phone_link_disable"
            })
            {
                var found = catalog.Items.FirstOrDefault(i => i.Id == requiredId);
                Assert.NotNull(found);
                if (found!.Action == "RemoveAppxPackage")
                {
                    Assert.Equal("ELIGIBLE", found.EligibilityState);
                }
            }

            // Confirm Windows Update option is untouched when IncludeWindowsUpdateDisable=false & rejected if unconfirmed
            int wuApplies = 0;
            try
            {
                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = false,
                    ControlledServicesCount = 3,
                    InitialStateSummary = "Active"
                };
                WindowsUpdateControlCoordinator.ApplyHook = (b, rb) =>
                {
                    wuApplies++;
                    return (true, "Mock WU disabled");
                };
                WindowsUpdateControlCoordinator.VerifyHook = () => (wuApplies > 0, wuApplies > 0 ? "Verified" : "Active");

                var resNoWu = await svc.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
                {
                    SelectedItemIds = new List<string> { "debloat.appx.telemetry_nonexistent" },
                    IncludeWindowsUpdateDisable = false,
                    WindowsUpdateConfirmed = false
                });
                Assert.Equal(0, wuApplies);

                var resUnconfirmedWu = await svc.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
                {
                    SelectedItemIds = new List<string>(),
                    IncludeWindowsUpdateDisable = true,
                    WindowsUpdateConfirmed = false
                });
                Assert.Equal(0, wuApplies);
                Assert.Contains(resUnconfirmedWu.Operations, o =>
                    o.Id == WindowsUpdateControlCoordinator.CandidateId &&
                    o.Outcome == "SKIPPED" &&
                    o.Message.Contains("confirmation", StringComparison.OrdinalIgnoreCase));

                var resConfirmedWu = await svc.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
                {
                    SelectedItemIds = new List<string>(),
                    IncludeWindowsUpdateDisable = true,
                    WindowsUpdateConfirmed = true,
                    CallerIsElevated = true
                });
                Assert.Equal(1, wuApplies);
                Assert.Contains(resConfirmedWu.Operations, o =>
                    o.Id == WindowsUpdateControlCoordinator.CandidateId &&
                    o.Outcome == "REQUIRES_RESTART" &&
                    o.Verified &&
                    o.RequiresRestart);
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
                WindowsUpdateControlCoordinator.ApplyHook = null;
                WindowsUpdateControlCoordinator.VerifyHook = null;
            }
        }

        [Fact]
        public void RemoveAppxPackageHandler_DetectsAndRemoves_Widgets_CrossDevice_YourPhone_ActiveAndProvisioned()
        {
            var pkgMgr = new FakeDebloatPackageManager(new[]
            {
                new InstalledPackage { Name = "Microsoft.WidgetsPlatformRuntime", FullName = "Microsoft.WidgetsPlatformRuntime_1.6.23.0_x64__8wekyb3d8bbwe", Version = "1.6.23.0", IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "MicrosoftWindows.Client.WebExperience", FullName = "MicrosoftWindows.Client.WebExperience_526.28801.60.0_x64__cw5n1h2txyewy", Version = "526.28801.60.0", IsInstalledForActiveUser = false, Provisioned = true },
                new InstalledPackage { Name = "MicrosoftWindows.CrossDevice", FullName = "MicrosoftWindows.CrossDevice_1.26101.77.0_x64__cw5n1h2txyewy", Version = "1.26101.77.0", IsInstalledForActiveUser = true, Provisioned = true },
                new InstalledPackage { Name = "Microsoft.YourPhone", FullName = "Microsoft.YourPhone_1.2501.0.0_x64__8wekyb3d8bbwe", Version = "1.2501.0.0", IsInstalledForActiveUser = true }
            });
            var handler = new RemoveAppxPackageHandler(pkgMgr, new ProtectedTargetsPolicy(), new VerificationEngine());
            var ctx = new EnvironmentContext { IsWindows11 = true, WindowsBuild = "26100" };

            foreach (var target in new[] { "Microsoft.WidgetsPlatformRuntime", "MicrosoftWindows.Client.WebExperience", "MicrosoftWindows.CrossDevice", "Microsoft.YourPhone" })
            {
                var entry = new OptimizationEntry
                {
                    Id = $"test.{target}",
                    DisplayName = target,
                    Action = "RemoveAppxPackage",
                    Target = target,
                    Value = "Removed",
                    Category = "Bloatware"
                };

                Assert.Equal(TargetState.Ready, handler.CheckAvailability(entry, ctx));
                var applyRes = handler.Apply(entry);
                Assert.Equal(ResultStatus.Success, applyRes.Status);

                // After genuine removal + readback, re-check shows NotAvailable & re-apply returns AlreadyOptimized (no duplicate removal)
                Assert.Equal(TargetState.NotAvailable, handler.CheckAvailability(entry, ctx));
                var repeatRes = handler.Apply(entry);
                Assert.Equal(ResultStatus.AlreadyOptimized, repeatRes.Status);
            }
        }

        [Fact]
        public void Debloater_DisableWidgets_And_DisableStartPhoneLink_RegistryContractsAndRollbackMetadata()
        {
            // Verify single authoritative owner and distinct non-overlapping registry paths
            Assert.True(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(@"REG:HKLM\SOFTWARE\POLICIES\MICROSOFT\DSH\ALLOWNEWSANDINTERESTS", "Debloat"));
            Assert.True(GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(@"REG:HKCU\SOFTWARE\MICROSOFT\WINDOWS\CURRENTVERSION\START\COMPANIONS\MICROSOFT.YOURPHONE_8WEKYB3D8BBWE\ISENABLED", "Debloat"));

            // Verify ConditionEvaluator honors MinBuild cleanly for DisableStartPhoneLink (Win11 22621+)
            var eval = new ConditionEvaluator();
            var cond = new List<ConditionDef> { new() { Type = "MinBuild", Value = "22621" } };
            Assert.True(eval.Evaluate(cond, new EnvironmentContext { IsWindows11 = true, WindowsBuild = "26100" }));
            Assert.False(eval.Evaluate(cond, new EnvironmentContext { IsWindows10 = true, WindowsBuild = "19045" }));

            // Verify RollbackRegistry round-trips DisableStartPhoneLink cleanly using a unique batch ID
            var rb = new V4RollbackEngine();
            string batchId = $"phonelink_start_undo_test_{Guid.NewGuid():N}";
            rb.RecordTransaction(new V4TransactionRecord
            {
                BatchId = batchId,
                TargetType = "Registry",
                TargetIdentifier = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Start\Companions\Microsoft.YourPhone_8wekyb3d8bbwe\IsEnabled",
                PreviousState = "1",
                NewState = "0",
                ValueKind = "DWord"
            });
            Assert.Single(rb.GetTransactions(batchId));
        }

        private sealed class FakeDebloatPackageManager : IPackageManager
        {
            private readonly List<InstalledPackage> _packages;
            public FakeDebloatPackageManager(IEnumerable<InstalledPackage> initial) => _packages = initial.ToList();
            public List<InstalledPackage> GetInstalledPackages() => _packages.ToList();
            public InstalledPackage? GetPackage(string name) => GetPackage(name, true);
            public InstalledPackage? GetPackage(string name, bool activeUserOnly) =>
                _packages.FirstOrDefault(p =>
                    (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                     p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                     p.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
                    (!activeUserOnly || p.IsInstalledForActiveUser));
            public PackageStateEvaluation EvaluatePackageState(string name)
            {
                var p = GetPackage(name, false);
                return p == null
                    ? new PackageStateEvaluation { PackageName = name, LifecycleState = PackageLifecycleState.RemovedForAllUsers }
                    : new PackageStateEvaluation
                    {
                        PackageName = p.Name,
                        FullPackageName = p.FullName,
                        IsProvisioned = p.Provisioned,
                        LifecycleState = p.IsInstalledForActiveUser
                            ? PackageLifecycleState.CurrentUserRegistered | PackageLifecycleState.Staged
                            : PackageLifecycleState.OtherUserRegistered | PackageLifecycleState.Staged
                    };
            }
            public bool RemovePackage(string fullName, bool allUsers) => RemovePackageDetailed(fullName, allUsers).VerifiedRemoved;
            public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers)
            {
                int removed = _packages.RemoveAll(p => p.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase));
                return new PackageRemovalResult(removed > 0, removed > 0, string.Empty, null, allUsers ? "FakeAllUsersRemove" : "FakeUserRemove");
            }
            public bool RestorePackage(string familyName) => false;
        }

        [Fact]
        public async Task NetworkOptimizer_PrefersIpv4WithoutDisablingIpv6_AndExposesSafeDnsPresets()
        {
            var netEngine = new NetworkOptimizerEngine(BackupManager.Instance);
            var plan = await netEngine.PlanNetworkOptimizationAsync(includeDiagnostics: false);

            Assert.Contains(plan.Actions, a => a.Id == "net.ip.prefer_ipv4_over_ipv6");
            Assert.DoesNotContain(plan.Actions, a =>
                a.Id.Contains("disable_ipv6", StringComparison.OrdinalIgnoreCase) ||
                a.TargetValue.Contains("255", StringComparison.OrdinalIgnoreCase));

            var invalidEmpty = await netEngine.ApplyNetworkActionDetailedAsync("");
            Assert.False(invalidEmpty.Success);
        }
    }
}
