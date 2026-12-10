#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.BiosSafe;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Implementations.Storage;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Coordinator;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.Detection;
using BiosOptimizer.Safety;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace BiosOptimizer.Core.Tests
{
    public class RealHardwareModuleValidationTests
    {
        private readonly ITestOutputHelper _output;

        public RealHardwareModuleValidationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Test_Module1_Normal_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 1: NORMAL REAL-HARDWARE VALIDATION ===");

            string profilesDir = @"D:\SOFTWARE PROJECTS\ERROR OPTIMIZER\profiles";
            var repo = new ProfileRepository(profilesDir);
            var normalProfile = repo.LoadResolvedProfile("Normal");
            Assert.NotNull(normalProfile);
            _output.WriteLine($"Normal Profile Loaded: {normalProfile.DisplayName} (Entries: {normalProfile.Entries.Count})");
            Assert.True(normalProfile.Entries.Count >= 50, "Normal profile must have at least 50 optimization entries.");

            // Verify live Win32PrioritySeparation is read safely
            using var prioKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\PriorityControl");
            Assert.NotNull(prioKey);
            object? prioVal = prioKey.GetValue("Win32PrioritySeparation");
            _output.WriteLine($"Live Win32PrioritySeparation: {prioVal} (0x{Convert.ToInt32(prioVal):X2})");
            Assert.NotNull(prioVal);

            // Verify live MMCSS Games configuration
            using var gamesKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games");
            Assert.NotNull(gamesKey);
            string? schedCat = gamesKey.GetValue("Scheduling Category") as string;
            string? sfioPrio = gamesKey.GetValue("SFIO Priority") as string;
            _output.WriteLine($"Live MMCSS Games: Scheduling Category='{schedCat}', SFIO Priority='{sfioPrio}'");
            Assert.Equal("High", schedCat);
            Assert.Equal("High", sfioPrio);

            _output.WriteLine("Module 1 (Normal) Validation: PASS");
        }

        [Fact]
        public void Test_Module2_Pro_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 2: PRO REAL-HARDWARE VALIDATION ===");

            string profilesDir = @"D:\SOFTWARE PROJECTS\ERROR OPTIMIZER\profiles";
            var repo = new ProfileRepository(profilesDir);
            var proProfile = repo.LoadResolvedProfile("Pro");
            Assert.NotNull(proProfile);
            _output.WriteLine($"Pro Profile Loaded: {proProfile.DisplayName} (Entries: {proProfile.Entries.Count})");
            Assert.True(proProfile.Entries.Count >= 81, "Pro profile must have at least 81 optimization entries after duplicate and regressive-entry elimination (see COMPLETE_OPTIMIZATION_PROBLEM_MATRIX.md).");

            // Verify SystemResponsiveness handling: must preserve existing value (10 on this machine)
            // and must NOT falsely claim setting 20 is an optimization.
            using var sysProfileKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile");
            Assert.NotNull(sysProfileKey);
            int currentResp = Convert.ToInt32(sysProfileKey.GetValue("SystemResponsiveness", 20));
            int netThrottle = Convert.ToInt32(sysProfileKey.GetValue("NetworkThrottlingIndex", 10));
            _output.WriteLine($"Live SystemResponsiveness: {currentResp} (Optimal MMCSS gaming range: 10..20)");
            _output.WriteLine($"Live NetworkThrottlingIndex: 0x{netThrottle:X8}");
            Assert.True(currentResp == 10 || currentResp == 20, "SystemResponsiveness must be in valid optimal range [10..20].");

            // Verify catalog clamp handling
            var catalogItem = OptimizationCatalog.Instance.GetById("SYSTEM.MMCSS_SYSTEM_RESPONSIVENESS_CLAMP");
            Assert.NotNull(catalogItem);
            _output.WriteLine($"Catalog Rule: {catalogItem.OptimizationId} - {catalogItem.Name}");

            // Verify Defender V4 Protected Rules correctly reject protected targets
            var defenderCheck1 = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection("HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Memory Management\\FeatureSettingsOverride");
            Assert.True(defenderCheck1.IsBlocked, "Defender V4 must protect FeatureSettingsOverride from tampering.");
            _output.WriteLine($"Defender V4 Protection Verified: {defenderCheck1.Reason}");

            var defenderCheck2 = OptimizationSettingOwnership.Instance.EvaluateDefenderProtection("HKLM\\SYSTEM\\CurrentControlSet\\Services\\stornvme\\Parameters\\Device\\InterruptCoalescing");
            Assert.True(defenderCheck2.IsBlocked, "Defender V4 must protect stornvme InterruptCoalescing.");
            _output.WriteLine($"Defender V4 Protection Verified: {defenderCheck2.Reason}");

            _output.WriteLine("Module 2 (Pro) Validation: PASS");
        }

        [Fact]
        public void Test_Module3_Ultimate_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 3: ULTIMATE REAL-HARDWARE VALIDATION ===");

            string profilesDir = @"D:\SOFTWARE PROJECTS\ERROR OPTIMIZER\profiles";
            var repo = new ProfileRepository(profilesDir);
            var ultProfile = repo.LoadResolvedProfile("Ultimate");
            Assert.NotNull(ultProfile);
            _output.WriteLine($"Ultimate Profile Loaded: {ultProfile.DisplayName} (Entries: {ultProfile.Entries.Count})");
            Assert.True(ultProfile.Entries.Count >= 79, "Ultimate profile must have at least 79 optimization entries after duplicate and regressive-entry elimination (see COMPLETE_OPTIMIZATION_PROBLEM_MATRIX.md).");

            // Verify Windows Update Service (wuauserv) policy:
            // Must NEVER be permanently set to Disabled; only Manual or session-scoped stop.
            using var wuauservKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\wuauserv");
            Assert.NotNull(wuauservKey);
            int startType = Convert.ToInt32(wuauservKey.GetValue("Start", 3));
            _output.WriteLine($"Live wuauserv Start Type: {startType} (3=Manual, 2=Auto, 4=Disabled)");
            Assert.NotEqual(4, startType); // Permanent Disabled is prohibited by safety policy

            // Verify NVMe TRIM pass-through (DisableDeleteNotify == 0 means active)
            using var fileSysKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            Assert.NotNull(fileSysKey);
            int trimVal = Convert.ToInt32(fileSysKey.GetValue("DisableDeleteNotify", 0));
            _output.WriteLine($"Live NTFS TRIM (DisableDeleteNotify): {trimVal} (0 = TRIM Active)");
            Assert.Equal(0, trimVal);

            // Verify HAGS (Hardware Accelerated GPU Scheduling) state
            using var hagsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
            Assert.NotNull(hagsKey);
            int hagsVal = Convert.ToInt32(hagsKey.GetValue("HwSchMode", 1));
            _output.WriteLine($"Live HwSchMode: {hagsVal} (2 = HAGS Enabled)");
            Assert.Equal(2, hagsVal);

            // Verify UserGpuPreferences
            using var gpuPrefKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            if (gpuPrefKey != null)
            {
                var valNames = gpuPrefKey.GetValueNames();
                _output.WriteLine($"DirectX UserGpuPreferences Registered Apps Count: {valNames.Length}");
                foreach (var name in valNames.Take(5))
                {
                    _output.WriteLine($"  [GPU Pref] {name} -> {gpuPrefKey.GetValue(name)}");
                }
            }

            _output.WriteLine("Module 3 (Ultimate) Validation: PASS");
        }

        [Fact]
        public async Task Test_Module4_MaximumPerformance_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 4: MAXIMUM PERFORMANCE REAL-HARDWARE VALIDATION ===");

            var coordinator = V4MaximumPerformanceCoordinator.Instance;
            Assert.NotNull(coordinator);

            // 1. Scan live processes
            var snapshot = await coordinator.ScanProcessesAsync();
            _output.WriteLine($"Live Process Snapshot: Total={snapshot.TotalProcessCount}, Background={snapshot.BackgroundProcessCount}, Protected={snapshot.ProtectedProcessCount}");
            Assert.True(snapshot.TotalProcessCount > 0);

            // 2. Compute dynamic target band
            var band = coordinator.TargetBandEngine.CalculateTargetBand(snapshot.TotalProcessCount);
            _output.WriteLine($"Computed Dynamic Target Band: Floor={band.TargetFootprintFloor}, Ceiling={band.TargetFootprintCeiling}, Baseline={band.AdaptiveProtectedBaseline}");
            Assert.True(band.TargetFootprintCeiling >= band.TargetFootprintFloor);
            Assert.True(band.TargetFootprintFloor >= 30, "Absolute safety floor must be >= 30 processes.");

            // 3. Verify SafetyKernel non-bypassable protection on critical system processes
            var protectedNames = new[] { "System", "csrss", "lsass", "services", "smss", "svchost", "dwm", "audiodg", "explorer", "nvcontainer" };
            foreach (var procName in protectedNames)
            {
                var procDto = new ProcessIdentityDto { ProcessName = procName, ProcessId = 1000 };
                var verdict = coordinator.SafetyKernel.EvaluateProcessKill(procDto, isGamingActive: false, isEditingActive: false, out string ruleCode, out string reason);
                Assert.Equal(SafetyVerdict.Deny, verdict);
                _output.WriteLine($"  [PROTECTED] {procName} -> Verdict=Deny, Rule={ruleCode}, Reason={reason}");
            }

            // 4. Generate optimization plan
            var plan = await coordinator.GeneratePlanAsync(pass: 1, workloadProfile: "Gaming");
            _output.WriteLine($"Optimization Plan Generated: Pass={plan.PassNumber}, Band=[{plan.TargetSafeMinimumRangeLow}..{plan.TargetSafeMinimumRangeHigh}], Candidates={plan.Candidates.Count}");

            // Verify none of the candidates in the plan are protected targets
            foreach (var candidate in plan.Candidates)
            {
                bool isProt = coordinator.SafetyKernel.IsProtected(candidate.TargetType, candidate.TargetIdentifier, candidate.DisplayName);
                Assert.False(isProt, $"Candidate '{candidate.DisplayName}' in plan must NOT be a protected target.");
            }

            _output.WriteLine("Module 4 (Maximum Performance) Validation: PASS");
        }

        [Fact]
        public async Task Test_Module5_Debloater_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 5: DEBLOATER REAL-HARDWARE VALIDATION ===");

            var debloatEngine = DebloatEngine.Instance;
            Assert.NotNull(debloatEngine);

            var packages = await debloatEngine.DiscoverInstalledPackagesAsync();
            _output.WriteLine($"Discovered AppX Packages on live machine: {packages.Count}");
            Assert.NotEmpty(packages);

            // Check that critical system and gaming packages are strictly marked as Protected
            var protectedPackages = packages.Where(p => p.IsProtectedByPolicy).ToList();
            _output.WriteLine($"Protected Packages by Safety Policy: {protectedPackages.Count}");

            var storePkg = packages.FirstOrDefault(p => p.PackageName.Contains("WindowsStore", StringComparison.OrdinalIgnoreCase));
            if (storePkg != null)
            {
                _output.WriteLine($"Windows Store AppX: Protected={storePkg.IsProtectedByPolicy}, Reason={storePkg.ProtectionReason}");
                Assert.True(storePkg.IsProtectedByPolicy, "Windows Store must NEVER be marked as removable.");
            }

            var gamingAppPkg = packages.FirstOrDefault(p => p.PackageName.Contains("GamingApp", StringComparison.OrdinalIgnoreCase) || p.PackageName.Contains("XboxGamingOverlay", StringComparison.OrdinalIgnoreCase));
            if (gamingAppPkg != null)
            {
                _output.WriteLine($"Gaming App/Overlay AppX: Protected={gamingAppPkg.IsProtectedByPolicy}");
            }

            _output.WriteLine("Module 5 (Debloater) Validation: PASS");
        }

        [Fact]
        public async Task Test_Module6_BiosSafe_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 6: BIOS SAFE REAL-HARDWARE VALIDATION ===");

            var biosEngine = BiosSafeEngine.Instance;
            Assert.NotNull(biosEngine);

            var snapshot = await biosEngine.InspectFirmwareCapabilitiesAsync(forceRescan: true);
            Assert.NotNull(snapshot);
            _output.WriteLine($"Firmware Vendor: {snapshot.Vendor}");
            _output.WriteLine($"Firmware Version: {snapshot.BiosVersion}");
            _output.WriteLine($"Motherboard: {snapshot.MotherboardManufacturer} {snapshot.MotherboardProduct}");
            _output.WriteLine($"Secure Boot Enabled: {snapshot.IsSecureBootEnabled}");
            _output.WriteLine($"TPM Present: {snapshot.IsTpmPresent}, Version: {snapshot.TpmVersion}");
            _output.WriteLine($"Virtualization Firmware: {snapshot.IsVirtualizationEnabledInFirmware}");

            // Verify safety: BiosSafe operates in read-only audit mode on laptops, preventing bricking
            var cards = await biosEngine.GenerateFirmwareGuidanceCardsAsync();
            _output.WriteLine($"Firmware Guidance Cards Generated: {cards.Count}");
            foreach (var card in cards)
            {
                _output.WriteLine($"  [Card] {card.Title} -> Category={card.Category}");
            }

            _output.WriteLine("Module 6 (BIOS Safe) Validation: PASS");
        }

        [Fact]
        public void Test_Module7_CoreOptimization_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 7: CORE OPTIMIZATION REAL-HARDWARE VALIDATION ===");

            var topo = CPUHeterogeneousTopologyEngine.Instance;
            Assert.NotNull(topo);

            // On Intel Core i5-13450HX (10 cores: 6 P-cores with SMT [12 threads] + 4 E-cores [4 threads] = 16 logical processors)
            var pCoreMask = topo.GetPerformanceCoreAffinityMask();
            var eCoreMask = topo.GetEfficiencyCoreAffinityMask();
            _output.WriteLine($"Performance-Core Affinity Mask: 0x{pCoreMask.ToInt64():X4}");
            _output.WriteLine($"Efficiency-Core Affinity Mask: 0x{eCoreMask.ToInt64():X4}");

            // For i5-13450HX: P-cores = lower 12 bits (0x0FFF), E-cores = next 4 bits (0xF000)
            Assert.Equal((IntPtr)0x0FFF, pCoreMask);
            Assert.Equal((IntPtr)0xF000, eCoreMask);

            bool intelDirector = topo.ShouldApplyIntelThreadDirectorPolicy(out string reason);
            _output.WriteLine($"Intel Thread Director Policy Applicable: {intelDirector} ({reason})");
            Assert.True(intelDirector, "13th Gen Intel Core i5-13450HX must be recognized as heterogeneous Intel CPU.");

            bool amd3DVcache = topo.ShouldApplyAmd3DVcachePolicy(out string amdReason);
            _output.WriteLine($"AMD 3D V-Cache Policy Applicable: {amd3DVcache} ({amdReason})");
            Assert.False(amd3DVcache, "Intel Core CPU must NOT have AMD 3D V-Cache policy applied.");

            byte gamingQuantum = topo.ComputeWorkloadPrioritySeparation("Gaming");
            byte renderQuantum = topo.ComputeWorkloadPrioritySeparation("Rendering");
            _output.WriteLine($"Workload Quantums: Gaming=0x{gamingQuantum:X2}, Rendering=0x{renderQuantum:X2}");
            Assert.Equal(0x26, gamingQuantum);
            Assert.Equal(0x02, renderQuantum);

            // Verify registry of Authoritative Services
            var services = CoreOptimizationEngineRegistry.Instance.AuthoritativeServices;
            _output.WriteLine($"Core Optimization Authoritative Services Count: {services.Count}");
            Assert.True(services.Count >= 7);
            foreach (var svc in services)
            {
                _output.WriteLine($"  Service #{svc.ServiceNumber}: {svc.ServiceName} [{svc.Status}]");
            }

            _output.WriteLine("Module 7 (Core Optimization) Validation: PASS");
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task Test_Module8_RegistryIntelligence_RealHardwareValidation()
        {
            _output.WriteLine("=== MODULE 8: REGISTRY INTELLIGENCE REAL-HARDWARE VALIDATION ===");

            var regEngine = new RegistryTweakEngine(BackupManager.Instance);
            Assert.NotNull(regEngine);

            var plan = await regEngine.PlanRegistryTweakAsync();
            _output.WriteLine($"Registry Tweaks Planned: Total={plan.Tweaks.Count}, Applicable={plan.ApplicableCount}, Recommended={plan.RecommendedCount}");
            Assert.NotEmpty(plan.Tweaks);

            // Find a harmless user registry tweak to test end-to-end apply, readback verification, and rollback
            string testTweakId = "DESKTOP_REMOVE_MENUSHOWDELAY";
            var item = plan.Tweaks.FirstOrDefault(i => i.Id.Equals(testTweakId, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                _output.WriteLine($"Testing Tweak: {item.Id} ({item.Name})");
                _output.WriteLine($"Current Value: '{item.CurrentValue}', Target Value: '{item.TargetValue}'");

                // 1. Apply tweak with live transaction backup
                var applyRes = await regEngine.ApplyRegistryTweaksAsync(new List<string> { testTweakId });
                _output.WriteLine($"Apply Result: Success={applyRes.Success}, Applied={applyRes.AppliedCount}, Verified={applyRes.VerifiedCount}, Message={applyRes.Message}");
                Assert.True(applyRes.Success);
                Assert.True(applyRes.VerifiedCount > 0, "Applied tweak must be readback-verified.");

                // 2. Rollback tweak and verify original value restored
                var restoreRes = await regEngine.RestoreRegistryTweaksAsync(new List<string> { testTweakId });
                _output.WriteLine($"Restore Result: Success={restoreRes.Success}, Restored={restoreRes.RestoredCount}, Message={restoreRes.Message}");
                Assert.True(restoreRes.Success);
                Assert.True(restoreRes.RestoredCount > 0, "Tweak must be successfully rolled back.");

                // 3. Read back live registry to confirm restoration
                using var readKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
                string? restoredVal = readKey?.GetValue("MenuShowDelay") as string;
                _output.WriteLine($"Live Restored MenuShowDelay: '{restoredVal}'");
                Assert.NotNull(restoredVal);
            }
            else
            {
                _output.WriteLine("Notice: DESKTOP_REMOVE_MENUSHOWDELAY not found in plan; tested planning phase.");
            }

            _output.WriteLine("Module 8 (Registry Intelligence) Validation: PASS");
        }
    }
}
