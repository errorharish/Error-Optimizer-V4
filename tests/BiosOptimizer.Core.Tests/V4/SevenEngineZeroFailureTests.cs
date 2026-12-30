#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;
using LegacyUniversalEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class SevenEngineZeroFailureTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _tempDir;
        private readonly Func<string, string?>? _prevLiveHook;
        private readonly Func<string, string, string, (bool Handled, object? Value, string ErrorCode)>? _prevRegRead;
        private readonly Func<string, string, string, object?, RegistryValueKind, (bool Handled, bool Success, string ErrorCode, string ErrorDetail)>? _prevRegWrite;
        private readonly Func<RegistryHive, string, string, (bool Handled, object? Value)>? _prevApexRead;
        private readonly Func<string, string, object?, RegistryValueKind, (bool Success, string Message)>? _prevApexWrite;

        public SevenEngineZeroFailureTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_zero_fail_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _prevLiveHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            _prevRegRead = RegistryTweakEngine.RegistryReadHookForTests;
            _prevRegWrite = RegistryTweakEngine.RegistryWriteHookForTests;
            _prevApexRead = ApexCatalogBuilder.RegistryReadHookForTests;
            _prevApexWrite = ApexOptimizationExecutor.RegistryWriteHookForTests;
            GpuRegistryValueEngine.ResetTestHooks();
            GpuRegistryValueEngine.SnapshotDirectoryOverrideForTests = _tempDir;
        }

        public void Dispose()
        {
            GlobalAppliedStateManager.LiveValueOverrideHook = _prevLiveHook;
            RegistryTweakEngine.RegistryReadHookForTests = _prevRegRead;
            RegistryTweakEngine.RegistryWriteHookForTests = _prevRegWrite;
            ApexCatalogBuilder.RegistryReadHookForTests = _prevApexRead;
            ApexOptimizationExecutor.RegistryWriteHookForTests = _prevApexWrite;
            GpuRegistryValueEngine.ResetTestHooks();
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private sealed class ThrowingBackupManager : IBackupManager
        {
            public event Action<BackupTransaction>? TransactionRecorded { add { } remove { } }
            public string BeginBatchTransaction(string profileId, string profileName, string category) => throw new IOException("Simulated unwritable vault.");
            public BackupTransaction RecordTransaction(BackupTransaction transaction) => throw new IOException("Simulated unwritable vault.");
            public bool CommitBatchTransaction(string batchTransactionId) => false;
            public BackupTransaction CaptureRegistryTweak(string profileName, string optimizationName, string hive, string subKey, string valueName, object? oldValue, string oldType, object? targetValue, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureServiceTweak(string profileName, string serviceName, string previousStartup, string newStartup, string previousState, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CapturePowerPlanTweak(string profileName, string planName, string previousGuid, string newGuid, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureInputTweak(string profileName, string optimizationName, string targetSetting, object? previousValue, object? newValue, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureNetworkTweak(string profileName, string settingName, string targetInterface, object? previousValue, object? newValue, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureStorageCleanup(string profileName, string categoryName, long reclaimedBytes, int filesDeleted, List<string> targetPaths, bool wasQuarantined = false, string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureMemoryRuntime(string profileName, long ramReclaimedMb, string loadBefore, string loadAfter, string details, string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureSystemRepair(string profileName, string operationName, string beforeState, string afterState, string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CaptureGenericTweak(string profileName, string optimizationId, string name, string category, string operationType, string beforeState, string afterState, string rollbackMethod, bool canRollback, string riskLevel = "SAFE", string? parentBatchId = null) =>
                throw new IOException("Simulated backup vault write failure.");
            public BackupTransaction CreateApplicationSnapshot(string name, string? notes = null) =>
                throw new IOException("Simulated application snapshot failure.");
            public (bool Valid, string Reason) ValidateTransactionIntegrity(string transactionId) => (false, "Simulated failure.");
            public Task<RestoreResult> RestoreSingleTransactionAsync(string transactionId, System.Threading.CancellationToken ct = default) => Task.FromResult(new RestoreResult());
            public Task<RestoreResult> RestoreProfileAsync(string profileName, System.Threading.CancellationToken ct = default) => Task.FromResult(new RestoreResult());
            public Task<RestoreResult> RestoreFullSystemSnapshotAsync(System.Threading.CancellationToken ct = default) => Task.FromResult(new RestoreResult());
            public Task<bool> CreateSystemRestorePointAsync(string description, System.Threading.CancellationToken ct = default) => Task.FromResult(false);
            public List<BackupTransaction> GetAllTransactions() => new();
            public List<BackupTransaction> GetRecentTransactions(int limit = 150) => new();
            public List<BackupTransaction> GetTransactionsPaginated(int offset, int limit, out int totalCount) { totalCount = 0; return new(); }
            public List<ProfileBackupGroup> GetProfileBackupGroups(bool includeTransactions = true) => new();
            public void InvalidateCache() { }
            public BackupSummaryStats GetSummaryStats() => new();
            public BackupTransaction? GetTransactionById(string transactionId) => null;
            public bool DeleteTransaction(string transactionId) => false;
            public (int Deleted, int Skipped, int Failed, long FreedBytes) DeleteTransactions(IEnumerable<string> transactionIds) => (0, 0, 0, 0);
            public (int Deleted, int Skipped, int Failed, long FreedBytes) DeleteAllApplicationBackups() => (0, 0, 0, 0);
            public void ClearOldBackups(int retentionDays) { }
            public bool CreateSystemRestorePoint(string description) => false;
            public bool BackupRegistryState(IEnumerable<string> registryPaths) => false;
            public bool BackupServiceState(IEnumerable<string> serviceNames) => false;
            public bool LogKilledProcesses(IEnumerable<string> processPaths) => false;
            public bool RestoreAll() => false;
            public bool BackupRegistryValue(string owner, string registryKey, string valueName, object oldValue, string oldType, object targetValue, string result) => false;
            public bool RestoreByOwner(string owner) => false;
        }

        [Fact]
        public void PartitionQualified_IsolatesValidItemsAndRejectsAllUnqualifiedGatesIndependently()
        {
            var candidates = new[]
            {
                new PreflightCandidateRequest
                {
                    CandidateId = "valid.item",
                    DisplayName = "Valid HKCU Preference",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo",
                    ProposedValue = "1",
                    IsSelected = true,
                    IsApplicable = true,
                    RequiresAdmin = false,
                    DependenciesMet = true,
                    HasExecutionHandler = true,
                    SupportsBackup = true,
                    SupportsReadback = true
                },
                new PreflightCandidateRequest
                {
                    CandidateId = "blocked.hardprotect",
                    DisplayName = "Blocked StorPort Idle",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Services\stornvme\Parameters\Device\IdlePowerMode",
                    ProposedValue = "0",
                    IsSelected = true,
                    IsApplicable = true,
                    RequiresAdmin = false,
                    DependenciesMet = true,
                    HasExecutionHandler = true,
                    SupportsBackup = true,
                    SupportsReadback = true
                },
                new PreflightCandidateRequest
                {
                    CandidateId = "blocked.elevation",
                    DisplayName = "Unelevated HKLM Setting",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\System\PublishUserActivities",
                    ProposedValue = "0",
                    IsSelected = true,
                    IsApplicable = true,
                    RequiresAdmin = true,
                    DependenciesMet = true,
                    HasExecutionHandler = true,
                    SupportsBackup = true,
                    SupportsReadback = true
                },
                new PreflightCandidateRequest
                {
                    CandidateId = "blocked.no_verify",
                    DisplayName = "Unverifiable Action",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKCU\Software\Example\Unverifiable",
                    ProposedValue = "1",
                    IsSelected = true,
                    IsApplicable = true,
                    RequiresAdmin = false,
                    DependenciesMet = true,
                    HasExecutionHandler = true,
                    SupportsBackup = true,
                    SupportsReadback = false
                }
            };

            var (qualified, blocked) = EnginePreflightValidator.PartitionQualified("RegistryIntelligence", candidates, callerIsElevated: false, enforceOwnership: true);

            Assert.Single(qualified);
            Assert.Contains("valid.item", qualified);
            Assert.Equal(3, blocked.Count);
            Assert.Contains(blocked, b => b.CandidateId == "blocked.hardprotect" && b.Gate == "SafetyKernel");
            Assert.Contains(blocked, b => b.CandidateId == "blocked.elevation" && b.Gate == "Elevation");
            Assert.Contains(blocked, b => b.CandidateId == "blocked.no_verify" && b.Gate == "BackupAndReadback");
        }

        [Fact]
        public async Task RegistryIntelligence_MixedBatch_ExecutesValidWithoutAborting_DetectsMismatchAndBackupFailure()
        {
            const string validKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\LaunchTo";
            string canValid = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", validKey);
            GlobalAppliedStateManager.Instance.RecordRollback(canValid, "2");

            var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [validKey] = 2
            };
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                can.Equals(canValid, StringComparison.OrdinalIgnoreCase) ? store[validKey]?.ToString() : null;
            RegistryTweakEngine.RegistryReadHookForTests = (root, subKey, valName) =>
                store.TryGetValue($@"{root}\{subKey}\{valName}", out var val) ? (true, val, "0x00000000") : (true, null, string.Empty);

            // Part 1: Backup failure must abort before mutating
            bool writeCalledOnBackupFail = false;
            RegistryTweakEngine.RegistryWriteHookForTests = (_, _, _, _, _) =>
            {
                writeCalledOnBackupFail = true;
                return (true, true, "0x00000000", "Hooked");
            };
            var throwingEngine = new RegistryTweakEngine(new ThrowingBackupManager());
            var bkFailRes = await throwingEngine.ExecuteRegistryTweaksAsync(
                new List<string> { "tweak.explorer.launch_to_this_pc" },
                acquireCoordinatorLocks: true,
                dryRun: false);
            Assert.False(bkFailRes.Success);
            Assert.False(writeCalledOnBackupFail);
            Assert.Contains(bkFailRes.Operations, o => o.State == "BACKUP_FAILED");

            // Part 2: Readback mismatch must fail verification honestly (zero false success)
            RegistryTweakEngine.RegistryWriteHookForTests = (_, _, _, _, _) => (true, true, "0x00000000", "Dropped write");
            var engine = new RegistryTweakEngine(BackupManager.Instance);
            var mismatchRes = await engine.ExecuteRegistryTweaksAsync(
                new List<string> { "tweak.explorer.launch_to_this_pc" },
                acquireCoordinatorLocks: true,
                dryRun: false);
            Assert.False(mismatchRes.Success);
            Assert.Equal(1, mismatchRes.FailedCount);
            Assert.Contains(mismatchRes.Operations, o => o.VerificationResult == "VERIFICATION_FAILED");

            // Part 3: Mixed batch [valid item + SafetyKernel blocked item] must exclude blocked item & apply/verify valid item
            GlobalAppliedStateManager.Instance.RecordRollback(canValid, "2");
            store[validKey] = 2;
            RegistryTweakEngine.RegistryWriteHookForTests = (root, subKey, valName, val, _) =>
            {
                store[$@"{root}\{subKey}\{valName}"] = val;
                return (true, true, "0x00000000", "Written");
            };
            var mixedRes = await engine.ExecuteRegistryTweaksAsync(
                new List<string> { "tweak.explorer.launch_to_this_pc", "tweak.storage.nvme_storport_idle" },
                acquireCoordinatorLocks: true,
                dryRun: false);
            Assert.True(mixedRes.Success, mixedRes.Message);
            Assert.Equal(1, mixedRes.VerifiedCount);
            Assert.Equal(1, mixedRes.SkippedCount);
            Assert.Equal("1", store[validKey]?.ToString());

            // Cleanup
            GlobalAppliedStateManager.Instance.RecordRollback(canValid, "2");
        }

        [Fact]
        public async Task ApexOptimization_BackupInitFailureAbortsBeforeWrite_AndRuntimeOptimalSkipsMutation()
        {
            const string audioTarget = @"HKCU\Software\Microsoft\Multimedia\Audio\UserDuckingPreference";
            string canAudio = GlobalOptimizationRegistry.NormalizeTarget("SetRegistryValue", audioTarget);
            GlobalAppliedStateManager.Instance.RecordRollback(canAudio, "0");

            var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"Software\Microsoft\Multimedia\Audio\UserDuckingPreference"] = 0
            };
            ApexCatalogBuilder.RegistryReadHookForTests = (_, subKey, valName) =>
                store.TryGetValue($@"{subKey}\{valName}", out var v) ? (true, v) : (true, null);
            GlobalAppliedStateManager.LiveValueOverrideHook = can =>
                can.Equals(canAudio, StringComparison.OrdinalIgnoreCase) ? store[@"Software\Microsoft\Multimedia\Audio\UserDuckingPreference"]?.ToString() : null;

            int writeCount = 0;
            ApexOptimizationExecutor.RegistryWriteHookForTests = (tgt, _, val, _) =>
            {
                writeCount++;
                store[@"Software\Microsoft\Multimedia\Audio\UserDuckingPreference"] = val;
                return (true, "Written");
            };

            // Backup init failure aborts cleanly before mutation
            var bkFail = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions
                {
                    IsCustomSelection = true,
                    SelectedCandidateIds = new List<string> { "apex.audio.communications_ducking_off" }
                },
                backupInitOverride: (string _, out string err) =>
                {
                    err = "Simulated snapshot storage error.";
                    return false;
                });
            Assert.False(bkFail.Success);
            Assert.Equal("BACKUP_INITIALIZATION_FAILED", bkFail.VerificationStatus);
            Assert.Equal(0, writeCount);

            // Runtime change to already-optimal between scan and write skips mutation (ALREADY_OPTIMAL)
            // First read during plan sees "0"; live readback immediately before write sees "3"
            int readCalls = 0;
            ApexCatalogBuilder.RegistryReadHookForTests = (_, subKey, valName) =>
            {
                if (subKey.EndsWith(@"Multimedia\Audio", StringComparison.OrdinalIgnoreCase))
                {
                    readCalls++;
                    return (true, readCalls >= 2 ? 3 : 0);
                }
                return (true, null);
            };
            var runtimeOptimal = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions
                {
                    IsCustomSelection = true,
                    SelectedCandidateIds = new List<string> { "apex.audio.communications_ducking_off" }
                });
            Assert.True(runtimeOptimal.Success, runtimeOptimal.ErrorMessage);
            Assert.Equal(0, writeCount);
            Assert.Equal(1, runtimeOptimal.ActionsAlreadyOptimal);

            GlobalAppliedStateManager.Instance.RecordRollback(canAudio, "0");
        }

        [Fact]
        public async Task CoreOptimization_PartialOrUnverifiedExecution_NeverReportsSuccessTrue()
        {
            var planner = new MaximumPerformancePlanner();
            var plan = await planner.GeneratePlanAsync(1, "Gaming");
            var twoEligible = plan.Candidates.Where(c => c.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE).Take(2).ToList();
            if (twoEligible.Count < 2)
                return;

            var executor = new MaximumPerformanceExecutor(planner: planner)
            {
                TestCandidateApplyHandler = _ => true,
                VerifierOverrideForTests = c =>
                    c.CandidateId == twoEligible[0].CandidateId
                        ? (true, "Verified")
                        : (false, "Simulated readback mismatch")
            };

            var res = await executor.ExecuteAdaptiveOptimizationAsync(
                maxPasses: 1,
                workloadProfile: "Gaming",
                isCustomSelection: true,
                selectedCandidateIds: twoEligible.Select(c => c.CandidateId).ToList(),
                callerIsElevated: true);

            Assert.False(res.Success);
            Assert.Equal(OptimizationResultStates.PARTIALLY_CONVERGED, res.ResultState);
            Assert.Equal(1, res.ActionsVerifiedCount);
            Assert.Equal(1, res.ActionsNoEffectCount);
        }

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

        [Fact]
        public async Task AllSevenEngines_PreExecutionQualification_ProducesCleanPlanMetadata()
        {
            var root = AppContext.BaseDirectory;
            var uEngine = new LegacyUniversalEligibilityEngine(
                new ProfileRepository(root),
                null!,
                new ActionRegistry(),
                BackupManager.Instance,
                new StubPackageManager(),
                null!);

            var inputPlan = uEngine.EvaluateInputOptimizer();
            var regPlan = uEngine.EvaluateRegistryIntelligence();
            var gpuPlan = GpuRegistryValueEngine.Instance.EvaluateGpuOptimizationPlan("Normal", forceRescan: true);
            var biosPlan = uEngine.EvaluateTierProfile("BiosSafe");
            var debloatPlan = uEngine.EvaluateDebloater();
            var apexPlan = await ApexOptimizationEngine.Instance.PlanAsync(new ApexExecutionOptions());

            var corePlanner = new MaximumPerformancePlanner();
            var corePlan = await corePlanner.GeneratePlanAsync(1, "Unified");
            var coreEligible = corePlan.Candidates.Count(c => c.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE);
            var coreOptimal = corePlan.Candidates.Count(c => c.IsAlreadyOptimal || c.EligibilityStatus == OptimizationEligibilityStatus.ALREADY_OPTIMAL);
            var coreExcluded = corePlan.Candidates.Count - coreEligible - coreOptimal;

            _output.WriteLine($"LIVE_PLAN_COUNTS InputLatency: total={inputPlan.TotalCatalogCount} eligible={inputPlan.EligibleCount} optimal={inputPlan.AlreadyOptimizedCount} excluded={inputPlan.IneligibleCount}");
            _output.WriteLine($"LIVE_PLAN_COUNTS RegistryIntelligence: total={regPlan.TotalCatalogCount} eligible={regPlan.EligibleCount} optimal={regPlan.AlreadyOptimizedCount} excluded={regPlan.IneligibleCount}");
            _output.WriteLine($"LIVE_PLAN_COUNTS GpuRegistryValues: total={gpuPlan.TotalCatalogCount} eligible={gpuPlan.EligibleCount} optimal={gpuPlan.AlreadyOptimizedCount} excluded={gpuPlan.IneligibleCount}");
            _output.WriteLine($"LIVE_PLAN_COUNTS CoreOptimization: total={corePlan.Candidates.Count} eligible={coreEligible} optimal={coreOptimal} excluded={coreExcluded}");
            _output.WriteLine($"LIVE_PLAN_COUNTS Debloat: total={debloatPlan.TotalCatalogCount} eligible={debloatPlan.EligibleCount} optimal={debloatPlan.AlreadyOptimizedCount} excluded={debloatPlan.IneligibleCount}");
            _output.WriteLine($"LIVE_PLAN_COUNTS BiosSafe: total={biosPlan.TotalCatalogCount} eligible={biosPlan.EligibleCount} optimal={biosPlan.AlreadyOptimizedCount} excluded={biosPlan.IneligibleCount}");
            _output.WriteLine($"LIVE_PLAN_COUNTS ApexOptimization: total={apexPlan.Candidates.Count} eligible={apexPlan.EligibleCount} optimal={apexPlan.AlreadyOptimalCount} excluded={apexPlan.Candidates.Count - apexPlan.EligibleCount - apexPlan.AlreadyOptimalCount}");

            Assert.Equal("InputLatency", inputPlan.ModuleId);
            Assert.Equal("RegistryIntelligence", regPlan.ModuleId);
            Assert.Equal("GpuRegistryValues", gpuPlan.ModuleId);
            Assert.Equal("BiosSafe", biosPlan.ModuleId);
            Assert.Equal("Debloat", debloatPlan.ModuleId);
            Assert.Equal("Apex", apexPlan.SelectedProfile);
            Assert.Equal(gpuPlan.TotalCatalogCount, gpuPlan.Items.Count + gpuPlan.ExcludedItems.Count);
        }

        [Fact]
        public async Task RegistryTweakEngine_SupportsEntraIdSids_AndExcludesProtectedTargets()
        {
            Assert.True(RegistryTweakEngine.IsUserProfileSid("S-1-5-21-1234567890-123456789-123456789-1001"));
            Assert.True(RegistryTweakEngine.IsUserProfileSid("S-1-12-1-1234567890-123456789-123456789-1001"));
            Assert.False(RegistryTweakEngine.IsUserProfileSid("S-1-12-1-1234567890-123456789-123456789-1001_Classes"));
            Assert.False(RegistryTweakEngine.IsUserProfileSid(".DEFAULT"));
            Assert.False(RegistryTweakEngine.IsUserProfileSid("S-1-5-18"));

            var engine = new RegistryTweakEngine(BackupManager.Instance);
            var plan = await engine.PlanRegistryTweakAsync();
            Assert.DoesNotContain(plan.Tweaks, item =>
                string.Equals(item.Applicability, "APPLICABLE", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Id, "tweak.storage.nvme_storport_idle", StringComparison.OrdinalIgnoreCase));
        }
    }
}
