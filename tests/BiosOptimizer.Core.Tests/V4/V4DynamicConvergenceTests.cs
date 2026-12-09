using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Metrics;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public class V4DynamicConvergenceTests
    {
        private sealed class FakeConvergencePlanner : MaximumPerformancePlanner
        {
            private readonly Func<int, OptimizationPlanDto> _buildPlan;

            public FakeConvergencePlanner(Func<int, OptimizationPlanDto> buildPlan)
            {
                _buildPlan = buildPlan;
            }

            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified")
                => Task.FromResult(_buildPlan(passNumber));
        }

        private sealed class FakeProcessIntelligenceEngine : ProcessIntelligenceEngine
        {
            private readonly Queue<ProcessSnapshotDto> _snapshots;
            private readonly ProcessSnapshotDto _fallback;

            public FakeProcessIntelligenceEngine(IEnumerable<ProcessSnapshotDto> snapshots)
            {
                var list = snapshots.ToList();
                _snapshots = new Queue<ProcessSnapshotDto>(list);
                _fallback = list.Last();
            }

            public override Task<ProcessSnapshotDto> CaptureSnapshotAsync()
                => Task.FromResult(_snapshots.Count > 0 ? _snapshots.Dequeue() : _fallback);
        }

        private sealed class FakeBenchmarkEngine : OptimizationBenchmarkEngine
        {
            private readonly Queue<int> _processCounts;
            private int _lastCount = 120;

            public FakeBenchmarkEngine(params int[] processCounts)
            {
                _processCounts = new Queue<int>(processCounts);
            }

            public override OptimizationMetricsDto SampleCurrentMetrics(int cpuSamples = 3)
            {
                if (_processCounts.Count > 0)
                    _lastCount = _processCounts.Dequeue();

                return new OptimizationMetricsDto
                {
                    CurrentProcessCount = _lastCount,
                    RamTotalMb = 16384,
                    RamUsedMb = 6144,
                    RamAvailableMb = 10240,
                    CpuUtilizationPercent = 12.0
                };
            }
        }

        private static ProcessSnapshotDto MakeProcSnapshot(int total, int reducible, int bg = 4, int optional = 2)
        {
            var snap = new ProcessSnapshotDto
            {
                Timestamp = DateTime.UtcNow,
                TotalProcessCount = total,
                ProtectedProcessCount = 40,
                RequiredProcessCount = 30,
                ActiveAppProcessCount = 10,
                WorkloadProcessCount = 2,
                BackgroundProcessCount = bg,
                OptionalProcessCount = optional,
                ReducibleProcessCount = reducible
            };

            for (int i = 0; i < bg; i++)
            {
                snap.Processes.Add(new ProcessIdentityDto
                {
                    ProcessId = 40000 + i,
                    ProcessName = $"FakeBgWorker_{i}",
                    Classification = ProcessClassification.BACKGROUND,
                    StartTime = DateTime.UtcNow.AddMinutes(-10)
                });
            }

            for (int i = 0; i < optional; i++)
            {
                snap.Processes.Add(new ProcessIdentityDto
                {
                    ProcessId = 41000 + i,
                    ProcessName = $"FakeOptWorker_{i}",
                    Classification = ProcessClassification.OPTIONAL,
                    StartTime = DateTime.UtcNow.AddMinutes(-10)
                });
            }

            return snap;
        }

        private static MaximumPerformanceExecutor CreateDeterministicExecutor(
            int[] benchmarkCounts,
            ProcessSnapshotDto[] procSnapshots,
            Func<int, OptimizationPlanDto> buildPlan)
        {
            var hwSnap = new HardwareSnapshot
            {
                Cpu = new CpuHardwareSnapshot { Name = "Deterministic Test CPU", PhysicalCores = 8, LogicalProcessors = 16, Architecture = "X64" },
                Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 16, UsablePhysicalGb = 16, UsedPhysicalGb = 6, CommitUsedGb = 7 },
                Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Pro", BuildNumber = "26100", Architecture = "X64" }
            };

            return new MaximumPerformanceExecutor(
                planner: new FakeConvergencePlanner(buildPlan),
                processIntelligence: new FakeProcessIntelligenceEngine(procSnapshots),
                benchmarkEngine: new FakeBenchmarkEngine(benchmarkCounts))
            {
                CustomRestorePointHandler = _ => new RestorePointHandle { IsCreated = true, SequenceNumber = 1 },
                HardwareSnapshotProvider = () => hwSnap,
                CpuUtilizationSampler = () => 8.5,
                TestCandidateApplyHandler = _ => true
            };
        }

        [Fact]
        public async Task DynamicConvergence_RespectsMaxPassCapAndDynamicSafeMinimum()
        {
            var executor = CreateDeterministicExecutor(
                benchmarkCounts: new[] { 150, 142, 134, 126, 122 },
                procSnapshots: new[]
                {
                    MakeProcSnapshot(150, 8),
                    MakeProcSnapshot(150, 8), MakeProcSnapshot(142, 6, bg: 3, optional: 2),
                    MakeProcSnapshot(142, 6), MakeProcSnapshot(134, 4, bg: 2, optional: 2),
                    MakeProcSnapshot(134, 4), MakeProcSnapshot(126, 2, bg: 1, optional: 1),
                    MakeProcSnapshot(126, 2), MakeProcSnapshot(122, 0, bg: 0, optional: 0)
                },
                buildPlan: pass => new OptimizationPlanDto
                {
                    PassNumber = pass,
                    InitialProcessCount = 150 - ((pass - 1) * 8),
                    Candidates =
                    {
                        new OptimizationCandidateDto
                        {
                            CandidateId = $"SYNTH_CAND_PASS_{pass}",
                            TargetType = "SystemSetting",
                            TargetIdentifier = $@"HKCU\Software\ErrorOptimizerTest\SynthPass{pass}",
                            DisplayName = $"Synthetic Candidate Pass {pass}",
                            Category = "System",
                            Reason = "Deterministic convergence test candidate",
                            IsSelected = true,
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE
                        }
                    }
                });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await executor.ExecuteAdaptiveOptimizationAsync(maxPasses: 4, ct: cts.Token);

            Assert.NotNull(result);
            Assert.True(result.TotalPassesRun >= 1, "Must run at least 1 pass");
            Assert.True(result.TotalPassesRun <= 4, "Must not exceed maxPasses cap");
            Assert.False(string.IsNullOrEmpty(result.StopReason), "StopReason must be populated");
            Assert.NotNull(result.PassHistory);
            Assert.Equal(result.TotalPassesRun, result.PassHistory.Count);

            foreach (var pass in result.PassHistory)
            {
                Assert.True(pass.PassNumber >= 1);
                Assert.True(pass.StartProcessCount > 0);
                Assert.True(pass.EndProcessCount > 0);
                Assert.NotNull(pass.PassSummary);
            }
        }

        [Fact]
        public async Task DynamicConvergence_PassHistoryRecordsSequentialReductions()
        {
            var executor = CreateDeterministicExecutor(
                benchmarkCounts: new[] { 160, 152, 146 },
                procSnapshots: new[]
                {
                    MakeProcSnapshot(160, 6),
                    MakeProcSnapshot(160, 6), MakeProcSnapshot(152, 4, bg: 2, optional: 1),
                    MakeProcSnapshot(152, 4), MakeProcSnapshot(146, 2, bg: 0, optional: 1)
                },
                buildPlan: pass => new OptimizationPlanDto
                {
                    PassNumber = pass,
                    InitialProcessCount = pass == 1 ? 160 : 152,
                    Candidates =
                    {
                        new OptimizationCandidateDto
                        {
                            CandidateId = $"SEQ_CAND_PASS_{pass}",
                            TargetType = "SystemSetting",
                            TargetIdentifier = $@"HKCU\Software\ErrorOptimizerTest\SeqPass{pass}",
                            DisplayName = $"Sequential Candidate Pass {pass}",
                            Category = "System",
                            Reason = "Deterministic sequential pass linkage test",
                            IsSelected = true,
                            EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE
                        }
                    }
                });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await executor.ExecuteAdaptiveOptimizationAsync(maxPasses: 2, ct: cts.Token);

            Assert.NotNull(result);
            Assert.NotNull(result.PassHistory);
            Assert.Equal(2, result.PassHistory.Count);
            Assert.Equal(160, result.PassHistory[0].StartProcessCount);
            Assert.Equal(152, result.PassHistory[0].EndProcessCount);
            Assert.Equal(146, result.PassHistory[1].EndProcessCount);

            for (int i = 1; i < result.PassHistory.Count; i++)
            {
                Assert.Equal(result.PassHistory[i - 1].EndProcessCount, result.PassHistory[i].StartProcessCount);
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        [Trait("Category", "Integration")]
        public async Task LiveWindows_DynamicConvergence_ExecutesSafeSinglePassWithoutHang()
        {
            var executor = new MaximumPerformanceExecutor();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var result = await executor.ExecuteAdaptiveOptimizationAsync(maxPasses: 1, isCustomSelection: true, selectedCandidateIds: new List<string> { "nonexistent_safe_noop_probe" }, ct: cts.Token);

            Assert.NotNull(result);
            Assert.True(result.TotalPassesRun <= 1);
            Assert.False(string.IsNullOrEmpty(result.StopReason));
        }
    }
}
