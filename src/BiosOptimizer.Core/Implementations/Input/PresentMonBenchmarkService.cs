#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.Implementations.Input
{
    /// <summary>
    /// Intel PresentMon CLI orchestration, CSV parsing, 1% / 0.1% low FPS computation,
    /// stutter spike correlation, and multi-run before/after benchmark comparison engine.
    /// Zero fake FPS counters: returns UNAVAILABLE when PresentMon CLI or valid frame data is absent.
    /// </summary>
    public static class PresentMonBenchmarkService
    {
        public static string? PresentMonExecutableOverrideForTests { get; set; }

        public static string? LocatePresentMonExecutable()
        {
            if (!string.IsNullOrWhiteSpace(PresentMonExecutableOverrideForTests) &&
                File.Exists(PresentMonExecutableOverrideForTests))
            {
                return PresentMonExecutableOverrideForTests;
            }

            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "tools", "PresentMon.exe"),
                Path.Combine(baseDir, "tools", "PresentMon64.exe"),
                Path.Combine(baseDir, "tools", "PresentMon-2.6.1-x64.exe"),
                Path.Combine(baseDir, "PresentMon.exe"),
                @"C:\Program Files\Intel\PresentMon\PresentMon.exe",
                @"C:\tools\PresentMon\PresentMon64.exe",
                @"C:\tools\PresentMon\PresentMon.exe"
            };

            foreach (string path in candidates)
            {
                if (File.Exists(path)) return path;
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    foreach (string exe in new[] { "PresentMon.exe", "PresentMon64.exe" })
                    {
                        try
                        {
                            string candidate = Path.Combine(dir.Trim(), exe);
                            if (File.Exists(candidate)) return candidate;
                        }
                        catch { }
                    }
                }
            }

            return null;
        }

        public static List<PresentMonFrameSample> ParsePresentMonCsv(string csvPath)
        {
            if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
                return new List<PresentMonFrameSample>();

            using var stream = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return ParsePresentMonCsvText(reader.ReadToEnd());
        }

        public static List<PresentMonFrameSample> ParsePresentMonCsvText(string csvContent)
        {
            var samples = new List<PresentMonFrameSample>();
            if (string.IsNullOrWhiteSpace(csvContent)) return samples;

            string[] lines = csvContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) return samples;

            string[] headers = SplitCsvLine(lines[0]);
            var colMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < headers.Length; i++)
            {
                string key = headers[i].Trim();
                if (!string.IsNullOrEmpty(key) && !colMap.ContainsKey(key))
                    colMap[key] = i;
            }

            int idxFt = FindColumn(colMap, "MsBetweenPresents", "msBetweenPresents", "ms_between_presents", "FrameTime");
            if (idxFt < 0) return samples;

            int idxApp = FindColumn(colMap, "Application");
            int idxPid = FindColumn(colMap, "ProcessID", "ProcessId");
            int idxDisplay = FindColumn(colMap, "MsBetweenDisplayChange", "msBetweenDisplayChange");
            int idxPresentApi = FindColumn(colMap, "MsInPresentAPI", "msInPresentAPI", "MsCPUBusy", "CPUBusy");
            int idxRender = FindColumn(colMap, "MsUntilRenderComplete", "msUntilRenderComplete", "MsGPUBusy", "GPUBusy");
            int idxUntilDisp = FindColumn(colMap, "MsUntilDisplayed", "msUntilDisplayed");
            int idxMode = FindColumn(colMap, "PresentMode");
            int idxDropped = FindColumn(colMap, "Dropped", "WasBatched");
            int idxTearing = FindColumn(colMap, "AllowsTearing");

            for (int lineIdx = 1; lineIdx < lines.Length; lineIdx++)
            {
                string line = lines[lineIdx];
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] parts = SplitCsvLine(line);
                if (idxFt >= parts.Length) continue;

                if (!double.TryParse(parts[idxFt], NumberStyles.Float, CultureInfo.InvariantCulture, out double ft))
                    continue;
                if (!double.IsFinite(ft) || ft <= 0.0 || ft >= 10000.0)
                    continue;

                var s = new PresentMonFrameSample
                {
                    Application = idxApp >= 0 && idxApp < parts.Length ? parts[idxApp].Trim() : string.Empty,
                    ProcessId = idxPid >= 0 && idxPid < parts.Length && int.TryParse(parts[idxPid], out int pid) ? pid : 0,
                    MsBetweenPresents = ft,
                    MsBetweenDisplayChange = ReadOptionalDouble(parts, idxDisplay),
                    MsInPresentApi = ReadOptionalDouble(parts, idxPresentApi),
                    MsUntilRenderComplete = ReadOptionalDouble(parts, idxRender),
                    MsUntilDisplayed = ReadOptionalDouble(parts, idxUntilDisp),
                    CpuBusyMs = ReadOptionalDouble(parts, idxPresentApi),
                    GpuBusyMs = ReadOptionalDouble(parts, idxRender),
                    PresentMode = idxMode >= 0 && idxMode < parts.Length && !string.IsNullOrWhiteSpace(parts[idxMode])
                        ? parts[idxMode].Trim() : "Unknown",
                    Dropped = idxDropped >= 0 && idxDropped < parts.Length &&
                              (parts[idxDropped].Trim() == "1" || parts[idxDropped].Trim().Equals("true", StringComparison.OrdinalIgnoreCase)),
                    AllowsTearing = idxTearing >= 0 && idxTearing < parts.Length && parts[idxTearing].Trim() == "1"
                };
                samples.Add(s);
            }

            return samples;
        }

        public static PresentMonFrameMetricsDto ComputeMetrics(
            IReadOnlyList<PresentMonFrameSample> samples,
            string processName,
            double durationSeconds,
            string presentMonPath = "",
            bool processExitedEarly = false,
            DpcIsrTraceReportDto? dpcReport = null,
            CpuContentionReportDto? cpuContention = null)
        {
            var result = new PresentMonFrameMetricsDto
            {
                ProcessName = processName,
                DurationSeconds = Math.Round(durationSeconds, 2),
                PresentMonPath = presentMonPath,
                ProcessExitedEarly = processExitedEarly,
                SampleCount = samples?.Count ?? 0
            };

            if (samples == null || samples.Count < 30)
            {
                result.Available = false;
                result.Status = processExitedEarly ? "PROCESS_EXITED" : "INSUFFICIENT_SAMPLES";
                result.UnavailableReason = processExitedEarly
                    ? $"Target process '{processName}' exited before sufficient frame samples ({result.SampleCount}) were recorded."
                    : $"Insufficient valid PresentMon frames ({result.SampleCount}; minimum 30 required).";
                return result;
            }

            var frameTimes = samples.Select(s => s.MsBetweenPresents).Where(ft => double.IsFinite(ft) && ft > 0).ToList();
            var sorted = frameTimes.OrderBy(x => x).ToList();
            int n = sorted.Count;
            if (n < 30)
            {
                result.Available = false;
                result.Status = "INSUFFICIENT_SAMPLES";
                result.UnavailableReason = "Fewer than 30 finite positive frame intervals captured.";
                return result;
            }

            double mean = sorted.Average();
            double median = RawInputDiagnosticAnalyzer.InterpolatedPercentile(sorted, 0.50);
            double p95 = RawInputDiagnosticAnalyzer.InterpolatedPercentile(sorted, 0.95);
            double p99 = RawInputDiagnosticAnalyzer.InterpolatedPercentile(sorted, 0.99);
            double? p999 = n >= 1000 ? RawInputDiagnosticAnalyzer.InterpolatedPercentile(sorted, 0.999) : null;
            double maxFt = sorted[^1];
            double variance = frameTimes.Select(x => (x - mean) * (x - mean)).Average();
            double stdev = Math.Sqrt(variance);
            double cv = mean > 0 ? (stdev / mean) * 100.0 : 0.0;

            // Consistent PresentMon FPS definitions: Average = 1000 / Mean, 1% Low = 1000 / P99
            double avgFps = 1000.0 / Math.Max(0.05, mean);
            double onePctLow = 1000.0 / Math.Max(0.05, p99);
            double? pointOnePctLow = p999.HasValue ? Math.Round(1000.0 / Math.Max(0.05, p999.Value), 1) : null;

            // Rolling median stutter detector (frame > 2x local 30-frame median)
            int stutters = 0;
            const int halfWin = 15;
            for (int i = 0; i < frameTimes.Count; i++)
            {
                int w0 = Math.Max(0, i - halfWin);
                int w1 = Math.Min(frameTimes.Count - 1, i + halfWin);
                var win = frameTimes.Skip(w0).Take(w1 - w0 + 1).OrderBy(x => x).ToList();
                double localMed = RawInputDiagnosticAnalyzer.InterpolatedPercentile(win, 0.50);
                if (localMed > 0 && frameTimes[i] > localMed * 2.0)
                    stutters++;
            }

            foreach (var g in samples.GroupBy(s => string.IsNullOrWhiteSpace(s.PresentMode) ? "Unknown" : s.PresentMode))
            {
                result.PresentModeDistribution[g.Key] = g.Count();
            }

            var cpuBusys = samples.Where(s => s.CpuBusyMs.HasValue).Select(s => s.CpuBusyMs!.Value).ToList();
            var gpuBusys = samples.Where(s => s.GpuBusyMs.HasValue).Select(s => s.GpuBusyMs!.Value).ToList();
            var dispLats = samples.Where(s => s.MsUntilDisplayed.HasValue).Select(s => s.MsUntilDisplayed!.Value).ToList();

            result.Available = true;
            result.Status = "MEASURED";
            result.SampleCount = n;
            result.AverageFps = Math.Round(avgFps, 1);
            result.OnePercentLowFps = Math.Round(onePctLow, 1);
            result.PointOnePercentLowFps = pointOnePctLow;
            result.PointOnePercentNote = pointOnePctLow.HasValue
                ? $"0.1% Low FPS calculated from P99.9 ({p999!.Value:F2} ms) across {n} frames."
                : $"0.1% Low omitted: only {n} frames captured (requires >= 1,000 frames).";
            result.MedianFrameTimeMs = Math.Round(median, 2);
            result.MeanFrameTimeMs = Math.Round(mean, 2);
            result.P95FrameTimeMs = Math.Round(p95, 2);
            result.P99FrameTimeMs = Math.Round(p99, 2);
            result.MaxFrameTimeMs = Math.Round(maxFt, 2);
            result.FrameTimeStdDevMs = Math.Round(stdev, 2);
            result.FrameTimeVarianceMs2 = Math.Round(variance, 3);
            result.CoeffVariationPct = Math.Round(cv, 1);
            result.CpuBusyMeanMs = cpuBusys.Count > 0 ? Math.Round(cpuBusys.Average(), 2) : null;
            result.GpuBusyMeanMs = gpuBusys.Count > 0 ? Math.Round(gpuBusys.Average(), 2) : null;
            result.MsUntilDisplayedMeanMs = dispLats.Count > 0 ? Math.Round(dispLats.Average(), 2) : null;
            result.DroppedFrames = samples.Count(s => s.Dropped);
            result.StutterSpikeCount = stutters;

            ClassifyFrameBottleneck(result, dpcReport, cpuContention);
            return result;
        }

        private static void ClassifyFrameBottleneck(
            PresentMonFrameMetricsDto m,
            DpcIsrTraceReportDto? dpcReport,
            CpuContentionReportDto? cpuContention)
        {
            if (dpcReport is { EtwAvailable: true, SpikesOver1000Us: >= 3 } && m.StutterSpikeCount > 0)
            {
                m.BottleneckClassification = "DPC_STALL";
                m.Correlations.Add($"Detected {dpcReport.SpikesOver1000Us} DPC/ISR spikes >1000 us alongside {m.StutterSpikeCount} frame-time stutter spikes.");
                return;
            }

            if (cpuContention is { ContentionDetected: true })
            {
                m.BottleneckClassification = "CPU_BOTTLENECK";
                m.Correlations.Add(cpuContention.Summary);
                return;
            }

            if (m.PresentModeDistribution.Keys.Any(k => k.Contains("Composed", StringComparison.OrdinalIgnoreCase)) &&
                !m.PresentModeDistribution.Keys.Any(k => k.Contains("Hardware", StringComparison.OrdinalIgnoreCase)))
            {
                m.BottleneckClassification = "COMPOSITOR_SYNC";
                m.Correlations.Add("Swapchain is running through DWM Composition instead of Hardware Flip / Independent Flip, adding compositor frame queueing.");
                return;
            }

            if (m.GpuBusyMeanMs.HasValue && m.MeanFrameTimeMs.HasValue && m.GpuBusyMeanMs.Value >= m.MeanFrameTimeMs.Value * 0.85)
            {
                m.BottleneckClassification = "GPU_BOTTLENECK";
                m.Correlations.Add($"GPU busy time ({m.GpuBusyMeanMs:F2} ms) accounts for >=85% of average frame time ({m.MeanFrameTimeMs:F2} ms).");
                return;
            }

            m.BottleneckClassification = m.CoeffVariationPct <= 15.0 ? "BALANCED" : "UNKNOWN";
        }

        public static PresentMonBenchmarkComparisonDto CompareSessions(
            string processName,
            IReadOnlyList<PresentMonFrameMetricsDto> baselineRuns,
            IReadOnlyList<PresentMonFrameMetricsDto> postRuns)
        {
            var cmp = new PresentMonBenchmarkComparisonDto
            {
                ProcessName = processName,
                BaselineRuns = baselineRuns?.ToList() ?? new(),
                PostOptimizationRuns = postRuns?.ToList() ?? new()
            };

            var validBase = cmp.BaselineRuns.Where(r => r.Available && r.AverageFps.HasValue && r.OnePercentLowFps.HasValue).ToList();
            var validPost = cmp.PostOptimizationRuns.Where(r => r.Available && r.AverageFps.HasValue && r.OnePercentLowFps.HasValue).ToList();

            if (validBase.Count == 0 || validPost.Count == 0)
            {
                cmp.Verdict = "INSUFFICIENT_DATA";
                cmp.Summary = "Requires valid baseline and post-optimization PresentMon runs to compare frame stability.";
                return cmp;
            }

            cmp.BaselineMeanAvgFps = Math.Round(validBase.Average(r => r.AverageFps!.Value), 1);
            cmp.PostMeanAvgFps = Math.Round(validPost.Average(r => r.AverageFps!.Value), 1);
            cmp.BaselineMeanOnePercentLowFps = Math.Round(validBase.Average(r => r.OnePercentLowFps!.Value), 1);
            cmp.PostMeanOnePercentLowFps = Math.Round(validPost.Average(r => r.OnePercentLowFps!.Value), 1);
            cmp.BaselineMeanP99Ms = Math.Round(validBase.Average(r => r.P99FrameTimeMs ?? 0), 2);
            cmp.PostMeanP99Ms = Math.Round(validPost.Average(r => r.P99FrameTimeMs ?? 0), 2);

            double deltaPct = cmp.BaselineMeanOnePercentLowFps > 0
                ? ((cmp.PostMeanOnePercentLowFps.Value - cmp.BaselineMeanOnePercentLowFps.Value) / cmp.BaselineMeanOnePercentLowFps.Value) * 100.0
                : 0.0;
            cmp.OnePercentLowDeltaPct = Math.Round(deltaPct, 2);
            cmp.P99FrameTimeDeltaMs = Math.Round(cmp.PostMeanP99Ms.Value - cmp.BaselineMeanP99Ms.Value, 2);

            // Conservative variance band: changes inside ±2.5% are within normal run-to-run frame variance
            if (deltaPct >= 2.5)
            {
                cmp.Verdict = "IMPROVED";
                cmp.Summary = $"1% Low FPS improved by +{deltaPct:F1}% ({cmp.BaselineMeanOnePercentLowFps:F1} -> {cmp.PostMeanOnePercentLowFps:F1} FPS); P99 frame time delta {cmp.P99FrameTimeDeltaMs:+0.00;-0.00;0.00} ms.";
            }
            else if (deltaPct <= -3.0)
            {
                cmp.Verdict = "REGRESSED";
                cmp.RecommendRollback = true;
                cmp.Summary = $"1% Low FPS regressed by {deltaPct:F1}% ({cmp.BaselineMeanOnePercentLowFps:F1} -> {cmp.PostMeanOnePercentLowFps:F1} FPS). Automatic rollback recommended.";
            }
            else
            {
                cmp.Verdict = "NO_PROVEN_IMPROVEMENT";
                cmp.Summary = $"Delta ({deltaPct:+0.0;-0.0;0.0}%) is within normal run-to-run variance; no statistically proven 1% low improvement.";
            }

            return cmp;
        }

        public static async Task<PresentMonFrameMetricsDto> CaptureLiveAsync(
            string processName,
            int durationSeconds = 10,
            DpcIsrTraceReportDto? dpcReport = null,
            CpuContentionReportDto? cpuContention = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return new PresentMonFrameMetricsDto
                {
                    Available = false,
                    Status = "UNAVAILABLE",
                    UnavailableReason = "Target game or emulator executable name is required for PresentMon capture."
                };
            }

            string? exe = LocatePresentMonExecutable();
            if (string.IsNullOrWhiteSpace(exe))
            {
                return new PresentMonFrameMetricsDto
                {
                    Available = false,
                    ProcessName = processName,
                    Status = "UNAVAILABLE",
                    UnavailableReason = "Intel PresentMon CLI executable (PresentMon.exe / PresentMon64.exe) not found on host. Place official PresentMon executable in app 'tools' folder or PATH to capture real ETW frame metrics."
                };
            }

            int clampedSec = Math.Clamp(durationSeconds, 3, 60);
            string tempCsv = Path.Combine(Path.GetTempPath(), $"eo_pm_{Guid.NewGuid():N}.csv");
            string cleanProc = Path.GetFileNameWithoutExtension(processName.Trim()) + ".exe";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"-process_name \"{cleanProc}\" -output_file \"{tempCsv}\" -timed {clampedSec} -no_top -stop_existing_session -terminate_after_timed",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return new PresentMonFrameMetricsDto
                    {
                        Available = false,
                        ProcessName = processName,
                        PresentMonPath = exe,
                        Status = "FAILED",
                        UnavailableReason = "Failed to start PresentMon process."
                    };
                }

                bool targetAlive = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(cleanProc)).Length > 0;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedSec + 10));

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(true); } catch { }
                    if (ct.IsCancellationRequested)
                    {
                        return new PresentMonFrameMetricsDto { Available = false, ProcessName = processName, Status = "CANCELLED", UnavailableReason = "Capture cancelled." };
                    }
                }

                bool stillAlive = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(cleanProc)).Length > 0;
                bool exitedEarly = targetAlive && !stillAlive;

                var samples = ParsePresentMonCsv(tempCsv);
                return ComputeMetrics(samples, processName, clampedSec, exe, exitedEarly, dpcReport, cpuContention);
            }
            catch (Exception ex)
            {
                return new PresentMonFrameMetricsDto
                {
                    Available = false,
                    ProcessName = processName,
                    PresentMonPath = exe,
                    Status = "FAILED",
                    UnavailableReason = $"PresentMon execution error: {ex.Message}"
                };
            }
            finally
            {
                try { if (File.Exists(tempCsv)) File.Delete(tempCsv); } catch { }
            }
        }

        private static int FindColumn(Dictionary<string, int> cols, params string[] names)
        {
            foreach (string name in names)
            {
                if (cols.TryGetValue(name, out int idx)) return idx;
            }
            return -1;
        }

        private static double? ReadOptionalDouble(string[] parts, int idx)
        {
            if (idx < 0 || idx >= parts.Length) return null;
            if (double.TryParse(parts[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v))
                return v;
            return null;
        }

        private static string[] SplitCsvLine(string line)
        {
            var result = new List<string>();
            bool inQuotes = false;
            var cur = new System.Text.StringBuilder();
            foreach (char ch in line)
            {
                if (ch == '"') inQuotes = !inQuotes;
                else if (ch == ',' && !inQuotes)
                {
                    result.Add(cur.ToString());
                    cur.Clear();
                }
                else cur.Append(ch);
            }
            result.Add(cur.ToString());
            return result.ToArray();
        }
    }
}
