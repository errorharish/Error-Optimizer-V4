#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("RamRegistrySerial")]
    public sealed class SvcHostSplitThresholdAuthoritativeTests : IDisposable
    {
        private readonly string _tempSnapshotDir;

        public SvcHostSplitThresholdAuthoritativeTests()
        {
            _tempSnapshotDir = Path.Combine(Path.GetTempPath(), "eo_ram_auth_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempSnapshotDir);
            MachineRegistryValueEngine.ResetTestHooks();
            MachineRegistryValueEngine.SnapshotDirectoryOverrideForTests = _tempSnapshotDir;
        }

        public void Dispose()
        {
            MachineRegistryValueEngine.Instance.SetHardwareProfileProvider(null);
            MachineRegistryValueEngine.ResetTestHooks();
            try { if (Directory.Exists(_tempSnapshotDir)) Directory.Delete(_tempSnapshotDir, true); } catch { }
        }

        private static string FindRepositoryRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "profiles")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "src")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        [Fact]
        public void SingleAuthoritativeOwner_IsRegisteredExclusivelyUnderRamRegistryValues()
        {
            const string canonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SVCHOSTSPLITTHRESHOLDINKB";
            const string rawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\SvcHostSplitThresholdInKB";

            bool foundSetting = GlobalSystemSettingRegistry.Instance.TryGetPolicy(canonicalTarget, out var policy);
            Assert.True(foundSetting);
            Assert.NotNull(policy);
            Assert.Equal("RAM Registry Values", policy!.AuthoritativeCategory);
            Assert.Equal("val.svchost.split_threshold", policy.CanonicalOptimizationId);

            bool foundOwner = GlobalOptimizationRegistry.Instance.TryGetOwner(canonicalTarget, out string ownerEngine);
            Assert.True(foundOwner);
            Assert.Equal("RAM Registry Values", ownerEngine);
            Assert.True(GlobalOptimizationRegistry.Instance.GetAllAssignments().TryGetValue(canonicalTarget, out var regMeta));
            Assert.Equal("RAM Registry Values", regMeta!.OwningCategory);
            Assert.Equal("val.svchost.split_threshold", regMeta.CanonicalId);

            Assert.Equal(
                OptimizationEngineDomain.RamRegistryValues,
                OptimizationSettingOwnership.Instance.GetOwnerForTarget(rawTarget));
        }

        [Fact]
        public async Task DuplicateCatalogPlannerAndProfileEntries_AreRemoved_WhileOtherRamOptimizationsRemainIntact()
        {
            // 1. OptimizationCatalog must NOT contain duplicate RAM.DYNAMIC_SVCHOST_THRESHOLD
            Assert.Null(OptimizationCatalog.Instance.GetById("RAM.DYNAMIC_SVCHOST_THRESHOLD"));

            // Unrelated RAM catalog optimizations must remain present
            Assert.NotNull(OptimizationCatalog.Instance.GetById("RAM.DISABLE_PAGING_EXECUTIVE"));
            Assert.NotNull(OptimizationCatalog.Instance.GetById("RAM.LARGE_SYSTEM_CACHE"));

            // 2. MaximumPerformancePlanner must NOT emit duplicate TUNE_SVCHOST_SPLIT_THRESHOLD
            var planner = new MaximumPerformancePlanner();
            var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Unified");
            Assert.DoesNotContain(plan.Candidates, c =>
                c.CandidateId.Equals("TUNE_SVCHOST_SPLIT_THRESHOLD", StringComparison.OrdinalIgnoreCase) ||
                c.TargetIdentifier.Contains("SvcHostSplitThresholdInKB", StringComparison.OrdinalIgnoreCase));

            // 3. No JSON profile directly writes HKLM\...\SvcHostSplitThresholdInKB
            string repoRoot = FindRepositoryRoot();
            string profilesDir = Path.Combine(repoRoot, "profiles");
            foreach (string jsonFile in Directory.GetFiles(profilesDir, "*.json", SearchOption.AllDirectories))
            {
                string raw = File.ReadAllText(jsonFile);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        string target = entry.TryGetProperty("target", out var tProp) && tProp.ValueKind == JsonValueKind.String
                            ? (tProp.GetString() ?? string.Empty)
                            : string.Empty;
                        Assert.False(
                            target.Contains("SvcHostSplitThresholdInKB", StringComparison.OrdinalIgnoreCase),
                            $"Duplicate SvcHostSplitThresholdInKB writer found in profile '{jsonFile}'.");
                    }
                }
            }
        }

        [Fact]
        public void RamTierCalculation_ComputesPhysicalRamGbTimes1024Squared_AndLocksMismatchedSelections()
        {
            var engine = MachineRegistryValueEngine.Instance;

            long[] tiersGb = { 4, 8, 12, 16, 24, 32, 48, 64, 96, 128 };
            foreach (long gb in tiersGb)
            {
                var profile = new HardwareProfile { InstalledRamGb = gb, RamTotalGb = gb - 0.2, WindowsVersion = "Windows 11" };
                bool ok = engine.TryResolveDetectedRamTier(profile, out _, out long matchedTier, out uint dwordVal, out _);
                Assert.True(ok, $"Expected {gb} GB tier to resolve cleanly.");
                Assert.Equal(gb, matchedTier);
                Assert.Equal((uint)(gb * 1024L * 1024L), dwordVal);
            }

            // Explicit prompt example: 16 GB == 16,777,216 KB == 0x01000000
            Assert.True(engine.TryResolveDetectedRamTier(
                new HardwareProfile { InstalledRamGb = 16, RamTotalGb = 15.8 },
                out _, out long tier16, out uint kb16, out _));
            Assert.Equal(16L, tier16);
            Assert.Equal(16_777_216u, kb16);
            Assert.Equal(0x01000000u, kb16);

            // Missing/unavailable hardware telemetry fails closed
            Assert.False(engine.TryResolveDetectedRamTier(null, out _, out _, out _, out _));
            Assert.False(engine.TryResolveDetectedRamTier(new HardwareProfile { InstalledRamGb = 0, RamTotalGb = 0 }, out _, out _, out _, out _));
        }

        [Fact]
        public void RamRegistryValues_ApplyReadbackIdempotencyAndRollback_WorkAndDelegatedHandlerEnforcesLock()
        {
            var engine = MachineRegistryValueEngine.Instance;
            object? regValue = 0x00380000; // Initial Windows default (~3.5 GB)
            int writeCount = 0;

            engine.SetHardwareProfileProvider(() => new HardwareProfile
            {
                InstalledRamGb = 16.0,
                RamTotalGb = 15.8,
                WindowsVersion = "Windows 11 Pro"
            });

            MachineRegistryValueEngine.RegistryReadHookForTests = (subKey, valName) =>
                (true, regValue, regValue == null ? RegistryValueKind.Unknown : RegistryValueKind.DWord);
            MachineRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, kind) =>
            {
                writeCount++;
                regValue = val;
            };
            MachineRegistryValueEngine.RegistryDeleteHookForTests = (subKey, valName) =>
            {
                writeCount++;
                regValue = null;
            };

            // Scan retains all 5 independent RAM Registry Values items
            var allItems = engine.ScanAllValues();
            Assert.Equal(5, allItems.Count);
            Assert.Contains(allItems, i => i.Id == "val.svchost.split_threshold");
            Assert.Contains(allItems, i => i.Id == "val.cpu.priority_separation");
            Assert.Contains(allItems, i => i.Id == "val.mmcss.system_responsiveness");
            Assert.Contains(allItems, i => i.Id == "val.network.throttling_index");
            Assert.Contains(allItems, i => i.Id == "val.memory.io_page_lock_limit");

            // Mismatched manual selection (e.g., 64 GB on a 16 GB host) must be rejected by both Engine and Handler!
            bool rejected = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", kbOverride: 67_108_864, ramGbOverride: null, out _, out string rejectMsg);
            Assert.False(rejected);
            Assert.Contains("INELIGIBLE", rejectMsg, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, writeCount);

            var handler = new SvchostSplitThresholdHandler();
            var mismatchResult = handler.Apply(new OptimizationEntry { Value = "0x04000000", DisplayName = "Mismatch Test" });
            Assert.Equal(ResultStatus.Failed, mismatchResult.Status);
            Assert.Equal(0, writeCount);

            // Authoritative apply for 16 GB writes 16,777,216 (0x01000000) and verifies readback
            var handlerOk = handler.Apply(new OptimizationEntry { Value = "0x01000000", DisplayName = "16 GB Calibration" });
            Assert.Equal(ResultStatus.Success, handlerOk.Status);
            Assert.Equal(1, writeCount);
            Assert.Equal(16_777_216, Convert.ToInt32(regValue));

            // Repeat apply is idempotent (AlreadyOptimized, ZERO extra writes)
            var repeatResult = handler.Apply(new OptimizationEntry { Value = "16777216", DisplayName = "16 GB Calibration" });
            Assert.Equal(ResultStatus.AlreadyOptimized, repeatResult.Status);
            Assert.Equal(1, writeCount);

            // Rollback restores exact pre-optimization value (0x00380000)
            var currentItem = engine.ScanAllValues().Single(i => i.Id == "val.svchost.split_threshold");
            Assert.True(engine.RollbackRegistryValue(currentItem, out string rbMsg), rbMsg);
            Assert.Equal(0x00380000, Convert.ToInt32(regValue));
        }

        [Fact]
        public void RamRegistryValues_RollbackDeletesValueWhenOriginallyUnset()
        {
            var engine = MachineRegistryValueEngine.Instance;
            object? regValue = null; // Originally unset in HKLM
            int deleteCount = 0;

            engine.SetHardwareProfileProvider(() => new HardwareProfile
            {
                InstalledRamGb = 32.0,
                RamTotalGb = 31.8,
                WindowsVersion = "Windows 11"
            });

            MachineRegistryValueEngine.RegistryReadHookForTests = (_, _) =>
                (true, regValue, regValue == null ? RegistryValueKind.Unknown : RegistryValueKind.DWord);
            MachineRegistryValueEngine.RegistryWriteHookForTests = (_, _, val, _) => regValue = val;
            MachineRegistryValueEngine.RegistryDeleteHookForTests = (_, _) =>
            {
                deleteCount++;
                regValue = null;
            };

            Assert.True(engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", kbOverride: null, ramGbOverride: null, out var applied, out string applyMsg), applyMsg);
            Assert.NotNull(applied);
            Assert.Equal(33_554_432, Convert.ToInt32(regValue));

            Assert.True(engine.RollbackRegistryValue(applied!, out string rbMsg), rbMsg);
            Assert.Equal(1, deleteCount);
            Assert.Null(regValue);
        }
    }

    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class SvcHostSplitThresholdSystemOptimizerBlockTests
    {
        [Fact]
        public void SystemPerformanceOptimizer_FailsClosedOnObsoleteSvcHostCandidate()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_svchost_block_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var writes = new List<(string SubKey, string ValueName, object Value)>();

            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (subKey, valName, val, _) =>
                    writes.Add((subKey, valName, val));

                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));
                bool ok = optimizer.ApplySingleCandidate("TUNE_SVCHOST_SPLIT_THRESHOLD", "V4-SVCHOST-BLOCK");

                Assert.False(ok);
                Assert.DoesNotContain(writes, w => w.ValueName.Equals("SvcHostSplitThresholdInKB", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
