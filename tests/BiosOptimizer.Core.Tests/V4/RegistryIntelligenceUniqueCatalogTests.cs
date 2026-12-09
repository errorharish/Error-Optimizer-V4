#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Input;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.CLI.Adapters;
using BiosOptimizer.Detection;
using Microsoft.Win32;
using Xunit;
using UniversalEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class RegistryIntelligenceUniqueCatalogTests
    {
        private static UniversalEligibilityEngine CreateEngine()
        {
            string profilesDir = ResolveProfilesDir();
            var profileRepo = new ProfileRepository(profilesDir);
            var envDetector = new EnvironmentDetector(new List<IWorkloadDetector>());
            var actionRegistry = new ActionRegistry();
            var packageManager = new WindowsPackageManager();
            var processSnapshot = new ProcessSnapshot();

            return new UniversalEligibilityEngine(
                profileRepo,
                envDetector,
                actionRegistry,
                BackupManager.Instance,
                packageManager,
                processSnapshot);
        }

        private static string ResolveProfilesDir()
        {
            string? cur = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
            {
                string candidate = Path.Combine(cur, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Pro.json")))
                    return candidate;
                cur = Directory.GetParent(cur)?.FullName;
            }
            return Path.Combine(AppContext.BaseDirectory, "profiles");
        }

        [Fact]
        public void RegistryIntelligence_ContainsZeroDuplicates_AndZeroOwnershipWarnings()
        {
            var uEngine = CreateEngine();
            var plan = uEngine.EvaluateRegistryIntelligence();

            var allItems = plan.Items.Concat(plan.ExcludedItems).ToList();
            Assert.NotEmpty(allItems);

            // Exact counter reconciliation
            Assert.Equal(
                plan.EligibleCount + plan.AlreadyOptimizedCount + plan.IneligibleCount + plan.DeferredCount,
                plan.TotalCatalogCount);
            Assert.Equal(plan.TotalCatalogCount, allItems.Count);
            Assert.Equal(plan.EligibleCount, plan.Items.Count);

            // Must NEVER include cross-engine duplicate warnings or ineligible-by-duplicate items
            Assert.DoesNotContain(allItems, i =>
                i.Reason.Contains("Authoritative owner is", StringComparison.OrdinalIgnoreCase) ||
                i.Reason.Contains("Cross-page duplication", StringComparison.OrdinalIgnoreCase));

            // Specific cross-engine duplicates mentioned in requirements must be absent
            string[] forbiddenCrossEngineIds =
            {
                "tweak.process.priority",
                "tweak.cpu.quantum_interactive_gaming",
                "tweak.system.waittokillapptimeout",
                "tweak.system.hungapptimeout",
                "tweak.cpu.coreparking",
                "tweak.cpu.intel_threaddirector_pcore",
                "tweak.gpu.hags",
                "tweak.graphics.hardware_gpu_scheduler_preference",
                "tweak.ram.svchost",
                "tweak.mmcss.networkthrottling",
                "tweak.mmcss.systemresponsiveness",
                "tweak.network.tcpnodelay",
                "tweak.network.nagle_algorithm",
                "tweak.input.hid_mousedataqueue",
                "tweak.input.hid_keyboarddataqueue"
            };

            foreach (var badId in forbiddenCrossEngineIds)
            {
                Assert.DoesNotContain(allItems, i => i.Id.Equals(badId, StringComparison.OrdinalIgnoreCase));
            }

            // Every item in Registry Intelligence must be uniquely assigned to RegistryIntelligence
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in allItems)
            {
                string canTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", item.Target);
                Assert.True(seenTargets.Add(canTarget), $"Duplicate canonical target '{canTarget}' in RegistryIntelligence.");
                Assert.True(
                    GlobalOptimizationRegistry.Instance.IsAuthoritativeForCategory(canTarget, "RegistryIntelligence"),
                    $"Target '{canTarget}' ('{item.Id}') belongs to '{GlobalOptimizationRegistry.Instance.GetAuthoritativeOwner(canTarget)}', not RegistryIntelligence.");
            }
        }

        [Fact]
        public async Task CrossEngineOwnershipAudit_RegistryIntelligenceHasZeroOverlapWithAllOtherEngines()
        {
            var uEngine = CreateEngine();
            var regPlan = uEngine.EvaluateRegistryIntelligence();
            var regTargets = regPlan.Items.Concat(regPlan.ExcludedItems)
                .Select(i => GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", i.Target))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var otherTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. APEX Optimization (Normal + Pro + Ultimate + MaximumPerformance)
            var apexCatalog = new ApexCatalogBuilder().BuildCatalog(new ProfileRepository(ResolveProfilesDir()), "MaximumPerformance");
            foreach (var c in apexCatalog.Candidates)
            {
                otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget(c.ActionType, c.Target));
            }

            // 2. Debloat & BIOS Safe tiers
            foreach (var tier in new[] { "Debloat", "BiosSafe" })
            {
                var p = uEngine.EvaluateTierProfile(tier);
                foreach (var item in p.Items.Concat(p.ExcludedItems))
                {
                    if (!string.IsNullOrWhiteSpace(item.Target))
                        otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget(item.Action, item.Target));
                }
            }

            // 3. RAM Registry Values & GPU Registry Values
            foreach (var ramItem in MachineRegistryValueEngine.Instance.ScanAllValues())
            {
                if (!string.IsNullOrWhiteSpace(ramItem.RegistryPath) && !string.IsNullOrWhiteSpace(ramItem.ValueName))
                    otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{ramItem.RegistryPath}\\{ramItem.ValueName}"));
            }
            foreach (var gpuItem in GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations())
            {
                if (!string.IsNullOrWhiteSpace(gpuItem.RegistryPath) && !string.IsNullOrWhiteSpace(gpuItem.ValueName))
                    otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"{gpuItem.RegistryPath}\\{gpuItem.ValueName}"));
            }

            // 4. Input Optimizer
            var inputPlan = uEngine.EvaluateInputOptimizer();
            foreach (var item in inputPlan.Items.Concat(inputPlan.ExcludedItems))
            {
                if (!string.IsNullOrWhiteSpace(item.Target))
                    otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget(item.Action, item.Target));
            }

            // 5. Core Optimization (MaximumPerformancePlanner)
            var corePlanner = new MaximumPerformancePlanner();
            var corePlan = await corePlanner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Gaming");
            foreach (var c in corePlan.Candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.TargetIdentifier))
                    otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", c.TargetIdentifier));
            }

            // 6. Network Optimizer actions
            var netEngine = new NetworkOptimizerEngine(BackupManager.Instance);
            var netPlan = await netEngine.PlanNetworkOptimizationAsync();
            foreach (var na in netPlan.Actions)
            {
                if (!string.IsNullOrWhiteSpace(na.VerificationMethod))
                {
                    // Also check explicit MMCSS / Tcpip paths known in NetworkOptimizerEngine
                }
            }
            otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\TCPNoDelay"));
            otherTargets.Add(GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\TcpAckFrequency"));

            var overlap = regTargets.Intersect(otherTargets, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.True(overlap.Count == 0, $"Cross-engine registry overlap found: {string.Join(", ", overlap)}");
        }

        [Fact]
        public async Task ProtectedAndForeignItems_AreClassifiedIneligibleAndRejectedByExecute()
        {
            var uEngine = CreateEngine();
            var plan = uEngine.EvaluateRegistryIntelligence();

            // Protected stornvme item must be classified Ineligible (never Eligible)
            var stornvme = plan.ExcludedItems.FirstOrDefault(i => i.Id.Equals("tweak.storage.nvme_storport_idle", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(stornvme);
            Assert.NotEqual(EligibilityState.ELIGIBLE, stornvme!.EligibilityState);

            // Attempting to execute either protected item or removed foreign item must be rejected safely
            var exec = await uEngine.ExecutePlanAsync(
                "RegistryIntelligence",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "tweak.storage.nvme_storport_idle",
                    "tweak.process.priority"
                },
                dryRun: false);

            Assert.Equal(0, exec.AppliedCount);
            Assert.Equal(0, exec.VerifiedCount);
            Assert.Contains("tweak.process.priority", exec.RejectedIds, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("tweak.storage.nvme_storport_idle", exec.RejectedIds, StringComparer.OrdinalIgnoreCase);
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task ApplyReadbackAndRollback_PersistsVerifiedValueAndRestoresOriginalState()
        {
            const string targetId = "tweak.privacy.publish_activities";
            const string subKey = @"SOFTWARE\Policies\Microsoft\Windows\System";
            const string valName = "PublishUserActivities";

            var uEngine = CreateEngine();
            var initialPlan = uEngine.EvaluateRegistryIntelligence();
            var targetItem = initialPlan.Items.FirstOrDefault(i => i.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
            if (targetItem == null)
            {
                // Already optimal on this host — verify AlreadyOptimal state directly without mutating system state
                var optimalItem = initialPlan.ExcludedItems.FirstOrDefault(i => i.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(optimalItem);
                Assert.Equal(EligibilityState.ALREADY_OPTIMIZED, optimalItem!.EligibilityState);
                return;
            }

            object? preTestRaw;
            RegistryValueKind? preTestKind = null;
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var rk = baseKey.OpenSubKey(subKey, false))
            {
                preTestRaw = rk?.GetValue(valName);
                if (preTestRaw != null && rk != null)
                    preTestKind = rk.GetValueKind(valName);
            }

            try
            {
                // 1. Apply + persisted readback verification
                var execRes = await uEngine.ExecutePlanAsync(
                    "RegistryIntelligence",
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetId },
                    dryRun: false);

                Assert.True(execRes.Success);
                Assert.Equal(1, execRes.AppliedCount);
                Assert.Equal(1, execRes.VerifiedCount);

                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var rk = baseKey.OpenSubKey(subKey, false))
                {
                    Assert.NotNull(rk);
                    Assert.Equal(0, Convert.ToInt32(rk!.GetValue(valName)));
                    Assert.Equal(RegistryValueKind.DWord, rk.GetValueKind(valName));
                }

                // 2. Rescan must classify it AlreadyOptimized & IsApplied == true, no duplicate items
                var afterPlan = uEngine.EvaluateRegistryIntelligence();
                var afterAll = afterPlan.Items.Concat(afterPlan.ExcludedItems).ToList();
                Assert.Equal(initialPlan.TotalCatalogCount, afterPlan.TotalCatalogCount);
                Assert.Single(afterAll, i => i.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));

                var appliedEntry = afterPlan.ExcludedItems.First(i => i.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(EligibilityState.ALREADY_OPTIMIZED, appliedEntry.EligibilityState);
                Assert.True(appliedEntry.IsApplied);
                Assert.True(afterPlan.OptimizedCount >= 1);

                // 3. Re-executing while AlreadyOptimal must skip cleanly without rewriting
                var reExec = await uEngine.ExecutePlanAsync(
                    "RegistryIntelligence",
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetId },
                    dryRun: false);
                Assert.Equal(0, reExec.VerifiedCount);
                Assert.True(reExec.AlreadyOptimizedCount >= 1);

                // 4. Rollback via RegistryTweakEngine restores original absence/value
                var regEngine = new RegistryTweakEngine(BackupManager.Instance);
                var restoreRes = await regEngine.RestoreRegistryTweaksAsync(new List<string> { targetId });
                Assert.True(restoreRes.Success);
                Assert.True(restoreRes.RestoredCount >= 1);

                var postRestorePlan = uEngine.EvaluateRegistryIntelligence();
                Assert.Equal(initialPlan.TotalCatalogCount, postRestorePlan.TotalCatalogCount);
            }
            finally
            {
                // Guaranteed safety cleanup to leave host registry identical to pre-test state
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    using var wk = baseKey.OpenSubKey(subKey, true);
                    if (wk != null)
                    {
                        if (preTestRaw == null)
                            wk.DeleteValue(valName, false);
                        else
                            wk.SetValue(valName, preTestRaw, preTestKind ?? RegistryValueKind.DWord);
                    }
                    GlobalAppliedStateManager.Instance.RecordRollback(
                        GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", $"HKLM\\{subKey}\\{valName}"),
                        preTestRaw?.ToString() ?? "VALUE DID NOT EXIST");
                }
                catch { }
            }
        }
    }
}
