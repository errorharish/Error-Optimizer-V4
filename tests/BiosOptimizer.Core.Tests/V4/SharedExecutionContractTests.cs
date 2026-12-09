#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.CLI.Adapters;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [CollectionDefinition("SystemPerformanceOptimizerHooks", DisableParallelization = true)]
    public sealed class SystemPerformanceOptimizerHooksCollection { }

    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class SharedExecutionContractTests : IDisposable
    {
        private readonly string _tempDir;

        public SharedExecutionContractTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_contract_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            SystemPerformanceOptimizer.RegistryReadHook = null;
            SystemPerformanceOptimizer.RegistryWriteHook = null;
            SystemPerformanceOptimizer.PowerCfgRunnerHook = null;
            V4RollbackEngine.StateConflictCheckHook = null;
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch { }
        }

        private sealed class FakeUniversalEngine : IUniversalEligibilityEngine
        {
            public UniversalOptimizationPlanDto DebloatPlan { get; set; } = new() { ModuleId = "Debloat" };
            public Func<HashSet<string>?, UniversalExecutionResultDto>? OnExecute { get; set; }

            public UniversalOptimizationPlanDto EvaluateTierProfile(string tierId) => DebloatPlan;
            public UniversalOptimizationPlanDto EvaluateRegistryIntelligence() => new() { ModuleId = "RegistryIntelligence" };
            public UniversalOptimizationPlanDto EvaluateInputOptimizer() => new() { ModuleId = "InputOptimizer" };
            public UniversalOptimizationPlanDto EvaluateDebloater(CancellationToken ct = default) => DebloatPlan;
            public UniversalOptimizationPlanDto EvaluateOneClick() => new() { ModuleId = "OneClick" };

            public Task<UniversalExecutionResultDto> ExecutePlanAsync(
                string moduleId,
                HashSet<string>? selectedItemIds,
                bool dryRun = false,
                CancellationToken ct = default)
            {
                return Task.FromResult(OnExecute != null
                    ? OnExecute(selectedItemIds)
                    : new UniversalExecutionResultDto { ModuleId = moduleId, Status = "COMPLETED" });
            }
        }

        private sealed class FakeDebloatHostAdapter : IInstalledAppHostAdapter
        {
            public WindowsOsInfoDto DetectWindowsVersion() => new()
            {
                OsName = "Windows 11",
                Version = "10.0.22631.4000",
                BuildNumber = 22631,
                DisplayVersion = "23H2",
                Edition = "Windows 11 Pro",
                Architecture = "X64",
                IsWindows11 = true,
                IsSupportedOs = true
            };
            public IReadOnlyList<RegistryUninstallRecord> ReadRegistryUninstallEntries() => Array.Empty<RegistryUninstallRecord>();
            public IReadOnlyList<RunningProcessSample> GetRunningProcesses() => Array.Empty<RunningProcessSample>();
            public bool FileExists(string path) => false;
            public Task<UninstallExecResult> ExecuteProcessAsync(string filePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
                Task.FromResult(new UninstallExecResult(true, 0, "OK", "", false));
        }

        private sealed class NullPkgManager : IPackageManager
        {
            public List<InstalledPackage> GetInstalledPackages() => new();
            public InstalledPackage? GetPackage(string name) => null;
            public InstalledPackage? GetPackage(string name, bool activeUserOnly = true) => null;
            public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };
            public bool RemovePackage(string fullName, bool allUsers = false) => false;
            public bool RestorePackage(string familyName) => false;
        }

        [Fact]
        public void SharedAggregateStates_ComputesCanonicalStatesTruthfully()
        {
            Assert.Equal(SharedAggregateStates.Completed, SharedAggregateStates.ComputeAggregateState(2, 1, 0, 0, 0, 0));
            Assert.Equal(SharedAggregateStates.PartiallyCompleted, SharedAggregateStates.ComputeAggregateState(2, 0, 1, 0, 0, 0));
            Assert.Equal(SharedAggregateStates.PartiallyCompleted, SharedAggregateStates.ComputeAggregateState(0, 1, 0, 0, 1, 0));
            Assert.Equal(SharedAggregateStates.Failed, SharedAggregateStates.ComputeAggregateState(0, 0, 1, 0, 0, 0));
            Assert.Equal(SharedAggregateStates.Failed, SharedAggregateStates.ComputeAggregateState(0, 0, 0, 0, 0, 1));
            Assert.Equal(SharedAggregateStates.PendingReboot, SharedAggregateStates.ComputeAggregateState(0, 0, 0, 1, 0, 0));
            Assert.Equal(SharedAggregateStates.NoEligibleOperations, SharedAggregateStates.ComputeAggregateState(0, 0, 0, 0, 0, 0));
        }

        [Fact]
        public void TargetExecutionCoordinator_SerializesConcurrentAccessPerTargetAndAllowsDistinctTargets()
        {
            string targetA = $"REG:HKLM\\SOFTWARE\\TEST\\{Guid.NewGuid():N}";
            string targetB = $"REG:HKLM\\SOFTWARE\\TEST\\{Guid.NewGuid():N}";

            using var leaseA = TargetExecutionCoordinator.Instance.TryAcquire(targetA, TimeSpan.FromMilliseconds(500));
            Assert.NotNull(leaseA);

            // Second attempt on the exact same target must fail while held
            var competingA = TargetExecutionCoordinator.Instance.TryAcquire(targetA, TimeSpan.FromMilliseconds(40));
            Assert.Null(competingA);

            // Independent target must still succeed immediately
            using var leaseB = TargetExecutionCoordinator.Instance.TryAcquire(targetB, TimeSpan.FromMilliseconds(200));
            Assert.NotNull(leaseB);

            leaseA.Dispose();

            // Re-acquiring after disposal succeeds immediately
            using var reacquiredA = TargetExecutionCoordinator.Instance.TryAcquire(targetA, TimeSpan.FromMilliseconds(200));
            Assert.NotNull(reacquiredA);
        }

        [Fact]
        public void ExecutionDiagnosticFormatter_PopulatesMandatoryForensicContractFields()
        {
            var rec = ExecutionDiagnosticFormatter.BuildRecord(
                operationId: "debloat.privacy.telemetry_keys",
                engine: "Debloat",
                passNumber: 1,
                canonicalTarget: @"REG:HKLM\SOFTWARE\POLICIES\MICROSOFT\WINDOWS\DATACOLLECTION\ALLOWTELEMETRY",
                exactResource: @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry",
                requiredPermissions: "Administrator",
                eligibilityState: "ELIGIBLE",
                eligibilityReason: "Enterprise/Pro policy key writable",
                preState: "3",
                executionMethod: "SetRegistryValue",
                postState: "3",
                readbackVerified: false,
                readbackDetail: "Access denied writing policy key",
                nativeErrorCode: string.Empty,
                errorMessage: "Win32 Registry write error (0x80070005): Access is denied",
                finalState: "FAILED",
                durationMs: 14);

            Assert.Equal("debloat.privacy.telemetry_keys", rec.OperationId);
            Assert.Equal("Debloat", rec.Engine);
            Assert.False(string.IsNullOrWhiteSpace(rec.AuthoritativeOwner));
            Assert.Equal("0x80070005", rec.NativeErrorCode);
            Assert.Equal("FAILED", rec.FinalState);
            Assert.False(rec.ReadbackVerified);
            Assert.False(string.IsNullOrWhiteSpace(rec.ExecutionIdentity));
            Assert.False(string.IsNullOrWhiteSpace(rec.OsBuild));
            Assert.False(string.IsNullOrWhiteSpace(rec.HardwareContext));
            Assert.Equal(14, rec.DurationMs);
        }

        [Fact]
        public void SystemPerformanceOptimizer_CapturesExceptionAndDoesNotSwallowFailure()
        {
            var rollback = new V4RollbackEngine(Path.Combine(_tempDir, "tx"));
            var optimizer = new SystemPerformanceOptimizer(rollback);

            SystemPerformanceOptimizer.RegistryWriteHook = (_, _, _, _) =>
            {
                throw new UnauthorizedAccessException("Simulated registry ACL block");
            };

            bool ok = optimizer.ApplySingleCandidate("TUNE_MMCSS_RESPONSIVENESS", "BATCH-ERR-1");
            Assert.False(ok);

            var (errCode, errMsg) = optimizer.GetLastExecutionError();
            Assert.False(string.IsNullOrWhiteSpace(errCode));
            Assert.Contains("Simulated registry ACL block", errMsg);
        }

        [Fact]
        public void InputOptimizer_BuildCanonicalExecutionSummary_MapsPartialFailureWithoutFalseOptimal()
        {
            var planBefore = new InputOptimizationPlan
            {
                Actions = new List<InputOptimizationAction>
                {
                    new() { Id = "keyboard.delay", Name = "Keyboard Delay", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardDelay", CurrentValue = "1", TargetValue = "0", Status = "APPLICABLE", Reason = "Eligible" },
                    new() { Id = "queue.mouclass_size", Name = "Mouse Data Queue Size", TechnicalLocation = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", CurrentValue = "100", TargetValue = "50", Status = "APPLICABLE", Reason = "Eligible" }
                }
            };

            var txAfter = new InputOptimizerTransaction
            {
                TransactionId = "TX-INP-01",
                Items = new List<InputTransactionItem>
                {
                    new() { OptimizationId = "keyboard.delay", BeforeState = "1", AfterState = "0", State = InputOptimizationState.Verified, ApplyResult = "SUCCESS", ExecutionIdentity = @"DOMAIN\User", TargetSid = "S-1-5-21-1" },
                    new() { OptimizationId = "queue.mouclass_size", BeforeState = "100", AfterState = "100", State = InputOptimizationState.Failed, ApplyResult = "FAILED", FailureReason = "Write failed (0x80070005): Access denied", NativeErrorCode = "0x80070005", ExecutionIdentity = @"NT AUTHORITY\SYSTEM", TargetSid = "S-1-5-21-1" }
                }
            };

            var ops = new List<InputOptimizerEngine.InputApplyOperationPayload>
            {
                new("keyboard.delay", "keyboard.delay", "Keyboard Delay", "succeeded", false, false, "VERIFIED", "0", "0", true, "VERIFIED", "Confirmed via SPI readback: 0", "Optimization applied and verified", @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardDelay", "1", "0", "", "S-1-5-21-1", @"DOMAIN\User", "Eligible"),
                new("queue.mouclass_size", "queue.mouclass_size", "Mouse Data Queue Size", "failed", false, false, "FAILED", "100", "50", false, "FAILED", "Write failed (0x80070005): Access denied", "Write failed (0x80070005): Access denied", @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", "100", "100", "0x80070005", "S-1-5-21-1", @"NT AUTHORITY\SYSTEM", "Eligible")
            };

            var (aggregate, records) = InputOptimizerEngine.BuildCanonicalExecutionSummary(planBefore, txAfter, ops);

            Assert.Equal(SharedAggregateStates.PartiallyCompleted, aggregate);
            Assert.Equal(2, records.Count);
            Assert.Equal("OPTIMIZED", records[0].FinalState);
            Assert.True(records[0].ReadbackVerified);
            Assert.Equal("FAILED", records[1].FinalState);
            Assert.False(records[1].ReadbackVerified);
            Assert.Equal("0x80070005", records[1].NativeErrorCode);
        }

        [Fact]
        public async Task UnifiedDebloatService_NonAdminCaller_RejectsHklmAndPreservesHkcuEligibility()
        {
            var fakeEngine = new FakeUniversalEngine();
            fakeEngine.DebloatPlan.Items.Add(new UniversalOptimizationItemDto
            {
                Id = "debloat.privacy.telemetry_keys",
                Name = "Disable Telemetry",
                Category = "Privacy",
                Action = "SetRegistryValue",
                Target = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection\AllowTelemetry",
                EligibilityState = EligibilityState.ELIGIBLE,
                RequiresAdmin = true
            });
            fakeEngine.DebloatPlan.Items.Add(new UniversalOptimizationItemDto
            {
                Id = "debloat.registry.suggestions",
                Name = "Disable Suggestions",
                Category = "Windows UI",
                Action = "SetRegistryValue",
                Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager\SubscribedContent-338388Enabled",
                EligibilityState = EligibilityState.ELIGIBLE,
                RequiresAdmin = false
            });
            fakeEngine.OnExecute = ids => new UniversalExecutionResultDto
            {
                ModuleId = "Debloat",
                Operations = new List<UniversalOptimizationItemDto>
                {
                    new()
                    {
                        Id = "debloat.registry.suggestions",
                        Name = "Disable Suggestions",
                        Category = "Windows UI",
                        Action = "SetRegistryValue",
                        Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager\SubscribedContent-338388Enabled",
                        ExecutionState = ExecutionState.VERIFIED,
                        FinalResult = FinalResultState.APPLIED_AND_VERIFIED,
                        Reason = "Verified disabled in HKCU"
                    }
                }
            };

            var appsSvc = new InstalledApplicationsService(new NullPkgManager(), new FakeDebloatHostAdapter());
            var svc = new UnifiedDebloatService(fakeEngine, appsSvc);

            var resp = await svc.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
            {
                CallerIsElevated = false,
                SelectedItemIds = new List<string> { "debloat.privacy.telemetry_keys", "debloat.registry.suggestions" }
            });

            Assert.Equal(SharedAggregateStates.PartiallyCompleted, resp.AggregateState);
            Assert.Equal("PARTIAL", resp.Status);
            Assert.Equal(1, resp.BlockedCount);
            Assert.Equal(0, resp.FailedCount);
            Assert.Equal(1, resp.VerifiedCount);
            Assert.Contains(resp.Operations, o => o.Id == "debloat.privacy.telemetry_keys" && o.Outcome == "BLOCKED" && o.Message.Contains("elevation", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(resp.Operations, o => o.Id == "debloat.registry.suggestions" && o.Outcome == "APPLIED_AND_VERIFIED");
        }
    }
}
