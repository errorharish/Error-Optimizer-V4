#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BiosOptimizer.Core.Implementations.Input
{
    /// <summary>
    /// Passive Raw Input timing, jitter, per-device interval distribution, angle-snap,
    /// stationary sensor noise, and Aim-Shake root-cause classification engine.
    /// Zero input synthesis, hook injection, or modification of HID packets.
    /// </summary>
    public static class RawInputDiagnosticAnalyzer
    {
        public const double IdleGapMultiplier = 10.0;
        public const double BurstCoalesceMultiplier = 0.5;
        public const double LateReportMultiplier = 1.5;
        public const double AbsoluteLongGapMs = 16.0;

        /// <summary>
        /// Computes linearly interpolated percentile p in [0, 1] over an already-sorted non-empty list.
        /// </summary>
        public static double InterpolatedPercentile(IReadOnlyList<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0.0;
            if (sorted.Count == 1) return sorted[0];

            double clampedP = Math.Clamp(p, 0.0, 1.0);
            double rank = clampedP * (sorted.Count - 1);
            int lo = (int)Math.Floor(rank);
            int hi = Math.Min(sorted.Count - 1, lo + 1);
            double frac = rank - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }

        public static RawInputDiagnosticReportDto AnalyzeCapture(
            IReadOnlyList<RawInputPacketSample> packets,
            double durationSeconds,
            double? timerResolutionMs,
            bool cancelled = false)
        {
            var report = new RawInputDiagnosticReportDto
            {
                DurationSeconds = Math.Round(durationSeconds, 2),
                Cancelled = cancelled,
                TimerResolutionMs = timerResolutionMs
            };

            if (cancelled)
            {
                report.Status = "CANCELLED";
                report.Message = "Raw Input capture was cancelled.";
                return report;
            }

            if (packets == null || packets.Count == 0)
            {
                report.Status = "NO_DATA";
                report.Message = "No Raw Input packets observed during capture window.";
                return report;
            }

            var mousePackets = packets.Where(p => p.IsMouse).ToList();
            var kbdPackets = packets.Where(p => p.IsKeyboard).ToList();
            report.TotalMouseEvents = mousePackets.Count;
            report.TotalKeyboardEvents = kbdPackets.Count;

            // Per-device breakdown (distinguishing multiple physical HID handles!)
            foreach (var group in packets.GroupBy(p => $"{(p.IsMouse ? "M" : "K")}|{p.DeviceHandle}|{p.DeviceName}"))
            {
                var devPackets = group.OrderBy(p => p.QpcTicks).ToList();
                var sample = devPackets[0];
                report.PerDeviceTimings.Add(AnalyzeDeviceGroup(
                    sample.DeviceHandle,
                    string.IsNullOrWhiteSpace(sample.DeviceName) ? (sample.IsMouse ? "Mouse" : "Keyboard") : sample.DeviceName,
                    sample.IsMouse ? "Mouse" : "Keyboard",
                    devPackets));
            }

            // Primary pointer timing summary uses mouse stream if present
            var primaryMouse = mousePackets.Count >= 3
                ? AnalyzeDeviceGroup("ALL_MICE", "All Pointer Devices", "Mouse", mousePackets.OrderBy(p => p.QpcTicks).ToList())
                : report.PerDeviceTimings.FirstOrDefault();

            if (mousePackets.Count >= 3)
            {
                report.MotionStability = AnalyzeMouseMotionStability(mousePackets);
            }

            if (primaryMouse == null || primaryMouse.InsufficientData)
            {
                report.HasInput = packets.Count > 0;
                report.Status = "INSUFFICIENT";
                report.Message = $"Captured {packets.Count} packet(s), insufficient active intervals for statistical polling consistency.";
                return report;
            }

            report.HasInput = true;
            report.Status = "MEASURED";
            report.MedianIntervalMs = primaryMouse.MedianIntervalMs;
            report.MeanIntervalMs = primaryMouse.MeanIntervalMs;
            report.StdDevJitterMs = primaryMouse.StdDevJitterMs;
            report.VarianceMs2 = primaryMouse.VarianceMs2;
            report.P95IntervalMs = primaryMouse.P95IntervalMs;
            report.P99IntervalMs = primaryMouse.P99IntervalMs;
            report.MaxIntervalMs = primaryMouse.MaxIntervalMs;
            report.EstimatedPollingHz = primaryMouse.DevicePollingRateHz;
            report.EffectiveArrivalHz = primaryMouse.WindowsArrivalRateHz;
            report.AppDispatchMeanUs = primaryMouse.AppDispatchMeanUs;
            report.LongGapCount = primaryMouse.LongGapCount;
            report.BurstCount = primaryMouse.BurstCoalescedCount;
            report.Message =
                $"Measured {mousePackets.Count} mouse + {kbdPackets.Count} keyboard packets: " +
                $"Median {report.MedianIntervalMs:F2} ms (~{report.EstimatedPollingHz:F0} Hz), " +
                $"P95 {report.P95IntervalMs:F2} ms, P99 {report.P99IntervalMs:F2} ms, Jitter σ={report.StdDevJitterMs:F2} ms.";

            return report;
        }

        public static PerDeviceInputTimingDto AnalyzeDeviceGroup(
            string deviceHandle,
            string deviceName,
            string deviceKind,
            IReadOnlyList<RawInputPacketSample> orderedPackets)
        {
            var dto = new PerDeviceInputTimingDto
            {
                DeviceHandle = deviceHandle,
                DeviceName = deviceName,
                DeviceKind = deviceKind,
                TotalEvents = orderedPackets.Count
            };

            if (orderedPackets.Count < 3)
            {
                dto.InsufficientData = true;
                dto.PollingStatus = "UNKNOWN";
                dto.Summary = $"Insufficient packets ({orderedPackets.Count}) to estimate polling consistency.";
                return dto;
            }

            var rawIntervals = new List<double>(orderedPackets.Count - 1);
            foreach (var p in orderedPackets)
            {
                if (double.IsFinite(p.IntervalFromPrevMs) && p.IntervalFromPrevMs > 0.01 && p.IntervalFromPrevMs < 5000.0)
                    rawIntervals.Add(p.IntervalFromPrevMs);
            }

            if (rawIntervals.Count < 10)
            {
                dto.InsufficientData = true;
                dto.PollingStatus = "UNKNOWN";
                dto.Summary = $"Too few valid inter-event intervals ({rawIntervals.Count}). Continuous motion required.";
                return dto;
            }

            var sortedRaw = rawIntervals.OrderBy(x => x).ToList();
            double rawMedian = InterpolatedPercentile(sortedRaw, 0.50);
            if (rawMedian <= 0.0)
            {
                dto.InsufficientData = true;
                return dto;
            }

            double lowCut = rawMedian * BurstCoalesceMultiplier;
            double highCut = Math.Min(250.0, rawMedian * IdleGapMultiplier);

            var active = new List<double>(rawIntervals.Count);
            int idleExcluded = 0;
            int burstCount = 0;
            int longGaps = 0;
            double lateCutoff = Math.Max(rawMedian * LateReportMultiplier, AbsoluteLongGapMs);

            foreach (double iv in rawIntervals)
            {
                if (iv > highCut)
                {
                    idleExcluded++;
                    continue;
                }
                if (iv < lowCut)
                {
                    burstCount++;
                    continue;
                }
                if (iv > lateCutoff)
                {
                    longGaps++;
                }
                active.Add(iv);
            }

            if (active.Count < 10)
                active = sortedRaw.Where(x => x <= 250.0).ToList();

            if (active.Count < 10)
            {
                dto.InsufficientData = true;
                dto.PollingStatus = "UNKNOWN";
                dto.IdleGapsExcluded = idleExcluded;
                dto.Summary = "Insufficient active intervals after filtering idle pauses.";
                return dto;
            }

            var sortedActive = active.OrderBy(x => x).ToList();
            double median = InterpolatedPercentile(sortedActive, 0.50);
            double mean = sortedActive.Average();
            double variance = sortedActive.Select(x => (x - mean) * (x - mean)).Average();
            double stdDev = Math.Sqrt(variance);
            double p95 = InterpolatedPercentile(sortedActive, 0.95);
            double p99 = InterpolatedPercentile(sortedActive, 0.99);
            double max = sortedActive[^1];

            var dispatchSamples = orderedPackets.Where(p => p.DispatchLatencyUs > 0).Select(p => p.DispatchLatencyUs).ToList();

            dto.ActiveIntervals = active.Count;
            dto.IdleGapsExcluded = idleExcluded;
            dto.BurstCoalescedCount = burstCount;
            dto.LongGapCount = longGaps;
            dto.MedianIntervalMs = Math.Round(median, 3);
            dto.MeanIntervalMs = Math.Round(mean, 3);
            dto.StdDevJitterMs = Math.Round(stdDev, 3);
            dto.VarianceMs2 = Math.Round(variance, 4);
            dto.P95IntervalMs = Math.Round(p95, 3);
            dto.P99IntervalMs = Math.Round(p99, 3);
            dto.MaxIntervalMs = Math.Round(max, 3);
            dto.DevicePollingRateHz = deviceKind == "Mouse" ? Math.Round(1000.0 / Math.Max(0.125, median), 1) : null;
            dto.WindowsArrivalRateHz = Math.Round(1000.0 / Math.Max(0.125, mean), 1);
            dto.AppDispatchMeanUs = dispatchSamples.Count > 0 ? Math.Round(dispatchSamples.Average(), 1) : null;
            dto.PollingStatus = deviceKind == "Mouse" ? "MEASURED" : "UNKNOWN";
            dto.Summary = deviceKind == "Mouse"
                ? $"~{dto.DevicePollingRateHz:F0} Hz median interval ({median:F2} ms), arrival avg {dto.WindowsArrivalRateHz:F0} Hz, σ={stdDev:F2} ms, P99={p99:F2} ms."
                : $"Keyboard events={orderedPackets.Count}, P95={p95:F2} ms, max={max:F2} ms (rate depends on key actuation cadence).";

            return dto;
        }

        /// <summary>
        /// Passive Raw X/Y delta stability, angle-snap tendency (8 ms window vector integration),
        /// stationary-sensor jitter noise, direction reversal, and velocity-spike detection.
        /// </summary>
        public static MouseMotionStabilityMetrics AnalyzeMouseMotionStability(IReadOnlyList<RawInputPacketSample> mousePackets)
        {
            var res = new MouseMotionStabilityMetrics { SampleCount = mousePackets?.Count ?? 0 };
            if (mousePackets == null || mousePackets.Count < 10)
            {
                res.MotionMode = "Insufficient";
                res.Summary = "Insufficient mouse motion packets (< 10) for motion stability analysis.";
                return res;
            }

            long freq = Math.Max(1, System.Diagnostics.Stopwatch.Frequency);
            double ticksPerMs = freq / 1000.0;
            res.DurationMs = Math.Round(Math.Max(0, (mousePackets[^1].QpcTicks - mousePackets[0].QpcTicks) / ticksPerMs), 1);

            double sumDx = 0, sumDy = 0, totalPath = 0;
            int reversals = 0;
            int prevSignX = 0, prevSignY = 0;
            int stationaryMicroCount = 0;
            var speeds = new List<double>(mousePackets.Count);

            for (int i = 0; i < mousePackets.Count; i++)
            {
                int dx = mousePackets[i].Dx;
                int dy = mousePackets[i].Dy;
                sumDx += dx;
                sumDy += dy;
                double dist = Math.Sqrt((double)dx * dx + (double)dy * dy);
                totalPath += dist;

                if (Math.Abs(dx) + Math.Abs(dy) <= 1 && Math.Abs(dx) + Math.Abs(dy) > 0)
                    stationaryMicroCount++;

                int sx = Math.Sign(dx);
                int sy = Math.Sign(dy);
                if ((sx != 0 && prevSignX != 0 && sx != prevSignX) || (sy != 0 && prevSignY != 0 && sy != prevSignY))
                    reversals++;
                if (sx != 0) prevSignX = sx;
                if (sy != 0) prevSignY = sy;

                if (i > 0)
                {
                    double dtMs = (mousePackets[i].QpcTicks - mousePackets[i - 1].QpcTicks) / ticksPerMs;
                    if (dtMs > 0.05 && dist > 0)
                        speeds.Add(dist / dtMs);
                }
            }

            double netDisp = Math.Sqrt(sumDx * sumDx + sumDy * sumDy);
            res.TotalPathCounts = Math.Round(totalPath, 1);
            res.NetDisplacementCounts = Math.Round(netDisp, 1);
            res.DirectionReversalCount = reversals;
            res.StationaryMicroNoiseCount = stationaryMicroCount;

            int spikes = 0;
            if (speeds.Count >= 10)
            {
                var sortedSpd = speeds.OrderBy(x => x).ToList();
                double medSpd = InterpolatedPercentile(sortedSpd, 0.50);
                if (medSpd > 0)
                {
                    spikes = speeds.Count(s => s > medSpd * 5.0);
                }
            }
            res.VelocitySpikeCount = spikes;

            if (totalPath <= 150 && stationaryMicroCount > 5)
            {
                res.MotionMode = "Stationary";
                res.Confidence = mousePackets.Count >= 50 ? "Medium" : "Low";
                res.Summary = $"Stationary sensor noise test: {stationaryMicroCount} single-count tremors / {reversals} axis reversals over {res.DurationMs:F0} ms.";
                return res;
            }

            // 8 ms vector integration for angle-snapping propensity (tolerance ±2.5° around 8 multiples of 45°)
            double totalWindowMag = 0;
            double snappedMag = 0;
            long winStartTicks = mousePackets[0].QpcTicks;
            double wDx = 0, wDy = 0;
            const double snapTolDeg = 2.5;
            double uniformFraction = (8.0 * 2.0 * snapTolDeg) / 360.0; // 1/9 ≈ 0.1111

            void FlushAngleWindow()
            {
                double mag = Math.Sqrt(wDx * wDx + wDy * wDy);
                if (mag < 3.0) return; // ignore single-count rounding noise
                totalWindowMag += mag;
                double deg = Math.Abs(Math.Atan2(Math.Abs(wDy), Math.Abs(wDx)) * (180.0 / Math.PI));
                double distFrom45 = Math.Abs((deg % 45.0) - (deg % 45.0 > 22.5 ? 45.0 : 0.0));
                if (distFrom45 <= snapTolDeg)
                    snappedMag += mag;
            }

            foreach (var p in mousePackets)
            {
                if ((p.QpcTicks - winStartTicks) / ticksPerMs > 8.0)
                {
                    FlushAngleWindow();
                    wDx = 0;
                    wDy = 0;
                    winStartTicks = p.QpcTicks;
                }
                wDx += p.Dx;
                wDy += p.Dy;
            }
            FlushAngleWindow();

            if (totalWindowMag > 200.0)
            {
                double score = Math.Round((snappedMag / totalWindowMag) / uniformFraction, 2);
                res.AngleSnapScore = score;
                res.MotionMode = "ActiveMotion";
                res.Confidence = mousePackets.Count >= 200 && totalWindowMag >= 1000 ? "High"
                               : mousePackets.Count >= 80 ? "Medium" : "Low";
                res.AngleSnapSuspected = score >= 2.2 && res.Confidence != "Low";
                res.Summary = res.AngleSnapSuspected
                    ? $"Elevated cardinal/diagonal alignment ratio ({score:F2}x uniform baseline, Confidence: {res.Confidence}). Verify curved figure-8 motion and mouse firmware Angle Snapping toggle."
                    : $"Active motion stable: Angle-Snap index {score:F2}x (Confidence: {res.Confidence}), velocity spikes={spikes}, reversals={reversals}.";
            }
            else
            {
                res.MotionMode = "Insufficient";
                res.Confidence = "Low";
                res.Summary = $"Low total pointer travel ({totalPath:F0} counts); perform longer figure-8 sweeps for reliable angle-snap confidence.";
            }

            return res;
        }

        public static string ClassifyPrimaryAimShakeCause(
            bool windowsInputSuboptimal,
            bool isWireless,
            double? jitterMs,
            int burstCount,
            MouseMotionStabilityMetrics? motion,
            DpcIsrTraceReportDto? dpcReport,
            PresentMonFrameMetricsDto? frameMetrics,
            bool emulatorActive,
            bool gameActive)
        {
            if (dpcReport is { EtwAvailable: true, ProblematicDrivers.Count: > 0 } || burstCount >= 10)
                return AimShakeClassificationCodes.UsbOrDriver;

            if (frameMetrics is { Available: true, CoeffVariationPct: >= 25.0 } || frameMetrics is { Available: true, StutterSpikeCount: >= 5 })
                return AimShakeClassificationCodes.FrameTimeInstability;

            if (windowsInputSuboptimal)
                return AimShakeClassificationCodes.WindowsInputPath;

            if ((motion != null && (motion.AngleSnapSuspected || motion.StationaryMicroNoiseCount > 15 || motion.VelocitySpikeCount > 5)) ||
                (isWireless && jitterMs is >= 1.5))
                return AimShakeClassificationCodes.MouseSensorOrDevice;

            if (emulatorActive)
                return AimShakeClassificationCodes.EmulatorInputMapping;

            if (gameActive)
                return AimShakeClassificationCodes.GameSpecificBehaviour;

            return AimShakeClassificationCodes.Unknown;
        }
    }
}
