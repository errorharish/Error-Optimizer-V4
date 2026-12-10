#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class BackendPerformanceRegressionFixTests
    {
        private static string CreateTempRollbackDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eo_v4_perf_reg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteDirSafe(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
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
            throw new DirectoryNotFoundException("Could not locate repository root containing profiles/ and src/.");
        }

        [Fact]
        public void HarmfulPerformanceTweaks_FailClosedAndNeverEmitRegressiveRegistryMutations()
        {
            string tempDir = CreateTempRollbackDir();
            var recordedWrites = new List<(string SubKey, string ValueName, object Value, RegistryValueKind Kind)>();

            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (subKey, valName, newVal, kind) =>
                {
                    recordedWrites.Add((subKey, valName, newVal, kind));
                };

                var rollback = new V4RollbackEngine(tempDir);
                var optimizer = new SystemPerformanceOptimizer(rollback);

                string[] blockedCandidateIds =
                {
                    "TUNE_GPU_DWM_PRESENTATION",
                    "TUNE_CORE_DWM_FRAME_LATENCY_WAITABLE_OBJECT",
                    "TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST",
                    "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF",
                    "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY",
                    "TUNE_STORAGE_SSD_PREFETCH_DISABLE",
                    "TUNE_REG_DISABLE_PAGING_EXEC",
                    "TUNE_SYSTEM_HIGH_PRECISION_TIMER",
                    "TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT",
                    "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
                    "TUNE_CORE_MEMORY_DIRTY_PAGE_WRITEBACK_PACING",
                    "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION",
                    "TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING",
                    "TUNE_GPU_NVIDIA_POWERMIZER"
                };

                foreach (string candidateId in blockedCandidateIds)
                {
                    bool result = optimizer.ApplySingleCandidate(
                        candidateId,
                        batchId: "V4-PERF-FIX-CHECK",
                        isEmulatorActive: false,
                        workloadProfile: "Unified");

                    Assert.False(result, $"Expected '{candidateId}' to fail closed, but it returned true.");
                }

                Assert.Empty(recordedWrites);
                Assert.DoesNotContain(recordedWrites, w => w.ValueName.Equals("OverlayTestMode", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(recordedWrites, w => w.ValueName.Equals("PowerThrottlingOff", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(recordedWrites, w => w.ValueName.Equals("EnablePrefetcher", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(recordedWrites, w => w.ValueName.Equals("DisablePagingExecutive", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(recordedWrites, w => w.SubKey.Contains("NvCplHorizontalPageFiles", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public async Task MaximumPerformancePlanner_DoesNotAutoSelectRegressiveCandidates()
        {
            var planner = new MaximumPerformancePlanner();
            var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Unified");

            string[] mustNotBeAutoSelected =
            {
                "TUNE_VISUAL_EFFECTS_PERFORMANCE",
                "TUNE_CORE_VISUAL_WINDOW_ANIMATIONS",
                "TUNE_GPU_DWM_PRESENTATION",
                "TUNE_STORAGE_SSD_PREFETCH_DISABLE",
                "TUNE_GPU_DXGI_FLIP_MODEL_VRR",
                "TUNE_SYSTEM_HIGH_PRECISION_TIMER",
                "TUNE_EMULATOR_HOST_POWER_THROTTLING_OFF",
                "TUNE_CORE_TIMER_INTERRUPT_ALIGNMENT",
                "TUNE_CORE_PROCESS_IDLE_EFFICIENCY_POLICY",
                "TUNE_CORE_EMULATOR_GPU_COMPOSITING_BOOST",
                "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK",
                "TUNE_CORE_CPU_SETS_WORKLOAD_ISOLATION",
                "TUNE_CORE_MEM_PAGE_FAULT_WORKING_SET_SMOOTHING",
                "TUNE_GPU_HYBRID_DISCRETE_PREFERENCE"
            };

            foreach (string candidateId in mustNotBeAutoSelected)
            {
                var candidate = plan.Candidates.SingleOrDefault(c => c.CandidateId == candidateId);
                if (candidate != null)
                {
                    Assert.False(candidate.IsSelected,
                        $"Candidate '{candidateId}' should not be auto-selected in plan generation.");
                }
            }
        }

        [Fact]
        public async Task RegistryTweakEngine_MarksGpuPreemptionDisableIneligible()
        {
            var engine = new RegistryTweakEngine(BackupManager.Instance);
            var response = await engine.PlanRegistryTweakAsync();
            var preemptionTweak = response.Tweaks.SingleOrDefault(t => t.Id == "tweak.gpu.preemption");

            Assert.NotNull(preemptionTweak);
            Assert.NotEqual("APPLICABLE", preemptionTweak!.Applicability);
            Assert.NotEqual("RECOMMENDED", preemptionTweak.Status);
        }

        [Fact]
        public async Task OptimizationCatalog_And_InputOptimizer_AreAlignedAndPreserveEcoQos()
        {
            var hw = HardwareDetectionService.Instance.GetSnapshot(false);

            var throttlingMeta = OptimizationCatalog.Instance.GetById("POWER.DISABLE_POWER_THROTTLING");
            Assert.NotNull(throttlingMeta);
            var throttlingEval = throttlingMeta!.Evaluator(hw);
            Assert.Equal(OptimizationAuditStatus.NotApplicable, throttlingEval.Status);

            var mouseQueueMeta = OptimizationCatalog.Instance.GetById("INPUT.MOUSE_QUEUE_SIZE_100");
            var kbdQueueMeta = OptimizationCatalog.Instance.GetById("INPUT.KEYBOARD_QUEUE_SIZE_100");
            Assert.NotNull(mouseQueueMeta);
            Assert.NotNull(kbdQueueMeta);
            Assert.Equal("100", mouseQueueMeta!.ReadTargetState());
            Assert.Equal("100", kbdQueueMeta!.ReadTargetState());

            var hidDetector = new HidPollingIntervalDetector();
            Assert.Equal("EXPERIMENTAL", hidDetector.Risk);
            Assert.Equal(InputVerificationMode.PostRebootReadback, hidDetector.VerificationMode);

            var inputEngine = new InputOptimizerEngine(BackupManager.Instance);
            var plan = await inputEngine.PlanInputOptimizationAsync(callerIsElevated: true, profile: "CompetitiveGaming");
            Assert.DoesNotContain(plan.Actions, a => a.Id == "input.hid.polling_interval_calibrate");
        }

        [Fact]
        public void ProfileJsonCatalogs_ParseCleanly_AndContainNoConfirmedRegressiveTweaks()
        {
            string repoRoot = FindRepositoryRoot();
            string profilesDir = Path.Combine(repoRoot, "profiles");

            string ultimateRaw = File.ReadAllText(Path.Combine(profilesDir, "Ultimate.json"));
            using (var doc = JsonDocument.Parse(ultimateRaw))
            {
                var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                var dblClick = entries.SingleOrDefault(t => t.GetProperty("id").GetString() == "ult.reg.doubleclickspeed");
                Assert.Equal(JsonValueKind.Object, dblClick.ValueKind);
                Assert.Equal("500", dblClick.GetProperty("value").GetString());

                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "ultimate.compositor.dwm_latency_buffer_bypass");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "ultimate.cpu.intel_thread_director_bias");
            }

            string maxPerfRaw = File.ReadAllText(Path.Combine(profilesDir, "MaximumPerformance.json"));
            using (var doc = JsonDocument.Parse(maxPerfRaw))
            {
                var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.registry.prefetch.ssd");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.cpu.heterogeneous_unpark_min_100");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.cpu.intel_thread_director_pcore_lock");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.gpu.dx12_shader_cache_expansion");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.emulator.ecoqos_power_throttling_off");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.gpu.dedicated_vram_segment_reserve");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "maxperf.bottleneck.gpu_bound_preemption_tuning");
            }

            string apexRaw = File.ReadAllText(Path.Combine(profilesDir, "Apex.json"));
            using (var doc = JsonDocument.Parse(apexRaw))
            {
                var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "apex.power.throttling_disable");
            }

            string proRaw = File.ReadAllText(Path.Combine(profilesDir, "Pro.json"));
            using (var doc = JsonDocument.Parse(proRaw))
            {
                var entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "pro.cpu.power_plan_heterogeneous_thread_scheduling_policy");
                Assert.DoesNotContain(entries, t => t.GetProperty("id").GetString() == "pro.cpu.thread_director_hints");
            }
        }

        [Fact]
        public void WindowsShellAndCreativeWorkloads_AreStrictlyProtectedAgainstThrottling()
        {
            string[] shellProtectNames =
            {
                "StartMenuExperienceHost",
                "ShellExperienceHost",
                "SearchHost",
                "TextInputHost",
                "ctfmon",
                "explorer",
                "dwm"
            };

            foreach (string procName in shellProtectNames)
            {
                var verdict = AudioAndHardwareProtectionEngine.Instance.EvaluateProcess(999999, procName, null, null);
                Assert.True(verdict.IsProtected,
                    $"Windows Shell process '{procName}' must be protected by AudioAndHardwareProtectionEngine (Category={verdict.Category}).");
            }

            var safetyKernel = new SafetyKernel();
            string[] allProtectedNames =
            {
                "StartMenuExperienceHost",
                "ShellExperienceHost",
                "SearchHost",
                "TextInputHost",
                "ctfmon",
                "explorer",
                "dwm",
                "AfterFX",
                "Adobe Premiere Pro",
                "Resolve",
                "CapCut",
                "Topaz Video AI",
                "Topaz Photo AI"
            };

            foreach (string procName in allProtectedNames)
            {
                bool kernelProtected = safetyKernel.IsProtected(new OptimizationCandidateDto
                {
                    TargetType = "Process",
                    TargetIdentifier = procName
                });
                bool audioOrShellProtected = AudioAndHardwareProtectionEngine.Instance.EvaluateProcess(999999, procName, null, null).IsProtected;
                Assert.True(kernelProtected || audioOrShellProtected,
                    $"Process '{procName}' must be protected by SafetyKernel or AudioAndHardwareProtectionEngine.");
            }

            // Live non-destructive check against explorer.exe if running in the current desktop session.
            var explorerProc = Process.GetProcessesByName("explorer").FirstOrDefault();
            if (explorerProc != null)
            {
                using (explorerProc)
                {
                    var outcome = MaximumPerformanceExecutor.ReduceProcessBackgroundFootprintDetailed(explorerProc.Id, explorerProc.ProcessName);
                    // Invariant: the shell is never modified. Any Skipped* outcome is a refusal, including the
                    // foreground-window guard, which fires whenever explorer owns the interactive foreground.
                    Assert.True(
                        outcome.Status is MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedSession0Protected
                        or MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedAccessDenied
                        or MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedElevatedPriority
                        or MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedIdentityOrExited,
                        $"Live Windows Shell 'explorer' must never be throttled (got {outcome.Status}: {outcome.Message}).");
                }
            }
        }

        [Fact]
        public void LegacyRecovery_RestoresVerifiedBackupFirst_AndIsIdempotentOnRepeat()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                DateTime t0 = DateTime.UtcNow.AddDays(-5);

                // Earliest verified original backups
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-1",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Control Panel\Mouse\DoubleClickSpeed",
                    PreviousState = "450",
                    NewState = "200",
                    Timestamp = t0,
                    Restored = false
                });
                // Repeat run that overwrote PreviousState with "200" (must not obscure earliest "450"!)
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-2",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Control Panel\Mouse\DoubleClickSpeed",
                    PreviousState = "200",
                    NewState = "200",
                    Timestamp = t0.AddDays(1),
                    Restored = false
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-1",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode",
                    PreviousState = "VALUE_DID_NOT_EXIST",
                    NewState = "5",
                    Timestamp = t0,
                    Restored = false
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-1",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption",
                    PreviousState = "VALUE_DID_NOT_EXIST",
                    NewState = "0",
                    Timestamp = t0,
                    Restored = false
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-1",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff",
                    PreviousState = "0",
                    NewState = "1",
                    Timestamp = t0,
                    Restored = false
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH-1",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher",
                    PreviousState = "2",
                    NewState = "0",
                    Timestamp = t0,
                    Restored = false
                });

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"HKCU\Control Panel\Mouse\DoubleClickSpeed"] = "200",
                    [@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"] = "5",
                    [@"HKLM\SOFTWARE\Microsoft\Windows\DWM\OverlayTestMode"] = "VALUE_DID_NOT_EXIST",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption"] = "0",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\PreemptionLevel"] = "VALUE_DID_NOT_EXIST",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\PreemptionLevel"] = "VALUE_DID_NOT_EXIST",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"] = "1",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"] = "0",
                    [@"HKCU\Control Panel\Mouse\UnrelatedUserPref"] = "KeepMeIntact"
                };
                int writeCount = 0;

                var opts = new LegacyRecoveryOptions
                {
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (key, targetVal, _) =>
                    {
                        writeCount++;
                        liveReg[key] = targetVal;
                        return (true, liveReg[key], string.Empty);
                    }
                };

                var report1 = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.True(report1.AllSucceededOrSafelySkipped);
                Assert.Equal(5, report1.RestoredCount);
                Assert.Equal(13, report1.AlreadyCorrectCount); // 3 original + 6 complete-elimination + 4 U3 policies absent = default; absent LargeSystemCache (default "0") is not AlreadyCorrect without ownership evidence
                Assert.Equal(5, writeCount);
                Assert.Equal("450", liveReg[@"HKCU\Control Panel\Mouse\DoubleClickSpeed"]);
                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"]);
                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption"]);
                Assert.Equal("0", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"]);
                Assert.Equal("2", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"]);
                Assert.Equal("KeepMeIntact", liveReg[@"HKCU\Control Panel\Mouse\UnrelatedUserPref"]);

                var dblItem = report1.Items.Single(i => i.TargetIdentifier == @"HKCU\Control Panel\Mouse\DoubleClickSpeed");
                Assert.Equal(LegacyRecoveryStatus.Restored, dblItem.Status);
                Assert.Equal(LegacyRecoverySource.VerifiedBackup, dblItem.Source);
                Assert.NotNull(dblItem.TransactionId);

                // Recovery transactions must be recorded and superseded legacy transactions marked Restored=true
                var allTxs = rollback.GetTransactions();
                Assert.Contains(allTxs, t => t.BatchId == report1.RecoveryBatchId && t.Applied && t.NewState == "450");
                Assert.All(allTxs.Where(t => t.BatchId.StartsWith("OLD-BATCH-", StringComparison.Ordinal)), t => Assert.True(t.Restored));

                // Second run must be 100% idempotent with ZERO mutations!
                writeCount = 0;
                var report2 = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal(0, writeCount);
                Assert.Equal(0, report2.RestoredCount);
                Assert.Equal(18, report2.AlreadyCorrectCount);
            }
            finally
            {
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void LegacyRecovery_UsesDocumentedSafeDefaultsWhenOwnershipConfirmedWithoutCleanBackup()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                // Simulate repeated legacy EO optimization where PreviousState == HarmfulValue (no clean backup)
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "APEX_REPEAT",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode",
                    PreviousState = "5",
                    NewState = "5"
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "APEX_REPEAT",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Control Panel\Mouse\DoubleClickSpeed",
                    PreviousState = "200",
                    NewState = "200"
                });

                // Simulate GlobalAppliedState ownership for PowerThrottlingOff & PreemptionLevel & EnablePrefetcher
                var appliedRecords = new List<GlobalAppliedTargetRecord>
                {
                    new()
                    {
                        CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\POWER\POWERTHROTTLING\POWERTHROTTLINGOFF",
                        CanonicalId = "maxperf.emulator.ecoqos_power_throttling_off",
                        PreviousValue = "1",
                        IntendedValue = "1"
                    },
                    new()
                    {
                        CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\SCHEDULER\PREEMPTIONLEVEL",
                        CanonicalId = "maxperf.bottleneck.gpu_bound_preemption_tuning",
                        PreviousValue = "0",
                        IntendedValue = "0"
                    },
                    new()
                    {
                        CanonicalTarget = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SESSION MANAGER\MEMORY MANAGEMENT\PREFETCHPARAMETERS\ENABLEPREFETCHER",
                        CanonicalId = "maxperf.registry.prefetch.ssd",
                        PreviousValue = "0",
                        IntendedValue = "0"
                    }
                };

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"] = "5",
                    [@"HKCU\Control Panel\Mouse\DoubleClickSpeed"] = "200",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"] = "1",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\PreemptionLevel"] = "0",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"] = "0"
                };

                var opts = new LegacyRecoveryOptions
                {
                    AppliedStateProvider = () => appliedRecords,
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (key, targetVal, _) =>
                    {
                        liveReg[key] = targetVal;
                        return (true, targetVal, string.Empty);
                    }
                };

                var report = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal(5, report.RestoredCount);
                Assert.All(report.Items.Where(i => i.Status == LegacyRecoveryStatus.Restored), i =>
                {
                    Assert.True(i.EoOwnershipDetected);
                    Assert.Equal(LegacyRecoverySource.DocumentedPolicyDefault, i.Source);
                });

                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"]);
                Assert.Equal("500", liveReg[@"HKCU\Control Panel\Mouse\DoubleClickSpeed"]);
                Assert.Equal("0", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"]);
                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\PreemptionLevel"]);
                Assert.Equal("3", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"]);
            }
            finally
            {
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void LegacyRecovery_NeverOverwritesUserCustomizedOrUnownedSettings()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                // Even if an old backup existed for DoubleClickSpeed (450 -> 200), if user later changed it to 350, NEVER overwrite it!
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-BATCH",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKCU\Control Panel\Mouse\DoubleClickSpeed",
                    PreviousState = "450",
                    NewState = "200"
                });

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Customized after EO ran:
                    [@"HKCU\Control Panel\Mouse\DoubleClickSpeed"] = "350",
                    // External / third-party OverlayTestMode=5 and PowerThrottlingOff=1 with ZERO EO ownership:
                    [@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"] = "5",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"] = "1",
                    // User-customized prefetcher = 2 with ZERO EO ownership:
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"] = "2"
                };
                int writeCount = 0;

                var report = rollback.RecoverLegacyHarmfulSettings(new LegacyRecoveryOptions
                {
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (key, targetVal, _) =>
                    {
                        writeCount++;
                        liveReg[key] = targetVal;
                        return (true, targetVal, string.Empty);
                    }
                });

                Assert.Equal(0, writeCount);
                Assert.Equal(0, report.RestoredCount);
                Assert.Equal(LegacyRecoveryStatus.SkippedUnknownOriginal,
                    report.Items.Single(i => i.TargetIdentifier == @"HKCU\Control Panel\Mouse\DoubleClickSpeed").Status);
                Assert.Equal(LegacyRecoveryStatus.SkippedUnknownOriginal,
                    report.Items.Single(i => i.TargetIdentifier == @"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode").Status);
                Assert.Equal(LegacyRecoveryStatus.SkippedUnknownOriginal,
                    report.Items.Single(i => i.TargetIdentifier == @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff").Status);
                Assert.Equal(LegacyRecoveryStatus.SkippedUnknownOriginal,
                    report.Items.Single(i => i.TargetIdentifier == @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher").Status);

                Assert.Equal("350", liveReg[@"HKCU\Control Panel\Mouse\DoubleClickSpeed"]);
                Assert.Equal("5", liveReg[@"HKCU\Software\Microsoft\Windows\DWM\OverlayTestMode"]);
                Assert.Equal("1", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"]);
                Assert.Equal("2", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters\EnablePrefetcher"]);
            }
            finally
            {
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void LegacyRecovery_RollsBackOnWriteOrReadbackVerificationFailure_AndHonorsUnsupported()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-FAIL-BATCH",
                    TargetType = "Registry",
                    TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff",
                    PreviousState = "0",
                    NewState = "1"
                });

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"] = "1"
                };

                var report = rollback.RecoverLegacyHarmfulSettings(new LegacyRecoveryOptions
                {
                    SupportEvaluator = target => target.Contains("EnablePrefetcher", StringComparison.OrdinalIgnoreCase)
                        ? (false, "Unsupported storage controller policy")
                        : (true, "Supported"),
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (key, targetVal, _) =>
                    {
                        liveReg[key] = targetVal;
                        // Simulate readback verification mismatch on initial recovery write to "0", then verify clean rollback back to "1".
                        if (targetVal == "0")
                            return (true, "999", "Simulated readback mismatch");
                        return (true, targetVal, string.Empty);
                    }
                });

                var ptItem = report.Items.Single(i => i.TargetIdentifier == @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff");
                Assert.Equal(LegacyRecoveryStatus.Failed, ptItem.Status);
                Assert.Equal("1", liveReg[@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling\PowerThrottlingOff"]);
                Assert.Equal("1", ptItem.VerifiedFinalValue);

                var prefetchItem = report.Items.Single(i => i.SettingName == "EnablePrefetcher");
                Assert.Equal(LegacyRecoveryStatus.Unsupported, prefetchItem.Status);
            }
            finally
            {
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void LegacyRecovery_PreservesRegistryJournalAndBackupManagerOwnershipSources()
        {
            string tempDir = CreateTempRollbackDir();
            string backupTxDir = Path.Combine(tempDir, "bm_tx");
            Directory.CreateDirectory(backupTxDir);
            string journalPath = Path.Combine(tempDir, "reg_journal.json");

            try
            {
                // 1. RegistryTransactionJournal source: EnablePreemption had BeforeValue = "NOT CONFIGURED" (value did not exist)
                File.WriteAllText(journalPath, JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        OptimizationId = "tweak.gpu.preemption",
                        Hive = "HKLM",
                        Path = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler",
                        ValueName = "EnablePreemption",
                        ValueType = "DWord",
                        BeforeValue = "NOT CONFIGURED",
                        TargetValue = "0",
                        Timestamp = DateTime.UtcNow.AddDays(-3)
                    }
                }));

                // 2. BackupManager transaction JSON source: PreemptionLevel had BeforeState = "VALUE_DID_NOT_EXIST"
                File.WriteAllText(Path.Combine(backupTxDir, "BATCH-BM-1.json"), JsonSerializer.Serialize(new
                {
                    TransactionId = "TX-BM-1",
                    TargetKey = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers",
                    ValueName = "PreemptionLevel",
                    BeforeState = "VALUE_DID_NOT_EXIST",
                    AfterState = "0",
                    Timestamp = DateTime.UtcNow.AddDays(-2)
                }));

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption"] = "0",
                    [@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\PreemptionLevel"] = "0"
                };

                var rollback = new V4RollbackEngine(tempDir);
                var report = rollback.RecoverLegacyHarmfulSettings(new LegacyRecoveryOptions
                {
                    RegistryJournalPath = journalPath,
                    BackupTransactionsDir = backupTxDir,
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (key, targetVal, _) =>
                    {
                        liveReg[key] = targetVal;
                        return (true, targetVal, string.Empty);
                    }
                });

                var ep = report.Items.Single(i => i.TargetIdentifier == @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Scheduler\EnablePreemption");
                var pl = report.Items.Single(i => i.TargetIdentifier == @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\PreemptionLevel");
                Assert.Equal(LegacyRecoveryStatus.Restored, ep.Status);
                Assert.Equal(LegacyRecoverySource.VerifiedBackup, ep.Source);
                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[ep.TargetIdentifier]);

                Assert.Equal(LegacyRecoveryStatus.Restored, pl.Status);
                Assert.Equal(LegacyRecoverySource.VerifiedBackup, pl.Source);
                Assert.Equal("VALUE_DID_NOT_EXIST", liveReg[pl.TargetIdentifier]);
            }
            finally
            {
                DeleteDirSafe(tempDir);
            }
        }
    }
}
