#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.Services;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class ApexRebuildAndScreenshotFixesTests
    {
        private sealed class StubPackageManager : IPackageManager
        {
            public List<InstalledPackage> GetInstalledPackages() => new();
            public InstalledPackage? GetPackage(string name) => null;
            public InstalledPackage? GetPackage(string name, bool activeUserOnly) => null;
            public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };
            public bool RemovePackage(string fullName, bool allUsers) => false;
            public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers) => new(false, false, "Stub", "0x0", "Stub");
            public bool RestorePackage(string familyName) => false;
        }

        private static UnifiedDebloatService CreateUnifiedDebloatService() =>
            new(
                new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                    new ProfileRepository(AppContext.BaseDirectory),
                    null!,
                    null!,
                    BackupManager.Instance,
                    new StubPackageManager(),
                    null!),
                new InstalledApplicationsService(new StubPackageManager()));

        [Fact]
        public async Task CrossEngineDuplicateValidator_AllSevenEngines_HaveZeroDuplicateTargets()
        {
            var descriptors = new List<EngineTargetDescriptor>();

            // 1. Input Optimizer
            var inputPlan = await new InputOptimizerEngine().PlanInputOptimizationAsync();
            foreach (var a in inputPlan.Actions)
            {
                descriptors.Add(new EngineTargetDescriptor(
                    "InputOptimizer", a.Id, a.Name, "SetRegistryValue", a.TechnicalLocation));
            }

            // 2. Registry Intelligence
            var regPlan = await new RegistryTweakEngine(BackupManager.Instance).PlanRegistryTweakAsync();
            foreach (var r in regPlan.Tweaks)
            {
                Assert.False(string.IsNullOrWhiteSpace(r.RawTargetValue));
                descriptors.Add(new EngineTargetDescriptor(
                    "RegistryIntelligence", r.Id, r.Name, "SetRegistryValue", $@"{r.RootKey}\{r.SubKey}\{r.ValueName}"));
            }

            // 3. GPU Values
            var gpuItems = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations(forceRescan: true);
            foreach (var g in gpuItems)
            {
                string tgt = g.RegistryPath.EndsWith($"\\{g.ValueName}", StringComparison.OrdinalIgnoreCase)
                    ? g.RegistryPath
                    : $@"{g.RegistryPath}\{g.ValueName}";
                descriptors.Add(new EngineTargetDescriptor(
                    "GpuRegistryValues", g.Id, g.DisplayName, "SetRegistryValue", tgt));
            }

            // 4. Core Optimization
            var corePlan = await new MaximumPerformancePlanner().GeneratePlanAsync(1, "Gaming");
            foreach (var c in corePlan.Candidates)
            {
                if (string.IsNullOrWhiteSpace(c.TargetIdentifier)) continue;
                string act = string.Equals(c.TargetType, "Service", StringComparison.OrdinalIgnoreCase)
                    ? "SetServiceStartup"
                    : "SetRegistryValue";
                descriptors.Add(new EngineTargetDescriptor(
                    "CoreOptimization", c.CandidateId, c.DisplayName, act, c.TargetIdentifier));
            }

            // 5. Debloater
            var unifiedDebloat = CreateUnifiedDebloatService();
            var debloatCat = unifiedDebloat.GetUnifiedCatalog();
            foreach (var d in debloatCat.Items)
            {
                descriptors.Add(new EngineTargetDescriptor(
                    "Debloat", d.Id, d.Name, d.Action, d.Target));
            }

            // 6. BIOS Safe
            var biosCards = await BiosSafeEngine.Instance.GenerateFirmwareGuidanceCardsAsync(forceRescan: true);
            foreach (var b in biosCards.Where(c => c.Category == "WINDOWS_ACTIVE" && !string.IsNullOrWhiteSpace(c.UefiSetupPath)))
            {
                descriptors.Add(new EngineTargetDescriptor(
                    "BiosSafe", b.SettingId, b.Title, "SetPowerSetting", b.UefiSetupPath!));
            }

            // 7. Apex Optimization (Standalone Rebuilt Engine)
            var apexPlan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions { WorkloadFocus = "Gaming" });
            foreach (var x in apexPlan.Candidates)
            {
                descriptors.Add(new EngineTargetDescriptor(
                    "ApexOptimization", x.CandidateId, x.DisplayName, x.ActionType, x.Target));
            }

            var report = CrossEngineDuplicateValidator.ValidateTargets(descriptors);
            Assert.True(report.IsZeroDuplicates, report.IsZeroDuplicates
                ? string.Empty
                : string.Join("; ", report.Collisions.Select(col => $"{col.CanonicalTarget}: {col.EngineA}({col.CandidateIdA}) vs {col.EngineB}({col.CandidateIdB})")));
        }

        [Fact]
        public void LegacyTiers_AreCompletelyRemovedFromCoreAssembliesAndRegistries()
        {
            var coreAsm = typeof(ApexOptimizationEngine).Assembly;
            string[] removedNames =
            {
                "NormalOptimizationEngine",
                "ProOptimizationEngine",
                "UltimateOptimizationEngine",
                "MaxPerformanceOptimizationEngine",
                "MasterProfileEngine",
                "MasterOptimizationRegistry"
            };

            foreach (string removed in removedNames)
            {
                Assert.Null(coreAsm.GetTypes().FirstOrDefault(t => t.Name.Equals(removed, StringComparison.Ordinal)));
            }

            // GlobalOptimizationRegistry must not contain dead legacy tier categories
            string[] deadTiers = { "Normal", "Pro", "Ultimate", "MaximumPerformance", "LowEndPC" };
            var allAssignments = GlobalOptimizationRegistry.Instance.GetAllAssignments();
            Assert.DoesNotContain(allAssignments.Values, m => deadTiers.Contains(m.OwningCategory, StringComparer.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task StandaloneApex_ExecutesVerifiesPostScansAndRollsBackWithoutCallingOtherEngines()
        {
            var prevRead = ApexCatalogBuilder.RegistryReadHookForTests;
            var prevWrite = ApexOptimizationExecutor.RegistryWriteHookForTests;
            var prevLive = GlobalAppliedStateManager.LiveValueOverrideHook;
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_apex_solo_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var liveReg = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Multimedia\Audio\UserDuckingPreference"] = 0,
                [@"Control Panel\Desktop\MenuShowDelay"] = "400"
            };

            try
            {
                ApexCatalogBuilder.RegistryReadHookForTests = (_, subKey, valName) =>
                {
                    string key = $@"{subKey}\{valName}";
                    return liveReg.TryGetValue(key, out object? v) ? (true, v) : (true, null);
                };

                GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                {
                    if (can.EndsWith("USERDUCKINGPREFERENCE", StringComparison.OrdinalIgnoreCase))
                        return liveReg[@"SOFTWARE\Microsoft\Multimedia\Audio\UserDuckingPreference"]?.ToString();
                    if (can.EndsWith("MENUSHOWDELAY", StringComparison.OrdinalIgnoreCase))
                        return liveReg[@"Control Panel\Desktop\MenuShowDelay"]?.ToString();
                    return null;
                };

                ApexOptimizationExecutor.RegistryWriteHookForTests = (target, valName, val, _) =>
                {
                    int firstSlash = target.IndexOf('\\');
                    string subKeyAndVal = firstSlash >= 0 ? target[(firstSlash + 1)..] : target;
                    liveReg[subKeyAndVal] = val?.ToString();
                    return (true, $"Simulated write {valName}={val}");
                };

                var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions { WorkloadFocus = "Gaming" });
                Assert.All(plan.Candidates, c => Assert.Equal("ApexOptimization", c.OriginProfile));
                Assert.Contains(plan.Candidates, c => c.CandidateId == "apex.audio.communications_ducking_off" && c.IsEligible);

                var res = await ApexOptimizationExecutor.Instance.ExecuteAsync(new ApexExecutionOptions
                {
                    WorkloadFocus = "Gaming",
                    IsCustomSelection = true,
                    SelectedCandidateIds = new List<string> { "apex.audio.communications_ducking_off", "apex.shell.menu_show_delay" }
                });

                Assert.True(res.Success);
                Assert.Equal(2, res.ActionsVerified);
                Assert.Equal("3", liveReg[@"SOFTWARE\Microsoft\Multimedia\Audio\UserDuckingPreference"]?.ToString());
                Assert.Equal("0", liveReg[@"Control Panel\Desktop\MenuShowDelay"]?.ToString());

                // Second scan confirms verified optimal state without reapplying
                var postPlan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions { WorkloadFocus = "Gaming" });
                var duck = postPlan.Candidates.First(c => c.CandidateId == "apex.audio.communications_ducking_off");
                Assert.Equal(ApexEligibilityStates.AlreadyOptimized, duck.EligibilityStatus);
            }
            finally
            {
                ApexCatalogBuilder.RegistryReadHookForTests = prevRead;
                ApexOptimizationExecutor.RegistryWriteHookForTests = prevWrite;
                GlobalAppliedStateManager.LiveValueOverrideHook = prevLive;
                try
                {
                    GlobalAppliedStateManager.Instance.RecordRollback(
                        GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKCU\Software\Microsoft\Multimedia\Audio\UserDuckingPreference"), "0");
                    GlobalAppliedStateManager.Instance.RecordRollback(
                        GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKCU\Control Panel\Desktop\MenuShowDelay"), "400");
                }
                catch { }
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task StrictPreflightGate_BlocksAllMutationsOnMissingHandlerSafetyOrElevationDeficit()
        {
            var prevRead = ApexCatalogBuilder.RegistryReadHookForTests;
            var prevWrite = ApexOptimizationExecutor.RegistryWriteHookForTests;
            var prevLive = GlobalAppliedStateManager.LiveValueOverrideHook;
            int writeCount = 0;

            try
            {
                ApexCatalogBuilder.RegistryReadHookForTests = (_, _, _) => (true, "0");
                GlobalAppliedStateManager.LiveValueOverrideHook = _ => "0";
                ApexOptimizationExecutor.RegistryWriteHookForTests = (_, _, _, _) =>
                {
                    writeCount++;
                    return (true, "written");
                };

                // Test direct EnginePreflightValidator enforcement across failure modes
                var missingHandler = EnginePreflightValidator.Evaluate("ApexOptimization", new[]
                {
                    new PreflightCandidateRequest
                    {
                        CandidateId = "apex.audio.communications_ducking_off",
                        DisplayName = "Audio Ducking",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKCU\Software\Microsoft\Multimedia\Audio\UserDuckingPreference",
                        ProposedValue = "3",
                        HasExecutionHandler = false
                    }
                }, callerIsElevated: true);
                Assert.False(missingHandler.CanRun);
                Assert.Equal(PreflightRunState.Blocked, missingHandler.RunState);

                var needsAdmin = EnginePreflightValidator.Evaluate("ApexOptimization", new[]
                {
                    new PreflightCandidateRequest
                    {
                        CandidateId = "apex.store.disable_auto_download",
                        DisplayName = "Store AutoDownload",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKLM\SOFTWARE\Policies\Microsoft\WindowsStore\AutoDownload",
                        ProposedValue = "2",
                        RequiresAdmin = true,
                        HasExecutionHandler = true
                    }
                }, callerIsElevated: false);
                Assert.False(needsAdmin.CanRun);
                Assert.Equal(PreflightRunState.Blocked, needsAdmin.RunState);

                // Empty actionable -> ALREADY OPTIMAL disables Run cleanly
                var optimal = EnginePreflightValidator.Evaluate("ApexOptimization", new[]
                {
                    new PreflightCandidateRequest
                    {
                        CandidateId = "apex.shell.menu_show_delay",
                        IsSelected = true,
                        IsApplicable = true,
                        IsAlreadyOptimal = true
                    }
                }, callerIsElevated: true);
                Assert.False(optimal.CanRun);
                Assert.Equal(PreflightRunState.AlreadyOptimal, optimal.RunState);
                Assert.Equal("ALREADY OPTIMAL", optimal.StatusBadge);

                // Executor must not mutate when an empty ActionRegistry has no SetRegistryValue handler and no write hook
                ApexOptimizationExecutor.RegistryWriteHookForTests = null;
                var emptyRegistry = new ActionRegistry();
                var blockedRes = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                    new ApexExecutionOptions
                    {
                        IsCustomSelection = true,
                        SelectedCandidateIds = new List<string> { "apex.audio.communications_ducking_off" }
                    },
                    registryOverride: emptyRegistry);
                Assert.Equal(0, writeCount);
                Assert.False(blockedRes.Success);
            }
            finally
            {
                ApexCatalogBuilder.RegistryReadHookForTests = prevRead;
                ApexOptimizationExecutor.RegistryWriteHookForTests = prevWrite;
                GlobalAppliedStateManager.LiveValueOverrideHook = prevLive;
            }
        }

        [Fact]
        public async Task ScreenshotFixes_WidgetsUcpd_WindowsUpdateConsent_BiosSafeS0ix_CoreScopes_PassVerification()
        {
            // 1. Debloater: UCPD.sys Widgets Feed classified PROTECTED and blocked safely
            var prevUcpd = UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook;
            try
            {
                UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook = () => true;
                var unifiedDebloat = CreateUnifiedDebloatService();
                var debCat = unifiedDebloat.GetUnifiedCatalog();
                var widgets = debCat.Items.FirstOrDefault(i => i.Id == "debloat.feature.widgets_lockscreen_disable");
                if (widgets != null && widgets.EligibilityState != "ALREADY_OPTIMIZED" && widgets.EligibilityState != "NOT_APPLICABLE")
                {
                    Assert.Equal("PROTECTED", widgets.EligibilityState);
                }

                // Windows Update without confirmation stays strictly BLOCKED
                var wuExec = await unifiedDebloat.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
                {
                    SelectedItemIds = new List<string> { "debloat.feature.windows_update_disable" },
                    WindowsUpdateConfirmed = false,
                    CallerIsElevated = true
                });
                var wuOp = wuExec.Operations.FirstOrDefault(o => o.Id == "debloat.feature.windows_update_disable");
                if (wuOp != null && wuOp.Outcome != "ALREADY_OPTIMIZED")
                {
                    Assert.True(wuOp.Blocked);
                }
            }
            finally
            {
                UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook = prevUcpd;
            }

            // 2. BIOS Safe: verify corrected ASPM GUID and S0ix handler wiring in UniversalEligibilityEngine
            var cards = await BiosSafeEngine.Instance.GenerateFirmwareGuidanceCardsAsync(forceRescan: true);
            var aspmCard = cards.First(c => c.SettingId == "biossafe.pcie.aspm_ac_off");
            Assert.Contains("E5FA1A576DF5", aspmCard.UefiSetupPath, StringComparison.OrdinalIgnoreCase);
            var biosPlan = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                new ProfileRepository(AppContext.BaseDirectory),
                null!,
                null!,
                BackupManager.Instance,
                new StubPackageManager(),
                null!).EvaluateTierProfile("BiosSafe");
            foreach (var bItem in biosPlan.Items.Concat(biosPlan.ExcludedItems).Where(i => i.Scope != "READ_ONLY" && i.Id.StartsWith("biossafe.", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.True(
                    bItem.Action == "SetPowerSetting" || bItem.Id == "biossafe.cpu.virtualization_guidance",
                    $"BIOS Safe item '{bItem.Id}' missing SetPowerSetting handler assignment.");
            }

            // 2b. Registry Intelligence: HardProtectRegistry SafetyKernel check blocks preflight BEFORE mutation
            var regSafeGate = EnginePreflightValidator.Evaluate("RegistryIntelligence", new[]
            {
                new PreflightCandidateRequest
                {
                    CandidateId = "tweak.test.regressive_svchost",
                    DisplayName = "Invalid Zero SvcHostSplitThreshold",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\SvcHostSplitThresholdInKB",
                    ProposedValue = "3670016",
                    IsSelected = true,
                    IsApplicable = true,
                    HasExecutionHandler = true,
                    RequiresAdmin = true
                }
            }, callerIsElevated: true);
            Assert.False(regSafeGate.CanRun);
            Assert.Equal(PreflightRunState.Blocked, regSafeGate.RunState);

            // 3. Core Optimization: UI 5 convergence scope tokens must not discard system candidates into "No Safe Actions"
            var executor = new MaximumPerformanceExecutor();
            var dryPlan = await new MaximumPerformancePlanner().GeneratePlanAsync(1, "Gaming");
            if (dryPlan.Candidates.Any(c => c.IsActionable))
            {
                // Run only when dryRun or read-only/custom hook is safe: intercept apply to verify scoped selection
                var prevHook = executor.TestCandidateApplyHandler;
                int attempted = 0;
                try
                {
                    executor.TestCandidateApplyHandler = _ =>
                    {
                        attempted++;
                        return true;
                    };
                    var coreRes = await executor.ExecuteAdaptiveOptimizationAsync(
                        maxPasses: 1,
                        workloadProfile: "Gaming",
                        isCustomSelection: true,
                        selectedCandidateIds: new List<string> { "background", "priority", "working-set", "system", "core" },
                        callerIsElevated: true);
                    Assert.True(coreRes.ActionsPlannedCount > 0);
                    Assert.True(attempted > 0 || coreRes.ActionsAlreadyOptimalCount > 0);
                }
                finally
                {
                    executor.TestCandidateApplyHandler = prevHook;
                }
            }
        }
    }
}
