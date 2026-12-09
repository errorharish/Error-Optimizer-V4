#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.V4.Recommendations;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class DuplicateOptimizationCleanupTests
    {
        private static string LocateProfilesDir()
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
        public void ResolvedJsonProfiles_HaveZeroDuplicateTargetsAcrossInheritanceChains_AndNoShadowedPresets()
        {
            string profilesDir = LocateProfilesDir();
            var repo = new ProfileRepository(profilesDir);

            string[] rootProfiles =
            {
                "Normal", "Pro", "Ultimate", "Debloat", "BiosSafe", "MaximumPerformance",
                "Apex", "AaaGaming", "AfterEffectsTurbo", "EmulatorMax", "LowEndRescue", "RamTest"
            };

            foreach (var name in rootProfiles)
            {
                var resolved = repo.LoadResolvedProfile(name);
                Assert.NotNull(resolved);
                Assert.NotEmpty(resolved.Entries);

                var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in resolved.Entries)
                {
                    string key = $"{e.Action}|{e.Target}".Trim();
                    Assert.True(
                        seenTargets.Add(key),
                        $"Profile '{name}' contains duplicate resolved optimization target '{key}' (entry '{e.Id}').");
                }
            }

            // Shadowed duplicates removed from profiles/presets; exclusive presets remain
            string presetsDir = Path.Combine(profilesDir, "presets");
            if (Directory.Exists(presetsDir))
            {
                foreach (var shadowed in new[] { "AaaGaming.json", "AfterEffectsTurbo.json", "Apex.json", "EmulatorMax.json", "LowEndRescue.json" })
                {
                    Assert.False(File.Exists(Path.Combine(presetsDir, shadowed)), $"Shadowed preset '{shadowed}' must not exist.");
                }
                Assert.True(File.Exists(Path.Combine(presetsDir, "TopazAI.json")));
                Assert.True(File.Exists(Path.Combine(presetsDir, "TotalMax.json")));
            }
        }

        [Fact]
        public void GpuRegistryValueEngine_ExcludesDuplicateSystemResponsiveness_AndFailsClosedOnDirectApply()
        {
            var gpuEngine = GpuRegistryValueEngine.Instance;
            var gpuItems = gpuEngine.ScanAllGpuOptimizations("MaximumPerformance", forceRescan: true);

            Assert.DoesNotContain(gpuItems, i => i.Id.Equals("gpu.universal.system_responsiveness", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(gpuItems, i =>
                i.ValueName.Equals("SystemResponsiveness", StringComparison.OrdinalIgnoreCase) &&
                i.RegistryPath.Contains(@"Multimedia\SystemProfile", StringComparison.OrdinalIgnoreCase));

            // Direct apply of removed duplicate ID must fail closed without mutating system
            var (ok, msg) = gpuEngine.ApplyOptimization(new GpuRegistryItem
            {
                Id = "gpu.universal.system_responsiveness",
                Name = "SystemResponsiveness",
                DisplayName = "SYSTEM RESPONSIVENESS",
                RegistryPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
                ValueName = "SystemResponsiveness",
                Status = RegistryValueStatus.Recommended,
                TargetValueRaw = 10
            });
            Assert.False(ok);
            Assert.Contains("val.mmcss.system_responsiveness", msg, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void OptimizationOwnershipAndCatalog_PreserveSingleAuthoritativePaths_AndBlockRemovedDuplicates()
        {
            var ownership = OptimizationSettingOwnership.Instance;
            Assert.Equal(
                OptimizationEngineDomain.Registry,
                ownership.GetOwnerForTarget(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"));
            Assert.Equal(
                OptimizationEngineDomain.RamRegistryValues,
                ownership.GetOwnerForTarget(@"HKLM\SYSTEM\CurrentControlSet\Control\SvcHostSplitThresholdInKB"));
            Assert.Equal(
                OptimizationEngineDomain.Gpu,
                ownership.GetOwnerForTarget(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode"));
            Assert.Equal(
                OptimizationEngineDomain.Input,
                ownership.GetOwnerForTarget(@"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize"));

            var catalog = OptimizationCatalog.Instance;
            // Duplicate CPU.QUANTUM_INTERACTIVE_GAMING removed; canonical CPU.WIN32_PRIORITY_SEPARATION and independent CPU.QUANTUM_CREATIVE_RENDERING preserved
            Assert.Null(catalog.GetById("CPU.QUANTUM_INTERACTIVE_GAMING"));
            Assert.NotNull(catalog.GetById("CPU.WIN32_PRIORITY_SEPARATION"));
            Assert.NotNull(catalog.GetById("CPU.QUANTUM_CREATIVE_RENDERING"));

            // Conflicting global PowerThrottlingOff execution blocked across both POWER and WORKLOAD catalog items
            var emuThrottle = catalog.GetById("WORKLOAD.EMULATOR_POWER_THROTTLING_OFF");
            Assert.NotNull(emuThrottle);
            Assert.Equal(OptimizationAuditStatus.NotApplicable, emuThrottle!.Evaluator!(null!).Status);
            var (execOk, execMsg, _) = emuThrottle.Execute!(false);
            Assert.False(execOk);
            Assert.Contains("PowerThrottlingOff", execMsg, StringComparison.OrdinalIgnoreCase);

            // MasterOptimizationRegistry aligned with MenuShowDelay = 0ms
            var visualMin = MasterOptimizationRegistry.Instance.GetDefinition("VISUAL.MINIMIZE_ANIMATIONS");
            Assert.NotNull(visualMin);
            Assert.Contains("0 ms", visualMin!.TargetStateReader(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
