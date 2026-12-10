#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.Core.V4.Verification;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class CoreNonServiceDefectsRegressionTests
    {
        private const string RealHeteroPolicyGuid = "7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5";

        private sealed class FakeProcessIntelligenceEngine : ProcessIntelligenceEngine
        {
            private readonly ProcessSnapshotDto _snapshot;

            public FakeProcessIntelligenceEngine(ProcessSnapshotDto snapshot)
            {
                _snapshot = snapshot;
            }

            public override Task<ProcessSnapshotDto> CaptureSnapshotAsync() => Task.FromResult(_snapshot);
        }

        private sealed class CustomPlanPlanner : MaximumPerformancePlanner
        {
            private readonly OptimizationPlanDto _plan;

            public CustomPlanPlanner(OptimizationPlanDto plan, ServiceDependencyEngine? svc = null)
                : base(serviceIntelligence: svc)
            {
                _plan = plan;
            }

            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified")
            {
                if (passNumber > 1)
                {
                    return Task.FromResult(new OptimizationPlanDto
                    {
                        WorkloadProfile = workloadProfile,
                        Candidates = new List<OptimizationCandidateDto>()
                    });
                }
                return Task.FromResult(_plan);
            }
        }

        private static ServiceDependencyEngine EmptyServiceEngine() => new()
        {
            DiscoveryOverrideForTests = () => Array.Empty<DiscoveredServiceInfo>()
        };

        private static Process StartBenignUserProcess()
        {
            string nodePath = @"C:\Program Files\nodejs\node.exe";
            ProcessStartInfo psi = File.Exists(nodePath)
                ? new ProcessStartInfo(nodePath, "-e \"setTimeout(()=>{}, 30000)\"")
                : new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start benign user test process.");
            try
            {
                _ = proc.StartTime;
                _ = proc.PriorityClass;
                _ = proc.MainModule?.FileName;
            }
            catch { }
            return proc;
        }

        private static Process StartBenignIdleProcess()
        {
            var psi = new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start benign ping.exe test process.");
            try
            {
                _ = proc.StartTime;
                _ = proc.PriorityClass;
                _ = proc.MainModule?.FileName;
            }
            catch { }
            return proc;
        }

        private static readonly Lazy<BiosOptimizer.Core.Interfaces.HardwareSnapshot> _cachedHw =
            new(() => BiosOptimizer.Core.Implementations.HardwareDetectionService.Instance.GetSnapshot(false));

        private static BiosOptimizer.Core.Interfaces.HardwareSnapshot SafeHardwareSnapshot() => _cachedHw.Value;

        private static void SafeKill(Process? proc)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        private static string CreateTempRollbackDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eo_v4_non_svc_reg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteDirSafe(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        [Fact]
        public async Task Scenario1_CreativeBoost_WhenNoTargetActive_PlannerMarksIneligible_AndExecutorSkipsSafely()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.CreativeBoostProcessProviderForTests = () => Array.Empty<Process>();

                var snapshot = new ProcessSnapshotDto
                {
                    Processes = new List<ProcessIdentityDto>
                    {
                        new()
                        {
                            ProcessId = 4321,
                            ProcessName = "steam",
                            Classification = ProcessClassification.WORKLOAD_REQUIRED,
                            RiskLevel = ProcessRisk.WORKLOAD_DEPENDENCY
                        },
                        new()
                        {
                            ProcessId = 4322,
                            ProcessName = "notepad",
                            Classification = ProcessClassification.ACTIVE_APPLICATION,
                            RiskLevel = ProcessRisk.LOW_BACKGROUND
                        }
                    }
                };
                var procIntel = new FakeProcessIntelligenceEngine(snapshot);
                var planner = new MaximumPerformancePlanner(
                    processIntelligence: procIntel,
                    serviceIntelligence: EmptyServiceEngine());

                var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Gaming");
                var boostCandidate = plan.Candidates.SingleOrDefault(c => c.CandidateId == "TUNE_WORKLOAD_CREATIVE_BOOST");
                Assert.NotNull(boostCandidate);
                Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, boostCandidate!.EligibilityStatus);
                Assert.False(boostCandidate.IsActionable);
                Assert.False(boostCandidate.IsSelected);
                Assert.Contains("No active", boostCandidate.EligibilityExplanation, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("creative", boostCandidate.EligibilityExplanation, StringComparison.OrdinalIgnoreCase);

                // Even if an execution plan forces TUNE_WORKLOAD_CREATIVE_BOOST when zero target processes are active,
                // executor must skip cleanly as SKIPPED_FOR_SAFETY rather than returning FAILED or false VERIFIED.
                var forcedPlan = new OptimizationPlanDto
                {
                    WorkloadProfile = "Gaming",
                    Candidates = new List<OptimizationCandidateDto>
                    {
                        new()
                        {
                            CandidateId = "TUNE_WORKLOAD_CREATIVE_BOOST",
                            TargetType = "WorkloadSetting",
                            TargetIdentifier = "Workload:ProcessScheduling",
                            DisplayName = "Creative Suite & Render Priority Boost",
                            Category = "Workload Priority",
                            TargetState = "Boosted",
                            Classification = "Recommended",
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                            IsSelected = true
                        }
                    }
                };

                var rollback = new V4RollbackEngine(tempDir);
                var optimizer = new SystemPerformanceOptimizer(rollback);
                var executor = new MaximumPerformanceExecutor(
                    planner: new CustomPlanPlanner(forcedPlan, EmptyServiceEngine()),
                    processIntelligence: procIntel,
                    rollbackEngine: rollback,
                    systemPerformanceOptimizer: optimizer)
                {
                    HardwareSnapshotProvider = SafeHardwareSnapshot,
                    CpuUtilizationSampler = () => 12.0
                };

                var execResult = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 1,
                    workloadProfile: "Gaming",
                    isCustomSelection: false,
                    selectedCandidateIds: null,
                    callerIsElevated: true);

                var action = execResult.Actions.Single(a => a.CandidateId == "TUNE_WORKLOAD_CREATIVE_BOOST");
                Assert.Equal(OptimizationActionStates.SKIPPED_FOR_SAFETY, action.Status);
                Assert.Equal("NO_ACTIVE_WORKLOAD_TARGET", action.NativeErrorCode);
                Assert.Equal(0, execResult.ActionsFailedCount);
                Assert.Equal(0, execResult.ActionsVerifiedCount);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void Scenario2_CreativeBoost_WhenActiveTargetRunning_ElevatesPriorityAndRestoresOnRollback()
        {
            string tempDir = CreateTempRollbackDir();
            Process? workloadProc = null;
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                Assert.True(SystemPerformanceOptimizer.HasActiveCreativeBoostTarget(new[]
                {
                    new ProcessIdentityDto { ProcessId = 1001, ProcessName = "obs64" }
                }));
                Assert.False(SystemPerformanceOptimizer.HasActiveCreativeBoostTarget(new[]
                {
                    new ProcessIdentityDto { ProcessId = 1002, ProcessName = "svchost" }
                }));

                workloadProc = StartBenignIdleProcess();
                workloadProc.PriorityClass = ProcessPriorityClass.Normal;
                SystemPerformanceOptimizer.CreativeBoostProcessProviderForTests = () => new[] { workloadProc };

                var rollback = new V4RollbackEngine(tempDir);
                var optimizer = new SystemPerformanceOptimizer(rollback);
                string batchId = "V4-CREATIVE-BOOST-" + Guid.NewGuid().ToString("N");

                bool applied = optimizer.ApplySingleCandidate("TUNE_WORKLOAD_CREATIVE_BOOST", batchId);
                Assert.True(applied, optimizer.GetLastExecutionError().ErrorMessage);

                workloadProc.Refresh();
                Assert.Equal(ProcessPriorityClass.AboveNormal, workloadProc.PriorityClass);

                var tx = rollback.GetTransactions(batchId).Single(t => t.TargetType == "ProcessPriority");
                Assert.Equal($"PID:{workloadProc.Id}:{workloadProc.ProcessName}", tx.TargetIdentifier);
                Assert.Equal("Normal", tx.PreviousState);
                Assert.Equal("AboveNormal", tx.NewState);

                bool rolledBack = rollback.RollbackBatch(batchId, out int restored, out int failed, out string summary);
                Assert.True(rolledBack, summary);
                Assert.Equal(1, restored);
                Assert.Equal(0, failed);

                workloadProc.Refresh();
                Assert.Equal(ProcessPriorityClass.Normal, workloadProc.PriorityClass);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SafeKill(workloadProc);
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public async Task Scenario3_Session0ProtectedHosts_AndThrottleSkipReasons_AreHandledSafelyWithoutNoEffect()
        {
            string tempDir = CreateTempRollbackDir();
            Process? benignProc = null;
            try
            {
                var safety = SafetyKernel.Instance;
                foreach (string protectedProc in new[] { "WUDFHost", "WUDFCompanionHost", "NgcIso", "BioIso", "LsaIso", "AISControlService" })
                {
                    var verdict = safety.EvaluateProcessKill(
                        new ProcessIdentityDto
                        {
                            ProcessId = 1808,
                            ProcessName = protectedProc,
                            Classification = ProcessClassification.BACKGROUND,
                            RiskLevel = ProcessRisk.LOW_BACKGROUND
                        },
                        isGamingActive: true,
                        isEditingActive: false,
                        out string ruleCode,
                        out string reason);

                    Assert.Equal(SafetyVerdict.Deny, verdict);
                    Assert.False(string.IsNullOrWhiteSpace(ruleCode));
                    Assert.False(string.IsNullOrWhiteSpace(reason));
                }

                // Direct Session-0 / self-PID guard check
                var selfOutcome = MaximumPerformanceExecutor.ReduceProcessBackgroundFootprintDetailed(Environment.ProcessId, null);
                Assert.Equal(MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedSession0Protected, selfOutcome.Status);

                // Find a real Session 0 host if readable (e.g. services/csrss/wininit) and verify it fails closed cleanly
                var s0Proc = Process.GetProcesses().FirstOrDefault(p =>
                {
                    try { return p.SessionId == 0 && p.Id > 4 && p.ProcessName.Equals("svchost", StringComparison.OrdinalIgnoreCase); }
                    catch { return false; }
                });
                if (s0Proc != null)
                {
                    using (s0Proc)
                    {
                        var s0Outcome = MaximumPerformanceExecutor.ReduceProcessBackgroundFootprintDetailed(s0Proc.Id, s0Proc.ProcessName);
                        Assert.True(
                            s0Outcome.Status is MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedSession0Protected
                            or MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedAccessDenied,
                            $"Unexpected outcome for Session 0 host: {s0Outcome.Status}");
                    }
                }

                benignProc = StartBenignIdleProcess();
                var statusesToTest = new[]
                {
                    (Status: MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedSession0Protected, Code: "SESSION0_PROTECTED", ExpectedState: OptimizationActionStates.SKIPPED_FOR_SAFETY),
                    (Status: MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedAccessDenied, Code: "WIN32_5", ExpectedState: OptimizationActionStates.SKIPPED_FOR_SAFETY),
                    (Status: MaximumPerformanceExecutor.ProcessThrottleStatus.SkippedElevatedPriority, Code: "ELEVATED_PRIORITY_PROTECTED", ExpectedState: OptimizationActionStates.SKIPPED_FOR_SAFETY),
                    (Status: MaximumPerformanceExecutor.ProcessThrottleStatus.AlreadyOptimalUnchanged, Code: string.Empty, ExpectedState: OptimizationActionStates.ALREADY_OPTIMAL)
                };

                foreach (var tc in statusesToTest)
                {
                    benignProc.Refresh();
                    string exePath = benignProc.MainModule?.FileName ?? string.Empty;
                    DateTime startUtc = benignProc.StartTime.ToUniversalTime();
                    var procSnapshot = new ProcessSnapshotDto
                    {
                        Processes = new List<ProcessIdentityDto>
                        {
                            new()
                            {
                                ProcessId = benignProc.Id,
                                ProcessName = benignProc.ProcessName,
                                DisplayName = benignProc.ProcessName,
                                ExecutablePath = exePath,
                                StartTime = startUtc,
                                SessionId = benignProc.SessionId,
                                Classification = ProcessClassification.REDUCIBLE,
                                RiskLevel = ProcessRisk.LOW_BACKGROUND
                            }
                        }
                    };
                    var plan = new OptimizationPlanDto
                    {
                        WorkloadProfile = "Gaming",
                        Candidates = new List<OptimizationCandidateDto>
                        {
                            new()
                            {
                                CandidateId = $"PROC_{benignProc.Id}_{tc.Status}",
                                TargetType = "Process",
                                TargetIdentifier = benignProc.ProcessName,
                                DisplayName = benignProc.ProcessName,
                                Category = "Background Process",
                                ProcessId = benignProc.Id,
                                ProcessStartTime = startUtc,
                                ExecutablePath = exePath,
                                RiskLevel = ProcessRisk.LOW_BACKGROUND,
                                Classification = "Reducible",
                                EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                                IsSelected = true
                            }
                        }
                    };

                    var rollback = new V4RollbackEngine(tempDir);
                    var executor = new MaximumPerformanceExecutor(
                        planner: new CustomPlanPlanner(plan, EmptyServiceEngine()),
                        processIntelligence: new FakeProcessIntelligenceEngine(procSnapshot),
                        rollbackEngine: rollback,
                        systemPerformanceOptimizer: new SystemPerformanceOptimizer(rollback))
                    {
                        HardwareSnapshotProvider = SafeHardwareSnapshot,
                        CpuUtilizationSampler = () => 12.0,
                        ProcessThrottleHookForTests = (_, _) => new MaximumPerformanceExecutor.ProcessThrottleOutcome
                        {
                            Status = tc.Status,
                            NativeErrorCode = tc.Code,
                            OriginalPriority = ProcessPriorityClass.High,
                            Message = $"Simulated {tc.Status}"
                        }
                    };

                    var res = await executor.ExecuteAdaptiveOptimizationAsync(
                        maxPasses: 1,
                        workloadProfile: "Gaming",
                        isCustomSelection: false,
                        selectedCandidateIds: null,
                        callerIsElevated: true);

                    var act = res.Actions.Single(a => a.TargetType == "Process");
                    Assert.Equal(tc.ExpectedState, act.Status);
                    Assert.Equal(0, res.ProcessActionsFailed);
                    Assert.Equal(0, res.ActionsNoEffectCount);
                    Assert.Equal(0, res.ActionsFailedCount);
                }
            }
            finally
            {
                SafeKill(benignProc);
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public async Task Scenario4_ProcessPriorityVerificationMismatch_MapsToNoEffect_AndRealReductionVerifiesAndRestores()
        {
            string tempDir = CreateTempRollbackDir();
            Process? benignProc = null;
            try
            {
                benignProc = StartBenignIdleProcess();
                benignProc.PriorityClass = ProcessPriorityClass.Normal;
                string exePath = benignProc.MainModule?.FileName ?? string.Empty;
                DateTime startUtc = benignProc.StartTime.ToUniversalTime();

                var mismatchSnap = new ProcessSnapshotDto
                {
                    Processes = new List<ProcessIdentityDto>
                    {
                        new()
                        {
                            ProcessId = benignProc.Id,
                            ProcessName = benignProc.ProcessName,
                            DisplayName = benignProc.ProcessName,
                            ExecutablePath = exePath,
                            StartTime = startUtc,
                            SessionId = benignProc.SessionId,
                            Classification = ProcessClassification.REDUCIBLE,
                            RiskLevel = ProcessRisk.LOW_BACKGROUND
                        }
                    }
                };

                // Part A: Verification mismatch hook -> truthful NO_EFFECT, ProcessActionsFailed == 1
                var mismatchPlan = new OptimizationPlanDto
                {
                    WorkloadProfile = "Gaming",
                    Candidates = new List<OptimizationCandidateDto>
                    {
                        new()
                        {
                            CandidateId = $"PROC_{benignProc.Id}_MISMATCH",
                            TargetType = "Process",
                            TargetIdentifier = benignProc.ProcessName,
                            DisplayName = benignProc.ProcessName,
                            Category = "Background Process",
                            ProcessId = benignProc.Id,
                            ProcessStartTime = startUtc,
                            ExecutablePath = exePath,
                            RiskLevel = ProcessRisk.LOW_BACKGROUND,
                            Classification = "Reducible",
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                            IsSelected = true
                        }
                    }
                };

                var rollback = new V4RollbackEngine(tempDir);
                var mismatchExecutor = new MaximumPerformanceExecutor(
                    planner: new CustomPlanPlanner(mismatchPlan, EmptyServiceEngine()),
                    processIntelligence: new FakeProcessIntelligenceEngine(mismatchSnap),
                    rollbackEngine: rollback,
                    systemPerformanceOptimizer: new SystemPerformanceOptimizer(rollback))
                {
                    HardwareSnapshotProvider = SafeHardwareSnapshot,
                    CpuUtilizationSampler = () => 12.0,
                    ProcessThrottleHookForTests = (pid, name) => new MaximumPerformanceExecutor.ProcessThrottleOutcome
                    {
                        Status = MaximumPerformanceExecutor.ProcessThrottleStatus.VerificationFailed,
                        NativeErrorCode = "PRIORITY_READBACK_MISMATCH",
                        Message = $"Priority modification unverified for '{name}' (PID {pid}): expected BelowNormal, read back High."
                    }
                };

                var mismatchRes = await mismatchExecutor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 1,
                    workloadProfile: "Gaming",
                    isCustomSelection: false,
                    selectedCandidateIds: null,
                    callerIsElevated: true);
                var mismatchAction = mismatchRes.Actions.Single(a => a.TargetType == "Process");
                Assert.Equal(OptimizationActionStates.NO_EFFECT, mismatchAction.Status);
                Assert.False(mismatchAction.Verified);
                Assert.Equal(1, mismatchRes.ActionsNoEffectCount);
                Assert.Equal(1, mismatchRes.ProcessActionsFailed);

                // Part B: Real reduction on a non-System32 user process through ReduceProcessBackgroundFootprintDetailed -> verified + rolled back cleanly
                using var userProc = StartBenignUserProcess();
                try
                {
                    userProc.PriorityClass = ProcessPriorityClass.Normal;
                    IntPtr originalAffinity = userProc.ProcessorAffinity;
                    string realBatch = "V4-REAL-PROC-" + Guid.NewGuid().ToString("N");
                    var realOutcome = MaximumPerformanceExecutor.ReduceProcessBackgroundFootprintDetailed(
                        userProc.Id,
                        userProc.ProcessName,
                        rollback,
                        realBatch,
                        safetyKernel: null);
                    Assert.Equal(MaximumPerformanceExecutor.ProcessThrottleStatus.ModifiedVerified, realOutcome.Status);

                    userProc.Refresh();
                    Assert.True(userProc.PriorityClass is ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle);

                    var verifier = new OptimizationVerificationEngine();
                    bool okVerify = verifier.VerifyAction(new OptimizationCandidateDto
                    {
                        CandidateId = "REAL_PROC",
                        TargetType = "Process",
                        TargetIdentifier = userProc.ProcessName,
                        ProcessId = userProc.Id
                    }, out string verifyMsg);
                    Assert.True(okVerify, verifyMsg);

                    bool rbOk = rollback.RollbackBatch(realBatch, out int restored, out int failed, out string rbSummary);
                    Assert.True(rbOk, rbSummary);
                    // P2: the reduction records ProcessPriority and, when it pins affinity, a ProcessAffinity transaction.
                    Assert.InRange(restored, 1, 2);
                    Assert.Equal(0, failed);

                    userProc.Refresh();
                    Assert.Equal(ProcessPriorityClass.Normal, userProc.PriorityClass);
                    Assert.Equal(originalAffinity, userProc.ProcessorAffinity);
                }
                finally
                {
                    SafeKill(userProc);
                }
            }
            finally
            {
                SafeKill(benignProc);
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void Scenario5_NonServiceRollback_HeteroPolicyPerfeppRegistryProcessPriority_RestoresOriginalState()
        {
            string tempDir = CreateTempRollbackDir();
            string regRelPath = @"Software\ErrorOptimizerTests_NonSvc_" + Guid.NewGuid().ToString("N");
            Process? benignProc = null;
            uint acHetero = 0;
            uint acPerfepp = 50;
            var invokedCommands = new List<string>();

            try
            {
                V4RollbackEngine.PowerCfgRunnerHook = args =>
                {
                    invokedCommands.Add(args);
                    if (args.Contains("/q", StringComparison.OrdinalIgnoreCase))
                    {
                        if (args.Contains(RealHeteroPolicyGuid, StringComparison.OrdinalIgnoreCase))
                            return (0, $"    Current AC Power Setting Index: 0x{acHetero:x8}");
                        if (args.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                            return (0, $"    Current AC Power Setting Index: 0x{acPerfepp:x8}");
                    }
                    if (args.Contains("/setacvalueindex", StringComparison.OrdinalIgnoreCase))
                    {
                        if (args.Contains(RealHeteroPolicyGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            acHetero = args.TrimEnd().EndsWith("0") ? 0u : 2u;
                            return (0, string.Empty);
                        }
                        if (args.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                        {
                            acPerfepp = 50u;
                            return (0, string.Empty);
                        }
                    }
                    if (args.Contains("/setactive", StringComparison.OrdinalIgnoreCase))
                    {
                        return (0, string.Empty);
                    }
                    return (1, "Unexpected powercfg call");
                };

                benignProc = StartBenignIdleProcess();
                benignProc.PriorityClass = ProcessPriorityClass.BelowNormal;

                using (var key = Registry.CurrentUser.CreateSubKey(regRelPath))
                {
                    key.SetValue("TestValue", 99, RegistryValueKind.DWord);
                }

                var rollback = new V4RollbackEngine(tempDir);
                string batchId = "V4-BATCH-NONSVC-RESTORE";

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = $"SUB_PROCESSOR:{RealHeteroPolicyGuid}",
                    PreviousState = "0",
                    NewState = "2",
                    Reason = "Test HeteroPolicy"
                });
                acHetero = 2;

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PERFEPP",
                    PreviousState = "50",
                    NewState = "0",
                    Reason = "Test PERFEPP"
                });
                acPerfepp = 0;

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = $@"HKEY_CURRENT_USER\{regRelPath}\TestValue",
                    PreviousState = "12",
                    NewState = "99",
                    Reason = "Test Registry"
                });

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "ProcessPriority",
                    TargetIdentifier = $"PID:{benignProc.Id}:{benignProc.ProcessName}",
                    PreviousState = "Normal",
                    NewState = "BelowNormal",
                    Reason = "Test Priority"
                });

                bool ok = rollback.RollbackBatch(batchId, out int restored, out int failed, out string summary);
                Assert.True(ok, summary);
                Assert.Equal(4, restored);
                Assert.Equal(0, failed);

                Assert.Equal(0u, acHetero);
                Assert.Equal(50u, acPerfepp);
                Assert.Contains(invokedCommands, c => c.Contains($"/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR {RealHeteroPolicyGuid} 0", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(invokedCommands, c => c.Contains("/setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PERFEPP 50", StringComparison.OrdinalIgnoreCase));

                using (var verifyKey = Registry.CurrentUser.OpenSubKey(regRelPath))
                {
                    Assert.NotNull(verifyKey);
                    Assert.Equal(12, Convert.ToInt32(verifyKey!.GetValue("TestValue")));
                }

                benignProc.Refresh();
                Assert.Equal(ProcessPriorityClass.Normal, benignProc.PriorityClass);
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                SafeKill(benignProc);
                try { Registry.CurrentUser.DeleteSubKeyTree(regRelPath, false); } catch { }
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void Scenario6_FailedPowerCfgRollback_OrReadbackMismatch_PreservesRestoredFalseWithActionableError()
        {
            string tempDir = CreateTempRollbackDir();
            try
            {
                // Mode A: non-zero ExitCode from powercfg
                V4RollbackEngine.PowerCfgRunnerHook = _ => (1, "The power scheme, subgroup or setting specified does not exist.");

                var rollbackA = new V4RollbackEngine(tempDir);
                string batchA = "V4-FAIL-EXITCODE";
                rollbackA.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchA,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "HeteroPolicy",
                    PreviousState = "0",
                    NewState = "2",
                    Reason = "Test invalid exit code"
                });

                bool okA = rollbackA.RollbackBatch(batchA, out int restoredA, out int failedA, out string summaryA);
                Assert.False(okA);
                Assert.Equal(0, restoredA);
                Assert.Equal(1, failedA);

                var txA = rollbackA.GetTransactions(batchA).Single();
                Assert.False(txA.Restored);
                Assert.Contains("does not exist", txA.RestorationResult, StringComparison.OrdinalIgnoreCase);

                // Mode B: ExitCode == 0 on write, but readback returns mismatched value (0x2 instead of 0x0)
                V4RollbackEngine.PowerCfgRunnerHook = args =>
                {
                    if (args.Contains("/q", StringComparison.OrdinalIgnoreCase))
                        return (0, "    Current AC Power Setting Index: 0x00000002");
                    return (0, string.Empty);
                };

                var rollbackB = new V4RollbackEngine(tempDir);
                string batchB = "V4-FAIL-READBACK";
                rollbackB.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchB,
                    TargetType = "PowerSetting",
                    TargetIdentifier = $"SUB_PROCESSOR:{RealHeteroPolicyGuid}",
                    PreviousState = "0",
                    NewState = "2",
                    Reason = "Test readback mismatch"
                });

                bool okB = rollbackB.RollbackBatch(batchB, out int restoredB, out int failedB, out string summaryB);
                Assert.False(okB);
                Assert.Equal(0, restoredB);
                Assert.Equal(1, failedB);

                var txB = rollbackB.GetTransactions(batchB).Single();
                Assert.False(txB.Restored);
                Assert.Contains("readback mismatch", txB.RestorationResult, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void Scenario7_PartialBatchRollback_RevertsIndependentTransactionsWithoutDiscardingFailedItems()
        {
            string tempDir = CreateTempRollbackDir();
            string regRelPath = @"Software\ErrorOptimizerTests_Partial_" + Guid.NewGuid().ToString("N");
            uint acPerfepp = 0;

            try
            {
                V4RollbackEngine.PowerCfgRunnerHook = args =>
                {
                    if (args.Contains(RealHeteroPolicyGuid, StringComparison.OrdinalIgnoreCase))
                        return (1, "Simulated access failure on HeteroPolicy");
                    if (args.Contains("/q", StringComparison.OrdinalIgnoreCase) && args.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                        return (0, $"    Current AC Power Setting Index: 0x{acPerfepp:x8}");
                    if (args.Contains("/setacvalueindex", StringComparison.OrdinalIgnoreCase) && args.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                    {
                        acPerfepp = 50u;
                        return (0, string.Empty);
                    }
                    return (0, string.Empty);
                };

                using (var key = Registry.CurrentUser.CreateSubKey(regRelPath))
                {
                    key.SetValue("PartialTest", 7, RegistryValueKind.DWord);
                }

                var rollback = new V4RollbackEngine(tempDir);
                string batchId = "V4-PARTIAL-BATCH";

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PERFEPP",
                    PreviousState = "50",
                    NewState = "0"
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = $"SUB_PROCESSOR:{RealHeteroPolicyGuid}",
                    PreviousState = "0",
                    NewState = "2"
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = $@"HKEY_CURRENT_USER\{regRelPath}\PartialTest",
                    PreviousState = "3",
                    NewState = "7"
                });

                bool ok = rollback.RollbackBatch(batchId, out int restored, out int failed, out _);
                Assert.False(ok);
                Assert.Equal(2, restored);
                Assert.Equal(1, failed);

                var txs = rollback.GetTransactions(batchId);
                Assert.Equal(3, txs.Count);
                Assert.True(txs.Single(t => t.TargetIdentifier == "PERFEPP").Restored);
                Assert.True(txs.Single(t => t.TargetType == "Registry").Restored);

                var failedTx = txs.Single(t => t.TargetIdentifier.Contains(RealHeteroPolicyGuid, StringComparison.OrdinalIgnoreCase));
                Assert.False(failedTx.Restored);
                Assert.Contains("Simulated access failure", failedTx.RestorationResult, StringComparison.OrdinalIgnoreCase);

                using var verifyKey = Registry.CurrentUser.OpenSubKey(regRelPath);
                Assert.Equal(3, Convert.ToInt32(verifyKey!.GetValue("PartialTest")));
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                try { Registry.CurrentUser.DeleteSubKeyTree(regRelPath, false); } catch { }
                DeleteDirSafe(tempDir);
            }
        }

        [Fact]
        public void Scenario8_RepeatedRollbackBatch_IsIdempotentAndRetriesOnlyUnrevertedTransactions()
        {
            string tempDir = CreateTempRollbackDir();
            uint acPerfepp = 0;
            uint acHetero = 2;
            bool allowHeteroSuccess = false;
            var writeCalls = new List<string>();

            try
            {
                V4RollbackEngine.PowerCfgRunnerHook = args =>
                {
                    if (args.Contains("/setacvalueindex", StringComparison.OrdinalIgnoreCase))
                        writeCalls.Add(args);

                    if (args.Contains(RealHeteroPolicyGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!allowHeteroSuccess)
                            return (1, "Transient failure");
                        if (args.Contains("/setacvalueindex", StringComparison.OrdinalIgnoreCase))
                        {
                            acHetero = 0;
                            return (0, string.Empty);
                        }
                        if (args.Contains("/q", StringComparison.OrdinalIgnoreCase))
                            return (0, $"    Current AC Power Setting Index: 0x{acHetero:x8}");
                    }

                    if (args.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase))
                    {
                        if (args.Contains("/setacvalueindex", StringComparison.OrdinalIgnoreCase))
                        {
                            acPerfepp = 50;
                            return (0, string.Empty);
                        }
                        if (args.Contains("/q", StringComparison.OrdinalIgnoreCase))
                            return (0, $"    Current AC Power Setting Index: 0x{acPerfepp:x8}");
                    }
                    return (0, string.Empty);
                };

                var rollback = new V4RollbackEngine(tempDir);
                string batchId = "V4-IDEMPOTENT-RETRY";

                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = "PERFEPP",
                    PreviousState = "50",
                    NewState = "0"
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "PowerSetting",
                    TargetIdentifier = $"SUB_PROCESSOR:{RealHeteroPolicyGuid}",
                    PreviousState = "0",
                    NewState = "2"
                });

                // 1st attempt: PERFEPP succeeds, HeteroPolicy fails.
                bool first = rollback.RollbackBatch(batchId, out int r1, out int f1, out _);
                Assert.False(first);
                Assert.Equal(1, r1);
                Assert.Equal(1, f1);
                writeCalls.Clear();

                // 2nd attempt with transient error cleared: ONLY HeteroPolicy should be retried; PERFEPP untouched!
                allowHeteroSuccess = true;
                bool second = rollback.RollbackBatch(batchId, out int r2, out int f2, out string s2);
                Assert.True(second, s2);
                Assert.Equal(1, r2);
                Assert.Equal(0, f2);
                Assert.Single(writeCalls);
                Assert.Contains(RealHeteroPolicyGuid, writeCalls[0], StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(writeCalls, c => c.Contains("PERFEPP", StringComparison.OrdinalIgnoreCase));
                writeCalls.Clear();

                // 3rd attempt when everything is already Restored == true: zero mutations!
                bool third = rollback.RollbackBatch(batchId, out int r3, out int f3, out string s3);
                Assert.True(third, s3);
                Assert.Equal(0, r3);
                Assert.Equal(0, f3);
                Assert.Empty(writeCalls);
            }
            finally
            {
                V4RollbackEngine.PowerCfgRunnerHook = null;
                DeleteDirSafe(tempDir);
            }
        }
    }
}
