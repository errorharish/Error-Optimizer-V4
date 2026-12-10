#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class PerformanceRegressionRemediationTests
    {
        private static string CreateTempDir(string prefix = "eo_remed_")
        {
            string dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteDirSafe(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "profiles")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "src")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Repository root not found.");
        }

        [Theory]
        [InlineData(@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode", "5")]
        [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode", "5")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption", "0")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\PreemptionLevel", "0")]
        [InlineData(@"HKCU\Software\Microsoft\Windows\DWM\MaxPreRenderedFrames", "1")]
        [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows DWM\MaxQueuedBuffers", "2")]
        [InlineData(@"HKCU\Software\Microsoft\Windows\DWM\MaxQueuedBuffers", "1")]
        [InlineData(@"HKLM\SOFTWARE\Microsoft\DirectX\MaxFrameLatency", "1")]
        [InlineData(@"HKCU\Software\Microsoft\Direct3D\MaxFrameLatency", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\PrerenderedFrames", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchLatency", "1")]
        [InlineData(@"HKCU\Software\Microsoft\Windows\DWM\ForceVsyncOff", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\PowerMizerEnable", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\IoPageLockLimit", "16777216")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\GlobalTimerResolutionRequests", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher", "0")]
        [InlineData(@"HKCU\Control Panel\Mouse\DoubleClickSpeed", "200")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", "20")]
        [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Search\PreventIndexingLowPriorityIO", "1")]
        public void P0_HardProtectAndSetRegistryValueHandler_BlockAllConfirmedRegressiveWrites(string target, string value)
        {
            Assert.True(HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out string reason),
                $"Expected regressive target '{target}={value}' to be blocked.");
            Assert.False(string.IsNullOrWhiteSpace(reason));

            var handler = new SetRegistryValueHandler(new NoOpRegistryManager());
            var entry = new OptimizationEntry
            {
                Id = "test.regressive",
                DisplayName = "Test Regressive",
                Category = "Registry",
                Action = "SetRegistryValue",
                Target = target,
                Value = value
            };

            Assert.Equal(TargetState.Protected, handler.CheckAvailability(entry, new EnvironmentContext()));
            var applyRes = handler.Apply(entry);
            Assert.Equal(ResultStatus.Protected, applyRes.Status);
        }

        [Theory]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache", "0")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive", "0")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff", "0")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher", "3")]
        [InlineData(@"HKCU\Control Panel\Mouse\DoubleClickSpeed", "500")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", "100")]
        public void P0_ValueAwareSafetyGuard_AllowsSafeWindowsDefaults(string target, string value)
        {
            Assert.False(HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out string reason),
                $"Safe desktop value '{target}={value}' was unexpectedly blocked: {reason}");
        }

        [Fact]
        public void P0_ApexSafetyAndAuthenticity_RejectRegressiveTargetsAndProtectedServices()
        {
            var safety = ApexSafetyValidator.Instance;
            Assert.False(safety.ValidateCandidate(new ApexCandidateDto
            {
                CandidateId = "t.overlay",
                ActionType = "SetRegistryValue",
                Target = @"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode",
                TargetValue = 5
            }, out _));

            Assert.False(safety.ValidateCandidate(new ApexCandidateDto
            {
                CandidateId = "t.wsearch",
                ActionType = "SetServiceStartup",
                Target = "WSearch",
                TargetValue = "Disabled"
            }, out _));

            Assert.False(safety.ValidateCandidate(new ApexCandidateDto
            {
                CandidateId = "t.sysmain",
                ActionType = "SetServiceStartup",
                Target = "SysMain",
                TargetValue = "Disabled"
            }, out _));

            Assert.False(ApexRuntimeServices.ValidateTargetAuthenticity(new ApexCandidateDto
            {
                CandidateId = "t.dpe",
                ActionType = "SetRegistryValue",
                Target = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingExecutive",
                TargetValue = 1
            }, new ApexHardwareProfileDto(), isLiveHost: false, out _));
        }

        [Fact]
        public void P0_HagsHandler_RequiresMinimum6GbVram()
        {
            var envLowVram = new EnvironmentContext { VramBytes = 4L * 1024 * 1024 * 1024 };
            envLowVram.HardwareProfile.HagsSupported = true;
            envLowVram.HardwareProfile.VRAM = 4L * 1024 * 1024 * 1024;

            var handler = new HagsConfigurationHandler();
            var avail = handler.CheckAvailability(new OptimizationEntry
            {
                Id = "test.hags",
                Action = "SetHags",
                Target = "HwSchMode",
                Value = 2
            }, envLowVram);

            Assert.Equal(TargetState.NotApplicable, avail);
        }

        [Fact]
        public void P0_ConflictEngine_DetectsBatteryWorkloadAndRegressiveConflicts()
        {
            var engine = OptimizationConflictEngine.Instance;
            Assert.True(engine.HasConflict("TUNE_CPU_CORE_PARKING_DISABLE", "Gaming", isAcPower: false, out _));
            Assert.True(engine.HasConflict("val.cpu.priority_separation", "VideoEditing", isAcPower: true, out _));
            Assert.True(engine.HasConflict("TUNE_GPU_NVIDIA_POWERMIZER", "Gaming", isAcPower: true, out _));
            Assert.True(engine.HasConflict("queue.mouclass_size.QUEUE_SIZE_20", "Gaming", isAcPower: true, out _));
        }

        [Fact]
        public void P1_GpuRegistryValueEngine_DisablesMpoAndPowerMizerEntriesFailClosed()
        {
            var items = new GpuRegistryValueEngine().ScanAllGpuOptimizations("Ultimate");
            string[] blockedIds =
            {
                "gpu.universal.overlay_test_mode",
                "gpu.nvidia.powermizer_enable",
                "gpu.nvidia.powermizer_level",
                "gpu.nvidia.perf_level_src",
                "gpu.nvidia.force_p2p"
            };

            foreach (var id in blockedIds)
            {
                var item = items.SingleOrDefault(i => i.Id == id);
                Assert.NotNull(item);
                Assert.Equal(RegistryValueStatus.NotApplicable, item!.Status);
                Assert.Equal(GpuOptimizationRisk.Unsupported, item.Risk);
                var (ok, msg) = new GpuRegistryValueEngine().ApplyOptimization(item);
                Assert.False(ok, $"Expected GPU entry '{id}' to fail closed, got success: {msg}");
            }
        }

        [Fact]
        public void P1_ProfileJsonAndFallback_ContainNoConfirmedHarmfulEntries()
        {
            string repoRoot = FindRepoRoot();
            string profilesDir = Path.Combine(repoRoot, "profiles");
            string[] forbiddenTargets =
            {
                "OverlayTestMode",
                "MaxPreRenderedFrames",
                "MaxQueuedBuffers",
                "MaxFrameLatency",
                "PrerenderedFrames",
                "HwSchLatency",
                "ForceVsyncOff",
                "PowerMizerEnable",
                "PowerMizerLevel",
                "PerfLevelSrc",
                "ForceP2P",
                "EnablePreemption",
                "PreemptionLevel",
                "DisablePagingExecutive",
                "LargeSystemCache",
                "GlobalTimerResolutionRequests",
                "DistributeTimers",
                "PreventIndexingLowPriorityIO",
                "IoPageLockLimit"
            };

            foreach (var file in Directory.GetFiles(profilesDir, "*.json"))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (!doc.RootElement.TryGetProperty("entries", out var entriesEl)) continue;
                foreach (var entry in entriesEl.EnumerateArray())
                {
                    string target = entry.TryGetProperty("target", out var t) ? (t.GetString() ?? "") : "";
                    string action = entry.TryGetProperty("action", out var a) ? (a.GetString() ?? "") : "";
                    if (action.Equals("SetServiceStartup", StringComparison.OrdinalIgnoreCase))
                    {
                        Assert.False(target.Equals("WSearch", StringComparison.OrdinalIgnoreCase) ||
                                     target.Equals("SysMain", StringComparison.OrdinalIgnoreCase),
                            $"Profile {Path.GetFileName(file)} must not disable service '{target}'.");
                    }
                    foreach (var bad in forbiddenTargets)
                    {
                        Assert.False(target.Contains(bad, StringComparison.OrdinalIgnoreCase),
                            $"Profile {Path.GetFileName(file)} contains forbidden target '{target}'.");
                    }
                }
            }

            // AfterEffectsTurbo must preserve Creative 24 (0x18) priority separation
            using var aeDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(profilesDir, "AfterEffectsTurbo.json")));
            var aeFg = aeDoc.RootElement.GetProperty("entries").EnumerateArray()
                .Single(e => e.GetProperty("id").GetString() == "ae.foreground");
            Assert.Equal(24, aeFg.GetProperty("value").GetInt32());

            // Fallback profiles should also omit removed unsafe defaults
            var repo = new ProfileRepository(Path.Combine(CreateTempDir("eo_missing_prof_"), "missing"));
            var aeFallback = repo.LoadResolvedProfile("AfterEffectsTurbo");
            Assert.DoesNotContain(aeFallback!.Entries, e => e.Id is "ae.sys.paging_exec" or "aaa.gpu.latency" or "pro.service.sysmain" or "apex.core.timer");
        }

        [Fact]
        public async Task P1_MasterRecommendationsAndCoordinator_ExcludeLargeCacheAndSyntheticCombining()
        {
            var recs = await MasterRecommendationEngine.Instance.GenerateRecommendationsAsync();
            Assert.DoesNotContain(recs, r => r.Id is "rec.reg.large_system_cache" or "rec.reg.disable_paging_exec" or "rec.profile.pro.page_combining" or "rec.ai.adaptive_ram_working_set_limiter");
            Assert.DoesNotContain(recs, r => r.OperationId is "tweak.ram.largesystemcache" or "tweak.ram.disablepagingexec");

            var execRes = await MasterExecutionCoordinator.Instance.ExecuteRecommendationAsync("rec.profile.pro.page_combining");
            Assert.False(execRes.Success);
            var dpeRes = await MasterExecutionCoordinator.Instance.ExecuteRecommendationAsync("rec.reg.disable_paging_exec");
            Assert.False(dpeRes.Success);
        }

        [Fact]
        public void P2_MemoryCleaners_SuppressStandbyPurgeUnderHealthyRamOrActiveWorkload()
        {
            // Catalog entry preserves Standby & does not fake Rollback(null)
            var memMeta = OptimizationCatalog.Instance.GetById("AI.DYNAMIC_WORKING_SET_TRIM");
            Assert.NotNull(memMeta);
            Assert.False(memMeta!.Rollback!(null));

            var diag = BiosOptimizer.Core.V4.Intelligence.MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
            if (diag.IsActiveWorkloadProtected || diag.PhysicalLoadPercent < 80.0)
            {
                var detail = new RamCleanupEngine().CleanWithDetails(CancellationToken.None);
                Assert.True(detail.Succeeded);
                Assert.Equal(0, detail.TotalReclaimedBytes);
                Assert.False(detail.StandbyPurged);
                Assert.False(detail.WorkingSetsTrimmed);
            }
        }

        [Fact]
        public void P2_CpuAffinityHandler_ProtectsSearchAndOsProcesses_AndRollbackRestoresDisposableProcessAffinity()
        {
            var handler = new CpuAffinityHandler();
            Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "SearchIndexer" }, new EnvironmentContext { PhysicalCoreCount = 8 }));
            Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "dwm" }, new EnvironmentContext { PhysicalCoreCount = 8 }));

            if (Environment.ProcessorCount < 2) return;

            string tempDir = CreateTempDir();
            using var helper = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 6 127.0.0.1 >nul",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            Assert.NotNull(helper);
            try
            {
                IntPtr originalMask = helper!.ProcessorAffinity;
                helper.ProcessorAffinity = new IntPtr(1);
                helper.Refresh();
                Assert.Equal(1L, (long)helper.ProcessorAffinity);

                var rb = new V4RollbackEngine(tempDir);
                string batchId = "AFF-TEST-" + Guid.NewGuid().ToString("N")[..6];
                rb.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "ProcessAffinity",
                    TargetIdentifier = $"PID:{helper.Id}:{helper.ProcessName}",
                    PreviousState = ((long)originalMask).ToString(),
                    NewState = "1"
                });

                bool ok = rb.RollbackBatch(batchId, out int restored, out int failed, out string err);
                Assert.True(ok, err);
                Assert.Equal(1, restored);
                Assert.Equal(0, failed);

                helper.Refresh();
                Assert.Equal((long)originalMask, (long)helper.ProcessorAffinity);
            }
            finally
            {
                try { if (!helper!.HasExited) helper.Kill(true); } catch { }
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public async Task P3_CoreUnparkingRegistry_SchedulingAlignment_AndTimersAreSafe()
        {
            // Core unparking metadata fixed from "0" -> "100"
            Assert.True(GlobalSystemSettingRegistry.Instance.TryGetPolicy(@"POWER:SUB_PROCESSOR\CPMINCORES", out var policy));
            Assert.Equal("100", policy.ApprovedOptimalValue);

            var allAssignments = GlobalOptimizationRegistry.Instance.GetAllAssignments();
            var maxPerfParking = allAssignments.Values.SingleOrDefault(m => m.CanonicalId == "opt.maxperf.core_unparking");
            Assert.NotNull(maxPerfParking);
            Assert.Equal("100", maxPerfParking!.OptimalValue);

            // AiMaxPerformanceProfile hybrid thermal headroom preserved while keeping 100% unparked cores
            var hybridSpec = AiMaxPerformanceProfile.Build(new AiMaxHardwareCapabilities(
                EfficiencyClassCount: 2, CpuVendor: "Intel", IsHybridCpu: true, IsLaptop: true, IsModernStandby: true));
            Assert.Equal(60u, hybridSpec.Single(s => s.Name == "Processor Idle Promote Threshold").Ac);
            Assert.Equal(40u, hybridSpec.Single(s => s.Name == "Processor Idle Demote Threshold").Ac);
            Assert.True(hybridSpec.Single(s => s.Name == "Class 0 Floor Performance").Ac < 100u);

            // One-Click BCD platform timer tweak is excluded fail-closed
            var oc = new OneClickOptimizationEngine();
            var plan = await oc.DiscoverPlanAsync();
            var bcd = plan.Actions.Single(a => a.Id == "bcd-platform-timers");
            Assert.Equal(OneClickActionStatus.NotApplicable, bcd.Status);
            Assert.False(bcd.IsSelected);

            // InputOptimizerEngine 0.5ms timer request fails closed
            var timerRes = await InputOptimizerEngine.Instance.RequestHighResolutionTimerAsync(0.5);
            Assert.False(timerRes.Success);

            // Scheduling alignment: Priority separation 0x26 desktop & 0x18 creative rendering; IoPageLockLimit N/A
            var machineItems = MachineRegistryValueEngine.Instance.ScanAllValues();
            var win32Item = machineItems.Single(i => i.Id == "val.cpu.priority_separation");
            Assert.Equal(0x26u, Convert.ToUInt32(win32Item.CandidateValueRaw));

            var ioLockItem = machineItems.Single(i => i.Id == "val.memory.io_page_lock_limit");
            Assert.Equal(RegistryValueStatus.NotApplicable, ioLockItem.Status);

            var creativeQuantum = OptimizationCatalog.Instance.GetById("CPU.QUANTUM_CREATIVE_RENDERING");
            Assert.Contains("0x18", creativeQuantum!.ReadTargetState!());
        }

        [Fact]
        public void P4_InputBuffersPreservedAt100_AndSearchProtected()
        {
            Assert.Equal(100u, new MouclassQueueSizeDetector().TargetDwordValue);
            Assert.Equal(100u, new KbdclassQueueSizeDetector().TargetDwordValue);
            Assert.Equal(100u, new MouhidQueueLengthDetector().TargetDwordValue);
            Assert.Equal(100u, new KbdhidQueueLengthDetector().TargetDwordValue);

            Assert.Equal(InputOptimizationState.Unsupported, new MouclassThreadPriorityDetector().DetectApplicability().ApplicabilityState);
            Assert.Equal(InputOptimizationState.Unsupported, new KbdclassThreadPriorityDetector().DetectApplicability().ApplicabilityState);
            Assert.Equal(InputOptimizationState.Unsupported, new HidPollingIntervalDetector().DetectApplicability().ApplicabilityState);

            Assert.True(HardProtectRegistry.IsServiceProtected("WSearch"));
            Assert.True(HardProtectRegistry.IsServiceProtected("SysMain"));
            Assert.True(HardProtectRegistry.IsProcessProtected("SearchIndexer.exe"));
        }

        [Fact]
        public async Task P5_RollbackHandlers_CoordinateV4AndRejectFakeSuccesses()
        {
            // Catalog items must never return fake true on null/missing previous backup state
            Assert.False(OptimizationCatalog.Instance.GetById("GAMING.MMCSS_GAMES_PRIORITY")!.Rollback!(null));
            Assert.False(OptimizationCatalog.Instance.GetById("DEBLOAT.DISABLE_WIDGETS_FEED")!.Rollback!(null));
            Assert.False(OptimizationCatalog.Instance.GetById("NETWORK.TCP_ACK_FREQUENCY_GAMING")!.Rollback!(null));

            // BackupManager coordinates V4RollbackEngine pending transactions and handles missing BCD/WMI safely
            string bmDir = CreateTempDir("eo_bm_p5_");
            string v4Dir = CreateTempDir("eo_v4_p5_");
            using var helper = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 6 127.0.0.1 >nul",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            Assert.NotNull(helper);
            try
            {
                IntPtr originalMask = helper!.ProcessorAffinity;
                if (Environment.ProcessorCount >= 2)
                {
                    helper.ProcessorAffinity = new IntPtr(1);
                    helper.Refresh();
                }

                var v4 = new V4RollbackEngine(v4Dir);
                v4.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "COORD-BATCH-1",
                    TargetType = "ProcessAffinity",
                    TargetIdentifier = $"PID:{helper.Id}:{helper.ProcessName}",
                    PreviousState = ((long)originalMask).ToString(),
                    NewState = "1"
                });

                var bm = new BackupManager(bmDir) { CoordinatedV4TransactionsDir = v4Dir };
                var restoreRes = await bm.RestoreFullSystemSnapshotAsync();
                Assert.True(restoreRes.Success, restoreRes.Message);
                Assert.True(restoreRes.RestoredCount >= 1);

                helper.Refresh();
                Assert.Equal((long)originalMask, (long)helper.ProcessorAffinity);

                // Verify unsupported WMI or missing BCD export fails honestly rather than returning true
                string missingBcd = Path.Combine(bmDir, "does_not_exist.bcd");
                var bcdTx = bm.CaptureTargetedGenericTweak(
                    "OneClick", "oneclick.bcd.snapshot", "BCD Snapshot", "System",
                    "BcdSnapshot", missingBcd, "Active", "BcdRestore", true, "SAFE",
                    targetKey: missingBcd, valueName: "BCD");
                var bcdRestore = await bm.RestoreSingleTransactionAsync(bcdTx.TransactionId);
                Assert.False(bcdRestore.Success);
            }
            finally
            {
                try { if (!helper!.HasExited) helper.Kill(true); } catch { }
                DeleteDirSafe(bmDir);
                DeleteDirSafe(v4Dir);
            }
        }

        private sealed class NoOpRegistryManager : IRegistryManager
        {
            public RegistryValueData? ReadValue(string hive, string path, string valueName) => null;
            public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type) => false;
            public bool DeleteValue(string hive, string path, string valueName) => false;
            public bool BackupValue(string hive, string path, string valueName, string backupFilePath) => false;
            public bool RestoreValue(string backupFilePath) => false;
        }
    }
}
