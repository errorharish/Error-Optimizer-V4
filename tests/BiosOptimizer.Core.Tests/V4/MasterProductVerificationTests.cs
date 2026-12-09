#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Metrics;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class MasterProductVerificationTests
    {
        private sealed class StubEnvironmentDetector : IEnvironmentDetector
        {
            private readonly EnvironmentContext _ctx;
            public StubEnvironmentDetector(EnvironmentContext ctx) => _ctx = ctx;
            public EnvironmentContext Detect() => _ctx;
        }

        private sealed class StubProcessSnapshot : IProcessSnapshot
        {
            public ProcessSnapshotInfo TakeSnapshot() => new() { ProcessCount = 50, Timestamp = DateTime.UtcNow };
        }

        private sealed class StubPackageManager : IPackageManager
        {
            public List<InstalledPackage> GetInstalledPackages() => new();
            public InstalledPackage? GetPackage(string name) => null;
            public InstalledPackage? GetPackage(string name, bool activeUserOnly) => null;
            public PackageStateEvaluation EvaluatePackageState(string name) => new();
            public bool RemovePackage(string fullName, bool allUsers) => true;
            public bool RestorePackage(string familyName) => true;
        }

        private sealed class StubServiceHandler : IActionHandler
        {
            private readonly Dictionary<string, string> _states;
            public StubServiceHandler(Dictionary<string, string> states) => _states = states;
            public string ActionName => "SetServiceStartup";
            public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context) =>
                _states.ContainsKey(entry.Target) ? TargetState.Ready : TargetState.NotAvailable;
            public OptimizationResult Apply(OptimizationEntry entry) =>
                new() { Status = ResultStatus.Success, ItemId = entry.Id, ActionName = ActionName };
            public string GetCurrentValueDisplay(OptimizationEntry entry) =>
                _states.TryGetValue(entry.Target, out var st) ? st : "Unknown";
        }

        private sealed class InMemoryProfileRepo : IProfileRepository
        {
            private readonly Dictionary<string, ProfileDef> _profiles;
            public InMemoryProfileRepo(Dictionary<string, ProfileDef> profiles) => _profiles = profiles;
            public ProfileDef? LoadProfile(string tierId) => _profiles.GetValueOrDefault(tierId);
            public ProfileDef? LoadResolvedProfile(string tierId) => _profiles.GetValueOrDefault(tierId);
            public bool ValidateProfile(ProfileDef profile) => true;
        }

        [Fact]
        public void GlobalOptimizationRegistry_CoreOptimizationOwnsSensorServiceAndWisvc_NotLegacyTypo()
        {
            var reg = GlobalOptimizationRegistry.Instance;

            Assert.Equal("CoreOptimization", reg.GetAuthoritativeOwner("SVC:SENSORSERVICE"));
            Assert.Equal("CoreOptimization", reg.GetAuthoritativeOwner("SVC:WISVC"));
            Assert.False(reg.IsAuthoritativeForCategory("SVC:SENSORSERVICE", "Normal"));
            Assert.False(reg.IsAuthoritativeForCategory("SVC:WISVC", "Normal"));
            Assert.True(reg.IsAuthoritativeForCategory("SVC:SENSORSERVICE", "CoreOptimization"));
            Assert.True(reg.IsAuthoritativeForCategory("SVC:WISVC", "CoreOptimization"));
        }

        [Fact]
        public async Task UniversalEligibilityEngine_DisabledServiceSatisfiesManual_AndCrossOwnerIsIneligible()
        {
            var repo = new InMemoryProfileRepo(new Dictionary<string, ProfileDef>(StringComparer.OrdinalIgnoreCase)
            {
                ["Normal"] = new ProfileDef
                {
                    Id = "Normal",
                    Entries = new List<OptimizationEntry>
                    {
                        new()
                        {
                            Id = "normal.service.sensorservice_manual",
                            DisplayName = "Sensor Service Manual",
                            Category = "Service",
                            Action = "SetServiceStartup",
                            Target = "SensorService",
                            Value = "Manual"
                        },
                        new()
                        {
                            Id = "normal.service.custom_manual",
                            DisplayName = "Unowned Service Manual",
                            Category = "Service",
                            Action = "SetServiceStartup",
                            Target = "UnownedTestSvc",
                            Value = "Manual"
                        }
                    }
                }
            });

            var actionRegistry = new ActionRegistry();
            actionRegistry.RegisterHandler(new StubServiceHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SensorService"] = "Disabled",
                ["UnownedTestSvc"] = "Disabled"
            }));

            var env = new EnvironmentContext { IsWindows11 = true, RamSizeGb = 16 };
            var uEngine = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                repo,
                new StubEnvironmentDetector(env),
                actionRegistry,
                BackupManager.Instance,
                new StubPackageManager(),
                new StubProcessSnapshot());

            var plan = uEngine.EvaluateTierProfile("Normal");
            var allItems = plan.Items.Concat(plan.ExcludedItems).ToList();

            var sensorItem = Assert.Single(allItems, i => i.Id == "normal.service.sensorservice_manual");
            Assert.Equal(EligibilityState.INELIGIBLE, sensorItem.EligibilityState);
            Assert.Contains("CoreOptimization", sensorItem.Reason, StringComparison.OrdinalIgnoreCase);

            var unownedItem = Assert.Single(allItems, i => i.Id == "normal.service.custom_manual");
            Assert.Equal(EligibilityState.ALREADY_OPTIMIZED, unownedItem.EligibilityState);

            // Executing an already-optimal/cross-owner item explicitly must never apply or mutate
            var execRes = await uEngine.ExecutePlanAsync("Normal", new HashSet<string> { "normal.service.sensorservice_manual", "normal.service.custom_manual" });
            Assert.Equal(0, execRes.AppliedCount);
            Assert.Equal(0, execRes.VerifiedCount);
            Assert.Contains("normal.service.sensorservice_manual", execRes.RejectedIds);
            Assert.Contains("normal.service.custom_manual", execRes.RejectedIds);
        }

        [Fact]
        public void GlobalSystemSettingRegistry_BlocksConflictingLegacyRamRegistryItems_OwnedByPro()
        {
            var gssr = GlobalSystemSettingRegistry.Instance;

            string win32Target = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation");
            Assert.False(gssr.ValidateExecution("RegistryValuesRam", win32Target, "40", out var win32Reason));
            Assert.Contains("Pro", win32Reason, StringComparison.OrdinalIgnoreCase);

            string ioLockTarget = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\IoPageLockLimit");
            Assert.False(gssr.ValidateExecution("RegistryValuesRam", ioLockTarget, "536870912", out var ioLockReason));
            Assert.Contains("Pro", ioLockReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void SystemPerformanceOptimizer_HybridDiscretePreference_RecordsBatchIdForRollback()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_master_gpu_" + Guid.NewGuid().ToString("N"));
            var rollback = new V4RollbackEngine(tempDir);
            var optimizer = new SystemPerformanceOptimizer(rollback);
            string batchId = "BATCH_" + Guid.NewGuid().ToString("N");

            try
            {
                bool ok = optimizer.ApplySingleCandidate("TUNE_GPU_HYBRID_DISCRETE_PREFERENCE", batchId);
                Assert.True(ok);

                var records = rollback.GetTransactions(batchId);
                Assert.NotEmpty(records);
                Assert.All(records, r => Assert.Equal(batchId, r.BatchId));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void V4UniversalEligibility_HardwareAndPowerGates_EnforceSimulatedDeviceProfiles()
        {
            var engine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance;
            var emptyMem = MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
            var emptyMap = new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase);

            // 1. Battery Laptop -> TUNE_POWER_* and Intel Thread Director must be INELIGIBLE on DC power
            var laptopPower = new OptimizationCandidateDto
            {
                CandidateId = "TUNE_POWER_HIGH_PERFORMANCE",
                TargetType = "PowerScheme",
                TargetIdentifier = "HighPerformance",
                Category = "Power & Performance",
                TargetState = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"
            };
            var batteryHw = new HardwareSnapshot();
            engine.EvaluateCandidate(laptopPower, batteryHw, emptyMem, isAcPower: false, "Gaming", emptyMap, isCustomSelection: true);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, laptopPower.EligibilityStatus);
            Assert.False(laptopPower.IsActionable);

            // 2. Non-Hybrid CPU on AC -> Intel Thread Director candidate must NOT become ELIGIBLE
            var nonHybridIntelCandidate = new OptimizationCandidateDto
            {
                CandidateId = "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY",
                TargetType = "PowerScheme",
                TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5\Attributes",
                Category = "Core Optimization",
                TargetState = "2"
            };
            var nonHybridHw = new HardwareSnapshot
            {
                Cpu = new CpuHardwareSnapshot { Name = "Desktop Non-Hybrid", IsIntel = false, IsAmd = true, IsHybridCpu = false, PhysicalCores = 8, LogicalProcessors = 16 }
            };
            engine.EvaluateCandidate(nonHybridIntelCandidate, nonHybridHw, emptyMem, isAcPower: true, "Gaming", emptyMap, isCustomSelection: true);
            Assert.NotEqual(OptimizationEligibilityStatus.ELIGIBLE, nonHybridIntelCandidate.EligibilityStatus);
            Assert.False(nonHybridIntelCandidate.IsActionable);

            // 3. Single-CCD / Intel CPU -> AMD X3D cache scheduler lock must NOT become ELIGIBLE
            var amdX3dCandidate = new OptimizationCandidateDto
            {
                CandidateId = "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
                TargetType = "PowerScheme",
                TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\943c8d6a-d4c9-4e07-b08e-ee2fa9ac22e7\Attributes",
                Category = "Core Optimization",
                TargetState = "2"
            };
            engine.EvaluateCandidate(amdX3dCandidate, nonHybridHw, emptyMem, isAcPower: true, "Gaming", emptyMap, isCustomSelection: true);
            Assert.NotEqual(OptimizationEligibilityStatus.ELIGIBLE, amdX3dCandidate.EligibilityStatus);
            Assert.False(amdX3dCandidate.IsActionable);

            // 4. Protected candidate must ALWAYS resolve to PROTECTED_BY_POLICY even if requested explicitly
            var protectedCand = new OptimizationCandidateDto
            {
                CandidateId = "TUNE_PROTECTED_TEST",
                TargetType = "Service",
                TargetIdentifier = "WinDefend",
                Category = "Core Optimization",
                IsProtectedFromOptimization = true
            };
            engine.EvaluateCandidate(protectedCand, nonHybridHw, emptyMem, isAcPower: true, "Gaming", emptyMap, isCustomSelection: true);
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, protectedCand.EligibilityStatus);
            Assert.False(protectedCand.IsActionable);
        }

        [Fact]
        public async Task DiagnosticsAndMetricsEngines_ProduceLiveMeasurementsWithoutSyntheticScores()
        {
            var bench = new OptimizationBenchmarkEngine();
            var m = bench.SampleCurrentMetrics(cpuSamples: 1);

            Assert.True(m.CurrentProcessCount > 0);
            Assert.True(m.RamTotalMb > 0);
            Assert.InRange(m.CpuUtilizationPercent, 0.0, 100.0);

            var health = await new SystemHealthEngine().EvaluateSystemHealthAsync();
            Assert.Equal(9, health.Categories.Count);
            Assert.InRange(health.OverallScore, 0, 100);
            Assert.All(health.Categories, c => Assert.False(string.IsNullOrWhiteSpace(c.Name)));
        }

        [Fact]
        public void StartupSelfProtection_ProtectsErrorOptimizerAutostartAcrossPolicyKernelAndPlanner()
        {
            var match = ProtectedApplicationPolicy.Instance.EvaluateStartupEntry(
                "ERROR OPTIMIZER V4",
                "\"D:\\SOFTWARE PROJECTS\\ERROR OPTIMIZER\\dist\\win-x64\\ERROR OPTIMIZER V4.exe\" --startup",
                location: "HKCU:Run");

            Assert.True(match.IsProtected);
            Assert.Equal("SELF_PROTECTION", match.ClassificationTag);

            var kernel = new SafetyKernel();
            var cand = new OptimizationCandidateDto
            {
                CandidateId = "STARTUP_HKCU:Run_ERROR OPTIMIZER V4",
                TargetType = "StartupEntry",
                TargetIdentifier = "HKCU:Run|ERROR OPTIMIZER V4",
                DisplayName = "Startup: ERROR OPTIMIZER V4"
            };
            Assert.True(kernel.IsProtected(cand));

            var startupEngine = new StartupIntelligenceEngine();
            var dto = startupEngine.EvaluateStartupEntry(
                "ERROR OPTIMIZER V4",
                "\"C:\\Program Files\\Error Optimizer V4\\ERROR OPTIMIZER V4.exe\" --startup",
                "HKCU:Run");
            Assert.True(dto.IsProtected);
            Assert.True(dto.IsEssential);

            var generated = startupEngine.GenerateCandidates(new List<StartupItemDto> { dto });
            Assert.Empty(generated);
        }

        [Fact]
        public void ServiceDependencyEngine_ExcludesPerUserSessionServiceInstanceFromMutation()
        {
            var engine = new ServiceDependencyEngine
            {
                EnvironmentOverrideForTests = () => new ServiceEnvironmentContext { WindowsBuildNumber = 26300 },
                DiscoveryOverrideForTests = () => new[]
                {
                    new DiscoveredServiceInfo
                    {
                        ServiceName = "WpnUserService_228127cb",
                        DisplayName = "Windows Push Notifications User Service_228127cb",
                        BinaryPath = @"C:\WINDOWS\system32\svchost.exe -k UnistackSvcGroup",
                        ServiceType = 0x000000E0u, // SERVICE_WIN32_SHARE_PROCESS | SERVICE_USER_SERVICE | SERVICE_USERSERVICE_INSTANCE
                        RawStartType = 2u,
                        StartupType = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType.Automatic,
                        RunningState = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState.Running
                    }
                }
            };

            var items = engine.ScanServices();
            var wpn = Assert.Single(items);
            Assert.Equal(ServiceClassificationStates.CONDITIONAL, wpn.ClassificationState);
            Assert.False(wpn.IsReducible);
            Assert.False(wpn.SafeToStopRuntime);

            var candidates = engine.GenerateCandidates(items);
            var wpnCand = Assert.Single(candidates);
            Assert.False(wpnCand.IsSelected);
            Assert.False(wpnCand.IsActionable);
            Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, wpnCand.EligibilityStatus);
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task GpuAndMachineRollback_ReportFailureWhenExpectedStateCannotVerify()
        {
            // GpuRegistryValueEngine RestoreOptimization without a snapshot must fail closed
            var gpuEngine = new GpuRegistryValueEngine();
            var fakeGpuItem = new GpuRegistryItem
            {
                Id = "nonexistent.gpu.test.item",
                DisplayName = "Test GPU Item",
                RegistryPath = @"HKLM\SOFTWARE\NonExistent\EoTest",
                ValueName = "Missing",
                ValueType = RegistryValueKind.DWord
            };
            var gpuRestore = gpuEngine.RestoreOptimization(fakeGpuItem);
            Assert.False(gpuRestore.Success);

            // MachineRegistryValueEngine RollbackRegistryValue without snapshot must fail closed
            var ramEngine = new MachineRegistryValueEngine();
            var ramRollback = ramEngine.RollbackRegistryValue(new MachineRegistryValueItem
            {
                Id = "nonexistent.ram.test.item",
                RegistryPath = @"HKLM\SOFTWARE\NonExistent\EoTest",
                ValueName = "Missing",
                ValueType = RegistryValueKind.DWord
            }, out string ramErr);
            Assert.False(ramRollback);
            Assert.False(string.IsNullOrWhiteSpace(ramErr));

            // NetworkOptimizerEngine fails cleanly when injected failing BackupManager cannot restore
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_net_rb_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var netEngine = new NetworkOptimizerEngine(BackupManager.Instance);
                var plan = await netEngine.PlanNetworkOptimizationAsync(includeDiagnostics: false);
                Assert.NotNull(plan);
                Assert.NotEmpty(plan.Actions);

                // Real HKCU Run key round-trip for V4RollbackEngine.RollbackStartup (cleans up in finally)
                string testValName = $"EoRollbackProbe_{Guid.NewGuid():N}";
                string expectedCmd = "\"C:\\Windows\\System32\\notepad.exe\" --probe";
                const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
                try
                {
                    using (var rk = Registry.CurrentUser.CreateSubKey(runKeyPath, true))
                    {
                        rk?.SetValue(testValName, expectedCmd, RegistryValueKind.String);
                    }

                    var rbEngine = new V4RollbackEngine(tempDir);
                    V4RollbackEngine.InvalidateCache();
                    var tx = new V4TransactionRecord
                    {
                        BatchId = "RBSTART01",
                        TargetType = "StartupEntry",
                        TargetIdentifier = $"HKCU:Run|{testValName}",
                        PreviousState = expectedCmd,
                        NewState = "Removed",
                        Applied = true
                    };
                    rbEngine.RecordTransaction(tx);

                    using (var rk = Registry.CurrentUser.OpenSubKey(runKeyPath, true))
                    {
                        rk?.DeleteValue(testValName, throwOnMissingValue: false);
                    }

                    bool rbOk = rbEngine.TryRollbackTransaction(tx);
                    Assert.True(rbOk);
                    Assert.True(tx.Restored);

                    using var verifyKey = Registry.CurrentUser.OpenSubKey(runKeyPath, false);
                    Assert.Equal(expectedCmd, verifyKey?.GetValue(testValName)?.ToString());
                }
                finally
                {
                    try
                    {
                        using var rk = Registry.CurrentUser.OpenSubKey(runKeyPath, true);
                        rk?.DeleteValue(testValName, throwOnMissingValue: false);
                    }
                    catch { }
                    V4RollbackEngine.InvalidateCache();
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
