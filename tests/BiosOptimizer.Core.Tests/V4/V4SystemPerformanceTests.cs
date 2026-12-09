using System;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public class V4SystemPerformanceTests
    {
        [Fact]
        public void ApplyCoordinatedTuning_ReturnsValidMetrics()
        {
            var rollbackEngine = new V4RollbackEngine();
            var optimizer = new SystemPerformanceOptimizer(rollbackEngine);
            string batchId = Guid.NewGuid().ToString("N");

            var writtenKeys = new System.Collections.Generic.List<string>();
            SystemPerformanceOptimizer.RegistryWriteHook = (subKey, name, val, kind) =>
            {
                writtenKeys.Add($"{subKey}\\{name}");
            };
            SystemPerformanceOptimizer.PowerCfgRunnerHook = args =>
            {
                if (args.Contains("/getactivescheme"))
                    return "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)";
                return string.Empty;
            };
            SystemPerformanceOptimizer.StandbyListPurgeHook = () => 128;

            try
            {
                var metrics = optimizer.ApplyCoordinatedTuning(batchId);

                Assert.NotNull(metrics);
                Assert.True(metrics.SystemTuningActionsApplied >= 4);
                Assert.True(metrics.MmcssPriorityBoostEnabled);
                Assert.True(metrics.Win32PrioritySeparationConfigured);
                Assert.True(metrics.NetworkThrottlingIndexDisabled);
                Assert.True(metrics.HagsConfigured);
                Assert.True(metrics.HighPerformancePowerPlanActive);
                Assert.Equal(128.0, metrics.StandbyListPurgedMb);

                // Verify that the underlying real registry was NOT called and writes went through our double
                Assert.NotEmpty(writtenKeys);
                Assert.Contains(writtenKeys, k => k.Contains("SystemResponsiveness"));
                Assert.Contains(writtenKeys, k => k.Contains("Win32PrioritySeparation"));
                Assert.Contains(writtenKeys, k => k.Contains("NetworkThrottlingIndex"));
                Assert.Contains(writtenKeys, k => k.Contains("HwSchMode"));
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
            }
        }

        [Fact]
        public void ApplyCoordinatedTuning_UnmockedHostMutation_ThrowsInvalidOperationException()
        {
            SystemPerformanceOptimizer.ResetTestHooks();
            var optimizer = new SystemPerformanceOptimizer();
            string batchId = Guid.NewGuid().ToString("N");

            Assert.Throws<InvalidOperationException>(() =>
            {
                optimizer.ApplyCoordinatedTuning(batchId);
            });
        }

        [Fact]
        public void SystemPerformanceOptimizer_RollbackRecordsAreProperlyTracked()
        {
            var rollbackEngine = new V4RollbackEngine();
            var optimizer = new SystemPerformanceOptimizer(rollbackEngine);
            string batchId = "unit_test_batch_" + Guid.NewGuid().ToString("N");

            SystemPerformanceOptimizer.RegistryWriteHook = (subKey, name, val, kind) => { };
            SystemPerformanceOptimizer.PowerCfgRunnerHook = args =>
            {
                if (args.Contains("/getactivescheme"))
                    return "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)";
                return string.Empty;
            };

            try
            {
                var metrics = optimizer.ApplyCoordinatedTuning(batchId);
                var history = rollbackEngine.GetTransactions(batchId);

                Assert.NotNull(history);
                Assert.NotEmpty(history);
                // Any recorded transactions should carry the matching batchId
                foreach (var tx in history)
                {
                    if (tx.BatchId == batchId)
                    {
                        Assert.False(string.IsNullOrEmpty(tx.TargetIdentifier));
                        Assert.False(string.IsNullOrEmpty(tx.TargetType));
                    }
                }
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
            }
        }

        [Fact]
        public void T_PWR_1_SetActive_RecordsPreviousPlanBeforeSwitching()
        {
            var rollbackEngine = new V4RollbackEngine();
            var optimizer = new SystemPerformanceOptimizer(rollbackEngine);
            string batchId = "test_batch_pwr_" + Guid.NewGuid().ToString("N");

            var calls = new System.Collections.Generic.List<string>();
            const string initialGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

            SystemPerformanceOptimizer.RegistryWriteHook = (subKey, name, val, kind) => { };
            SystemPerformanceOptimizer.PowerCfgRunnerHook = args =>
            {
                calls.Add(args);
                if (args.Contains("/getactivescheme"))
                {
                    return $"Power Scheme GUID: {initialGuid}  (Balanced)";
                }
                return string.Empty;
            };

            try
            {
                var metrics = optimizer.ApplyCoordinatedTuning(batchId);

                // Verify /getactivescheme was called before /setactive
                Assert.True(calls.Count >= 2);
                Assert.Contains(calls[0], "/getactivescheme");
                Assert.Contains(calls[1], "/setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

                // Verify transaction recorded with initialGuid
                var txs = rollbackEngine.GetTransactions(batchId);
                var pwrTx = txs.Find(t => t.TargetType == "PowerPlan");
                Assert.NotNull(pwrTx);
                Assert.Equal(initialGuid, pwrTx.PreviousState);
                Assert.Equal("Balanced", pwrTx.TargetIdentifier);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
            }
        }

        [Fact]
        public void T_PWR_2_Rollback_RestoresPreviousPlan()
        {
            var rollbackEngine = new V4RollbackEngine();
            string batchId = "test_batch_pwr_rb_" + Guid.NewGuid().ToString("N");
            const string initialGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

            rollbackEngine.Register(batchId, new PowerPlanRollback(initialGuid, "Balanced"));

            var executedCommands = new System.Collections.Generic.List<string>();
            V4RollbackEngine.PowerCfgRunnerHook = args =>
            {
                executedCommands.Add(args);
                return (0, "Successfully set active scheme");
            };

            try
            {
                bool success = rollbackEngine.RollbackBatch(batchId, out int restored, out int failed, out string summary);

                Assert.True(success);
                Assert.Equal(1, restored);
                Assert.Equal(0, failed);
                Assert.Single(executedCommands);
                Assert.Equal($"/setactive {initialGuid}", executedCommands[0]);
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
            }
        }

        [Fact]
        public void T_PWR_3_Rollback_WithPowerCfgFailure_LogsAndDoesNotThrow()
        {
            var rollbackEngine = new V4RollbackEngine();
            string batchId = "test_batch_pwr_fail_" + Guid.NewGuid().ToString("N");
            const string initialGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

            rollbackEngine.Register(batchId, new PowerPlanRollback(initialGuid, "Balanced"));

            var loggedMessages = new System.Collections.Generic.List<string>();
            V4RollbackEngine.LogAction = msg => loggedMessages.Add(msg);
            V4RollbackEngine.PowerCfgRunnerHook = args => (-1, "Access is denied");

            try
            {
                // Must not throw
                var exception = Record.Exception(() =>
                {
                    bool success = rollbackEngine.RollbackBatch(batchId, out int restored, out int failed, out string summary);
                    Assert.False(success);
                    Assert.Equal(0, restored);
                    Assert.Equal(1, failed);
                });

                Assert.Null(exception);

                // Verify failure logged with previous GUID so user can restore manually
                Assert.NotEmpty(loggedMessages);
                Assert.Contains(loggedMessages, m => m.Contains(initialGuid) && m.Contains("failed during rollback"));
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                V4RollbackEngine.LogAction = null;
            }
        }

        [Fact]
        public void V4RollbackEngine_PerfeppAndHeteroPolicyRollback_InvokesRealPowerCfgIndices()
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "eo_v4_rb_" + Guid.NewGuid().ToString("N"));
            var rollbackEngine = new V4RollbackEngine(tempDir);
            string batchId = Guid.NewGuid().ToString("N");
            var powerCfgArgs = new System.Collections.Generic.List<string>();

            V4RollbackEngine.PowerCfgRunnerHook = args =>
            {
                powerCfgArgs.Add(args);
                return (0, string.Empty);
            };

            try
            {
                rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PowerScheme:PERFEPP",
                    PreviousState = "50",
                    NewState = "0",
                    Reason = "PERFEPP AC tuning"
                });

                rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "HeteroPolicy",
                    PreviousState = "1",
                    NewState = "2",
                    Reason = "HeteroPolicy P-core routing"
                });

                bool ok = rollbackEngine.RollbackBatch(batchId, out int restoredCount, out int failedCount, out string summaryMessage);
                Assert.True(ok, summaryMessage);
                Assert.Equal(2, restoredCount);
                Assert.Equal(0, failedCount);
                Assert.Contains(powerCfgArgs, a => a.Contains("/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PERFEPP 50", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(powerCfgArgs, a => a.Contains("7f2f4c92-5fc3-47c6-ac5b-400966046460 1", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(powerCfgArgs, a => a.Contains("/setactive SCHEME_CURRENT", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void SystemPerformanceOptimizer_FlipModelVrr_WritesCorrectTargetAndTracksRollback()
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "eo_v4_opt_" + Guid.NewGuid().ToString("N"));
            var rollbackEngine = new V4RollbackEngine(tempDir);
            var optimizer = new SystemPerformanceOptimizer(rollbackEngine);
            string batchId = Guid.NewGuid().ToString("N");

            var written = new System.Collections.Generic.List<(string SubKey, string Name, object Value, Microsoft.Win32.RegistryValueKind Kind)>();
            SystemPerformanceOptimizer.RegistryWriteHook = (subKey, name, val, kind) =>
            {
                written.Add((subKey, name, val, kind));
            };

            try
            {
                bool vrrOk = optimizer.ApplySingleCandidate("TUNE_GPU_DXGI_FLIP_MODEL_VRR", batchId);
                Assert.True(vrrOk);
                Assert.Contains(written, w =>
                    w.SubKey.EndsWith(@"Software\Microsoft\DirectX\UserGpuPreferences", StringComparison.OrdinalIgnoreCase) &&
                    w.Name.Equals("DirectXUserGlobalSettings", StringComparison.OrdinalIgnoreCase) &&
                    w.Value.ToString()!.Contains("VRROptimizeEnable=1", StringComparison.OrdinalIgnoreCase) &&
                    w.Kind == Microsoft.Win32.RegistryValueKind.String);
                Assert.DoesNotContain(written, w => w.SubKey.Contains("VRROptimization", StringComparison.OrdinalIgnoreCase));

                var records = rollbackEngine.GetTransactions(batchId);
                Assert.NotEmpty(records);
            }
            finally
            {
                SystemPerformanceOptimizer.RegistryWriteHook = null;
                try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task MaximumPerformancePlanner_Pass2ExcludesStaticCore_AndStubsAreNotApplicable()
        {
            var planner = new BiosOptimizer.Core.V4.Planning.MaximumPerformancePlanner();
            var pass1 = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Unified");
            var pass2 = await planner.GeneratePlanAsync(passNumber: 2, workloadProfile: "Unified");

            var memShield = System.Linq.Enumerable.FirstOrDefault(pass1.Candidates, c => c.CandidateId == "TUNE_CORE_EMULATOR_HYPERVISOR_MEM_SHIELD");
            var vtxCoord = System.Linq.Enumerable.FirstOrDefault(pass1.Candidates, c => c.CandidateId == "TUNE_CORE_EMULATOR_VTX_SVM_COORDINATION");
            var vrrDup = System.Linq.Enumerable.FirstOrDefault(pass1.Candidates, c => c.CandidateId == "TUNE_CORE_GPU_VARIABLE_REFRESH_RATE_GLOBAL");

            Assert.NotNull(memShield);
            Assert.NotNull(vtxCoord);
            Assert.NotNull(vrrDup);
            Assert.Equal("NotApplicable", memShield!.Classification);
            Assert.False(memShield.IsSelected);
            Assert.Equal("NotApplicable", vtxCoord!.Classification);
            Assert.False(vtxCoord.IsSelected);
            Assert.True(vrrDup!.IsAlreadyOptimal);
            Assert.False(vrrDup.IsSelected);

            Assert.DoesNotContain(pass2.Candidates, c => c.CandidateId == "TUNE_CORE_BG_SCHEDULED_MAINTENANCE_IDLE_DEFERRAL");
            Assert.DoesNotContain(pass2.Candidates, c => c.CandidateId == "TUNE_CORE_CPU_ENERGY_PERFORMANCE_PREFERENCE_AC");
        }
    }
}
