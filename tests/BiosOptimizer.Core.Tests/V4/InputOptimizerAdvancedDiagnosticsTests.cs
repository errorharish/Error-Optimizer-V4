#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Input;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [CollectionDefinition("SequentialDpcAndPresentMonHooks", DisableParallelization = true)]
    public sealed class SequentialDpcAndPresentMonHooksCollection { }

    [Collection("SequentialDpcAndPresentMonHooks")]
    public sealed class InputOptimizerAdvancedDiagnosticsTests
    {
        [Fact]
        public void RawInputDiagnostic_MeasuresMultiDeviceHighFrequencyPackets_ExcludesIdleAndBursts_AndHandlesInsufficientEdgeCases()
        {
            long freq = Stopwatch.Frequency;
            double ticksPerMs = freq / 1000.0;
            var packets = new List<RawInputPacketSample>();

            long t = 10_000_000;
            // 1000 Hz mouse (1.0 ms intervals) with 2 burst artifacts (0.1 ms) and 1 idle gap (50 ms)
            for (int i = 0; i < 60; i++)
            {
                double dt = i == 25 ? 50.0 : (i == 10 || i == 40) ? 0.15 : 1.0 + ((i % 3) - 1) * 0.05;
                t += (long)(dt * ticksPerMs);
                packets.Add(new RawInputPacketSample
                {
                    QpcTicks = t,
                    IntervalFromPrevMs = i == 0 ? 0 : dt,
                    DispatchLatencyUs = 12.0,
                    DeviceHandle = "1001",
                    DeviceName = "Primary Gaming Mouse",
                    IsMouse = true,
                    Dx = 4,
                    Dy = 1
                });
            }

            // Secondary keyboard events interleaving separately
            for (int k = 0; k < 20; k++)
            {
                packets.Add(new RawInputPacketSample
                {
                    QpcTicks = t + (long)(k * 15 * ticksPerMs),
                    IntervalFromPrevMs = k == 0 ? 0 : 15.0,
                    DispatchLatencyUs = 8.0,
                    DeviceHandle = "2002",
                    DeviceName = "Mechanical Keyboard",
                    IsMouse = false,
                    IsKeyboard = true
                });
            }

            var report = RawInputDiagnosticAnalyzer.AnalyzeCapture(packets, 1.0, 0.5);
            Assert.Equal("MEASURED", report.Status);
            Assert.True(report.HasInput);
            Assert.Equal(60, report.TotalMouseEvents);
            Assert.Equal(20, report.TotalKeyboardEvents);
            Assert.Equal(2, report.PerDeviceTimings.Count);
            Assert.InRange(report.MedianIntervalMs!.Value, 0.9, 1.1);
            Assert.InRange(report.EstimatedPollingHz!.Value, 900, 1100);
            Assert.True(report.BurstCount >= 2);
            Assert.Equal(0, report.LongGapCount); // 50ms excluded as >10x idle pause

            // Edge Case: Disconnected / empty capture MUST NOT return passing stats
            var emptyReport = RawInputDiagnosticAnalyzer.AnalyzeCapture(Array.Empty<RawInputPacketSample>(), 5.0, 1.0);
            Assert.Equal("NO_DATA", emptyReport.Status);
            Assert.False(emptyReport.HasInput);
            Assert.Null(emptyReport.EstimatedPollingHz);

            // Edge Case: Insufficient samples (<10 active intervals)
            var shortReport = RawInputDiagnosticAnalyzer.AnalyzeCapture(packets.Take(5).ToList(), 5.0, 1.0);
            Assert.Equal("INSUFFICIENT", shortReport.Status);
            Assert.Null(shortReport.EstimatedPollingHz);
        }

        [Fact]
        public void MotionStabilityAndAimShake_DetectsAngleSnapping_StationaryNoise_AndSeparatesRootCauses()
        {
            long freq = Stopwatch.Frequency;
            double ticksPerMs = freq / 1000.0;

            // 1. Snapped horizontal movement (all deltas purely along X cardinal -> high angle-snap index)
            var snapped = new List<RawInputPacketSample>();
            long t = 0;
            for (int i = 0; i < 220; i++)
            {
                t += (long)(1.0 * ticksPerMs);
                snapped.Add(new RawInputPacketSample { QpcTicks = t, IntervalFromPrevMs = 1.0, IsMouse = true, Dx = 6, Dy = 0 });
            }
            var snapRes = RawInputDiagnosticAnalyzer.AnalyzeMouseMotionStability(snapped);
            Assert.Equal("High", snapRes.Confidence);
            Assert.True(snapRes.AngleSnapSuspected);
            Assert.True(snapRes.AngleSnapScore >= 5.0);

            // 2. Curved non-snapped figure sweep -> low angle-snap score
            var curved = new List<RawInputPacketSample>();
            t = 0;
            for (int i = 0; i < 240; i++)
            {
                t += (long)(1.0 * ticksPerMs);
                double rad = (i % 72) * (2.0 * Math.PI / 72.0);
                int dx = (int)Math.Round(10.0 * Math.Cos(rad));
                int dy = (int)Math.Round(10.0 * Math.Sin(rad));
                curved.Add(new RawInputPacketSample { QpcTicks = t, IntervalFromPrevMs = 1.0, IsMouse = true, Dx = dx, Dy = dy });
            }
            var curveRes = RawInputDiagnosticAnalyzer.AnalyzeMouseMotionStability(curved);
            Assert.False(curveRes.AngleSnapSuspected);

            // 3. Stationary micro-tremor test
            var stationary = new List<RawInputPacketSample>();
            t = 0;
            for (int i = 0; i < 60; i++)
            {
                t += (long)(2.0 * ticksPerMs);
                stationary.Add(new RawInputPacketSample { QpcTicks = t, IntervalFromPrevMs = 2.0, IsMouse = true, Dx = (i % 2 == 0 ? 1 : -1), Dy = 0 });
            }
            var statRes = RawInputDiagnosticAnalyzer.AnalyzeMouseMotionStability(stationary);
            Assert.Equal("Stationary", statRes.MotionMode);
            Assert.True(statRes.StationaryMicroNoiseCount >= 50);

            // 4. Separate root-cause taxonomy classifications
            var dpcSpike = new DpcIsrTraceReportDto
            {
                EtwAvailable = true,
                ProblematicDrivers = new List<DpcIsrDriverStatsDto> { new() { DriverName = "USBXHCI.SYS", MaxDurationUs = 2400 } }
            };
            Assert.Equal(AimShakeClassificationCodes.UsbOrDriver,
                RawInputDiagnosticAnalyzer.ClassifyPrimaryAimShakeCause(false, false, 0.2, 0, null, dpcSpike, null, false, true));

            var badFrames = new PresentMonFrameMetricsDto { Available = true, CoeffVariationPct = 32.0, StutterSpikeCount = 8 };
            Assert.Equal(AimShakeClassificationCodes.FrameTimeInstability,
                RawInputDiagnosticAnalyzer.ClassifyPrimaryAimShakeCause(false, false, 0.2, 0, null, null, badFrames, false, true));

            Assert.Equal(AimShakeClassificationCodes.EmulatorInputMapping,
                RawInputDiagnosticAnalyzer.ClassifyPrimaryAimShakeCause(false, false, 0.2, 0, null, null, null, true, false));

            Assert.Equal(AimShakeClassificationCodes.GameSpecificBehaviour,
                RawInputDiagnosticAnalyzer.ClassifyPrimaryAimShakeCause(false, false, 0.2, 0, null, null, null, false, true));
        }

        [Fact]
        public void DpcAttributionAndContention_NeverFlagsHighFrequencyFastDrivers_AndDetectsTrueSpikesAndBgHogs()
        {
            var samples = new List<DpcIsrSampleRecord>();
            DateTime now = DateTime.UtcNow;

            // Frequent benign driver: 200 fast events (15 us) -> MUST NOT be flagged solely for frequency!
            for (int i = 0; i < 200; i++)
            {
                samples.Add(new DpcIsrSampleRecord
                {
                    TimestampUtc = now,
                    DurationUs = 15.0 + (i % 5),
                    IsIsr = true,
                    CpuCore = i % 4,
                    DriverName = "HDAudBus.sys"
                });
            }

            // Genuinely problematic GPU/Network driver spike: 6 events peaking at 1850 us on core 2
            for (int i = 0; i < 6; i++)
            {
                samples.Add(new DpcIsrSampleRecord
                {
                    TimestampUtc = now,
                    DurationUs = i == 5 ? 1850.0 : 350.0,
                    IsIsr = false,
                    CpuCore = 2,
                    DriverName = "nvlddmkm.sys"
                });
            }

            var report = DpcAndContentionAnalyzer.AnalyzeDpcSamples(samples, 5.0, "Benchmark Game");
            Assert.True(report.EtwAvailable);
            Assert.Equal(6, report.TotalDpcEvents);
            Assert.Equal(200, report.TotalIsrEvents);

            var audio = Assert.Single(report.Drivers, d => d.DriverName == "HDAudBus.sys");
            Assert.False(audio.FlaggedAsSpikeSource);

            var gpu = Assert.Single(report.Drivers, d => d.DriverName == "nvlddmkm.sys");
            Assert.True(gpu.FlaggedAsSpikeSource);
            Assert.Equal("GPU", gpu.DriverCategory);
            Assert.Single(report.ProblematicDrivers);

            // CPU Contention + DPC on saturated Core 2 + Background hog
            var snap = new KernelTelemetrySnapshot { PerCoreCpuPct = new double[] { 25, 30, 94, 20 } };
            var procs = new List<CpuContentionProcessDto>
            {
                new() { Pid = 101, Name = "GameClient", CpuPercent = 28.0 },
                new() { Pid = 202, Name = "BackgroundUpdater", CpuPercent = 14.5 }
            };
            var contention = DpcAndContentionAnalyzer.AnalyzeCpuContention(snap, report, "GameClient", "Game", procs);
            Assert.True(contention.ContentionDetected);
            Assert.True(contention.DpcOnHotCores);
            Assert.Equal(1, contention.SaturatedCoreCount);
            Assert.Single(contention.BackgroundInterference);
            Assert.Equal("BackgroundUpdater", contention.BackgroundInterference[0].Name);
        }

        [Fact]
        public async Task PresentMonCsvParserAndComparison_ComputesConsistent1PctLow_GatesPointOnePctOn1000Frames_AndDetectsMissingExe()
        {
            // 1. Build 100 synthetic frames: 98 at 5.0 ms (200 FPS) and 2 spikes at 20.0 ms (50 FPS) -> P99 = 20.0ms -> 1% Low = 50 FPS
            var lines = new List<string> { "Application,ProcessID,MsBetweenPresents,MsUntilRenderComplete,MsInPresentAPI,PresentMode,Dropped" };
            for (int i = 0; i < 98; i++)
                lines.Add("game.exe,1234,5.00,4.10,0.40,Hardware: Independent Flip,0");
            for (int i = 0; i < 2; i++)
                lines.Add("game.exe,1234,20.00,18.00,0.50,Hardware: Independent Flip,0");

            var samples100 = PresentMonBenchmarkService.ParsePresentMonCsvText(string.Join("\n", lines));
            Assert.Equal(100, samples100.Count);

            var metrics100 = PresentMonBenchmarkService.ComputeMetrics(samples100, "game.exe", 5.0);
            Assert.True(metrics100.Available);
            Assert.Equal("MEASURED", metrics100.Status);
            Assert.Null(metrics100.PointOnePercentLowFps); // < 1000 samples -> MUST stay null!
            Assert.InRange(metrics100.P99FrameTimeMs!.Value, 19.5, 20.1);
            Assert.InRange(metrics100.OnePercentLowFps!.Value, 49.5, 51.5);
            Assert.Equal(2, metrics100.StutterSpikeCount);

            // 2. 1000+ frames -> enables 0.1% Low FPS cleanly
            var lines1000 = new List<string> { "Application,MsBetweenPresents,PresentMode" };
            for (int i = 0; i < 1000; i++)
                lines1000.Add(i == 999 ? "game.exe,25.0,Hardware: Independent Flip" : "game.exe,5.0,Hardware: Independent Flip");
            var samples1000 = PresentMonBenchmarkService.ParsePresentMonCsvText(string.Join("\n", lines1000));
            var metrics1000 = PresentMonBenchmarkService.ComputeMetrics(samples1000, "game.exe", 10.0);
            Assert.NotNull(metrics1000.PointOnePercentLowFps);

            // 3. Before / After comparisons: Improved vs No Proven Improvement vs Regressed
            var baseline = new[] { new PresentMonFrameMetricsDto { Available = true, AverageFps = 180, OnePercentLowFps = 100, P99FrameTimeMs = 10.0 } };
            var flatAfter = new[] { new PresentMonFrameMetricsDto { Available = true, AverageFps = 181, OnePercentLowFps = 101, P99FrameTimeMs = 9.9 } };
            var regressedAfter = new[] { new PresentMonFrameMetricsDto { Available = true, AverageFps = 160, OnePercentLowFps = 80, P99FrameTimeMs = 12.5 } };

            var flatCmp = PresentMonBenchmarkService.CompareSessions("game.exe", baseline, flatAfter);
            Assert.Equal("NO_PROVEN_IMPROVEMENT", flatCmp.Verdict);
            Assert.False(flatCmp.RecommendRollback);

            var regCmp = PresentMonBenchmarkService.CompareSessions("game.exe", baseline, regressedAfter);
            Assert.Equal("REGRESSED", regCmp.Verdict);
            Assert.True(regCmp.RecommendRollback);

            // 4. Edge Case: Missing PresentMon executable MUST return UNAVAILABLE, never fake FPS
            PresentMonBenchmarkService.PresentMonExecutableOverrideForTests = @"Z:\nonexistent\PresentMon.exe";
            try
            {
                var missingRes = await PresentMonBenchmarkService.CaptureLiveAsync("game.exe", 5);
                Assert.False(missingRes.Available);
                Assert.Equal("UNAVAILABLE", missingRes.Status);
                Assert.Null(missingRes.AverageFps);
            }
            finally
            {
                PresentMonBenchmarkService.PresentMonExecutableOverrideForTests = null;
            }
        }

        [Fact]
        public async Task Profiles_ExcludeSpeculativeKernelRealtimePriority_InSafeAndCompetitivePresets()
        {
            var engine = new BiosOptimizer.Core.Implementations.InputOptimizerEngine();
            var safePlan = await engine.PlanInputOptimizationAsync(true, "SafeInputStability");
            Assert.Equal("SafeInputStability", safePlan.SelectedProfile);
            Assert.DoesNotContain(safePlan.Actions, a => a.Id == "scheduling.mouclass_priority" || a.Id == "scheduling.kbdclass_priority");

            var compPlan = await engine.PlanInputOptimizationAsync(true, "CompetitiveGaming");
            Assert.DoesNotContain(compPlan.Actions, a => a.Id == "scheduling.mouclass_priority" || a.Id == "scheduling.kbdclass_priority");
        }
    }
}
