#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Input;

namespace BiosOptimizer.Core.Implementations.Diagnostics
{
    /// <summary>
    /// On-demand kernel ETW DPC/ISR driver-attribution session &amp; CPU scheduling contention analyzer.
    /// Always stops/releases ETW subscriptions on completion or failure and never flags drivers solely by frequency.
    /// </summary>
    public static class DpcAndContentionAnalyzer
    {
        public static Func<int, IReadOnlyList<DpcIsrSampleRecord>>? DpcCaptureOverrideForTests { get; set; }

        public static string ClassifyDriverCategory(string driverName)
        {
            if (string.IsNullOrWhiteSpace(driverName) || driverName.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                return "Other";

            string d = driverName.ToLowerInvariant();
            if (d.Contains("nvlddmkm") || d.Contains("amdkmd") || d.Contains("igdkmd") || d.Contains("dxgkrnl"))
                return "GPU";
            if (d.Contains("usb") || d.Contains("xhci") || d.Contains("ehci") || d.Contains("hid") || d.Contains("mou") || d.Contains("kbd"))
                return "USB";
            if (d.Contains("ndis") || d.Contains("tcpip") || d.Contains("rtw") || d.Contains("iwlwifi") || d.Contains("net"))
                return "Network";
            if (d.Contains("hdaud") || d.Contains("portcls") || d.Contains("usbbaudio") || d.Contains("nahimic"))
                return "Audio";
            if (d.Contains("stornvme") || d.Contains("storport") || d.Contains("iaStor") || d.Contains("ntfs"))
                return "Storage";
            if (d.Contains("ntoskrnl") || d.Contains("acpi") || d.Contains("hal") || d.Contains("wdf"))
                return "Kernel/ACPI";
            return "Other";
        }

        public static DpcIsrTraceReportDto AnalyzeDpcSamples(
            IReadOnlyList<DpcIsrSampleRecord> samples,
            double durationSeconds,
            string workloadContext,
            bool etwAvailable = true,
            string unavailableReason = "",
            bool requiresElevation = false)
        {
            var report = new DpcIsrTraceReportDto
            {
                EtwAvailable = etwAvailable,
                UnavailableReason = unavailableReason,
                RequiresElevation = requiresElevation,
                TraceDurationSeconds = Math.Round(durationSeconds, 2),
                WorkloadContext = string.IsNullOrWhiteSpace(workloadContext) ? "Desktop Idle" : workloadContext
            };

            if (!etwAvailable)
            {
                report.Summary = unavailableReason;
                return report;
            }

            if (samples == null || samples.Count == 0)
            {
                report.Summary = $"ETW DPC/ISR trace completed ({durationSeconds:F1}s) with 0 events matching threshold.";
                return report;
            }

            report.TotalDpcEvents = samples.Count(s => !s.IsIsr);
            report.TotalIsrEvents = samples.Count(s => s.IsIsr);
            report.SpikesOver1000Us = samples.Count(s => s.DurationUs >= 1000.0);

            var allDurs = samples.Select(s => s.DurationUs).OrderBy(x => x).ToList();
            report.OverallP95Us = Math.Round(RawInputDiagnosticAnalyzer.InterpolatedPercentile(allDurs, 0.95), 1);
            report.OverallP99Us = Math.Round(RawInputDiagnosticAnalyzer.InterpolatedPercentile(allDurs, 0.99), 1);
            report.OverallMaxUs = Math.Round(allDurs[^1], 1);

            foreach (var coreGroup in samples.GroupBy(s => s.CpuCore))
            {
                report.CoreEventDistribution[coreGroup.Key] = coreGroup.Count();
                report.CoreMaxDurationUs[coreGroup.Key] = Math.Round(coreGroup.Max(x => x.DurationUs), 1);
            }

            foreach (var drvGroup in samples.GroupBy(s => string.IsNullOrWhiteSpace(s.DriverName) ? "Unknown" : s.DriverName, StringComparer.OrdinalIgnoreCase))
            {
                var durs = drvGroup.Select(x => x.DurationUs).OrderBy(x => x).ToList();
                double mean = durs.Average();
                double p95 = RawInputDiagnosticAnalyzer.InterpolatedPercentile(durs, 0.95);
                double p99 = RawInputDiagnosticAnalyzer.InterpolatedPercentile(durs, 0.99);
                double max = durs[^1];
                int over500 = durs.Count(x => x >= 500.0);
                int over1000 = durs.Count(x => x >= 1000.0);
                string cat = ClassifyDriverCategory(drvGroup.Key);

                // Evidence rule: never flag a driver solely for high event count when durations remain small (< 500 us)
                bool spikeSource = over1000 >= 1 || (p99 >= 500.0 && durs.Count >= 5);
                string conf = over1000 >= 3 || (max >= 2000.0 && durs.Count >= 10)
                    ? "High"
                    : spikeSource && durs.Count >= 5
                        ? "Medium"
                        : "Low";

                string rec = !spikeSource
                    ? "Normal execution durations observed; no driver action required."
                    : cat switch
                    {
                        "GPU" => "GPU driver DPC spike observed; check PCIe ASPM, driver version, and shader/display overload.",
                        "Network" => "Network driver DPC latency detected; inspect NIC power saving (EEE/Green Ethernet) or driver update.",
                        "Audio" => "Audio subsystem DPC spike; check exclusive mode, APO DSP load, or USB audio buffer.",
                        "USB" => "USB controller/HID DPC spike; inspect USB hub contention or port topology.",
                        "Storage" => "Storage driver DPC spike; check background I/O or disk health.",
                        _ => "Review driver version and workload contention; avoid blind affinity/MSI edits without controlled before/after verification."
                    };

                var drvDto = new DpcIsrDriverStatsDto
                {
                    DriverName = drvGroup.Key,
                    DriverCategory = cat,
                    DpcCount = drvGroup.Count(x => !x.IsIsr),
                    IsrCount = drvGroup.Count(x => x.IsIsr),
                    MeanDurationUs = Math.Round(mean, 1),
                    P95DurationUs = Math.Round(p95, 1),
                    P99DurationUs = Math.Round(p99, 1),
                    MaxDurationUs = Math.Round(max, 1),
                    SpikesOver500Us = over500,
                    SpikesOver1000Us = over1000,
                    CpuCores = drvGroup.Select(x => x.CpuCore).Distinct().OrderBy(c => c).ToList(),
                    Confidence = conf,
                    FlaggedAsSpikeSource = spikeSource,
                    RecommendedAction = rec
                };
                report.Drivers.Add(drvDto);
                if (spikeSource)
                    report.ProblematicDrivers.Add(drvDto);
            }

            report.Drivers = report.Drivers.OrderByDescending(d => d.MaxDurationUs).ThenByDescending(d => d.TotalEvents).ToList();
            report.ProblematicDrivers = report.ProblematicDrivers.OrderByDescending(d => d.MaxDurationUs).ToList();

            report.Summary = report.ProblematicDrivers.Count > 0
                ? $"Captured {report.TotalDpcEvents} DPC / {report.TotalIsrEvents} ISR events (P95={report.OverallP95Us:F0}us, Max={report.OverallMaxUs:F0}us). Flagged driver spike(s): {string.Join(", ", report.ProblematicDrivers.Take(3).Select(d => $"{d.DriverName} ({d.MaxDurationUs:F0}us)"))}"
                : $"Captured {report.TotalDpcEvents} DPC / {report.TotalIsrEvents} ISR events (P95={report.OverallP95Us:F0}us, Max={report.OverallMaxUs:F0}us). No problematic driver spikes (>1000us) observed.";

            return report;
        }

        public static async Task<DpcIsrTraceReportDto> CaptureDpcIsrReportAsync(
            int durationSeconds = 5,
            string workloadContext = "Interactive Capture",
            CancellationToken ct = default)
        {
            int clampedSec = Math.Clamp(durationSeconds, 2, 15);
            if (DpcCaptureOverrideForTests != null)
            {
                var mocked = DpcCaptureOverrideForTests(clampedSec);
                return AnalyzeDpcSamples(mocked, clampedSec, workloadContext, etwAvailable: true);
            }

            if (!BiosOptimizer.Core.V4.Architecture.UniversalDeviceEligibilityProbe.Current.IsElevated())
            {
                return AnalyzeDpcSamples(
                    Array.Empty<DpcIsrSampleRecord>(),
                    0,
                    workloadContext,
                    etwAvailable: false,
                    unavailableReason: "Administrator privilege (or Windows Service running as SYSTEM) is required to open kernel ETW PerfInfo DPC/ISR sessions.",
                    requiresElevation: true);
            }

            var collector = HardwareTelemetryCollector.Instance;
            DateTime startUtc = DateTime.UtcNow;
            collector.AcquireEtwSubscription();
            try
            {
                if (!collector.IsEtwTraceRunning)
                {
                    return AnalyzeDpcSamples(
                        Array.Empty<DpcIsrSampleRecord>(),
                        0,
                        workloadContext,
                        etwAvailable: false,
                        unavailableReason: "Kernel ETW PerfInfo trace session could not be started (possibly an existing NT Kernel Logger contention or OS restriction).",
                        requiresElevation: false);
                }

                await Task.Delay(TimeSpan.FromSeconds(clampedSec), ct).ConfigureAwait(false);
                var samples = collector.GetDetailedDpcSamplesSince(startUtc);
                return AnalyzeDpcSamples(samples, clampedSec, workloadContext, etwAvailable: true);
            }
            catch (OperationCanceledException)
            {
                return AnalyzeDpcSamples(
                    Array.Empty<DpcIsrSampleRecord>(),
                    0,
                    workloadContext,
                    etwAvailable: false,
                    unavailableReason: "DPC/ISR ETW trace cancelled before completion.");
            }
            finally
            {
                collector.ReleaseEtwSubscription();
            }
        }

        public static CpuContentionReportDto AnalyzeCpuContention(
            KernelTelemetrySnapshot? telemetrySnap,
            DpcIsrTraceReportDto? dpcReport,
            string? activeWorkloadProcess = null,
            string? activeWorkloadCategory = null,
            IReadOnlyList<CpuContentionProcessDto>? sampledProcesses = null)
        {
            var report = new CpuContentionReportDto
            {
                Available = telemetrySnap?.PerCoreCpuPct is { Length: > 0 },
                ActiveWorkloadProcess = activeWorkloadProcess ?? string.Empty,
                ActiveWorkloadCategory = string.IsNullOrWhiteSpace(activeWorkloadCategory) ? "Desktop / None" : activeWorkloadCategory
            };

            if (telemetrySnap?.PerCoreCpuPct is { Length: > 0 } perCoreArr)
            {
                report.PerCoreLoadPct = perCoreArr.ToList();
                report.OverallCpuPct = Math.Round(report.PerCoreLoadPct.Average(), 1);
                report.MaxCoreLoadPct = Math.Round(report.PerCoreLoadPct.Max(), 1);
                report.SaturatedCoreCount = report.PerCoreLoadPct.Count(p => p >= 88.0);
                report.CoreImbalancePct = Math.Round(report.MaxCoreLoadPct.Value - report.PerCoreLoadPct.Min(), 1);
            }

            if (dpcReport is { EtwAvailable: true } && report.PerCoreLoadPct.Count > 0)
            {
                foreach (var kv in dpcReport.CoreMaxDurationUs)
                {
                    if (kv.Value >= 1000.0 && kv.Key >= 0 && kv.Key < report.PerCoreLoadPct.Count && report.PerCoreLoadPct[kv.Key] >= 75.0)
                    {
                        report.DpcOnHotCores = true;
                        break;
                    }
                }
            }

            if (telemetrySnap != null)
            {
                if (telemetrySnap.PowerSaverActive == true)
                {
                    report.ThermalOrPowerThrottlingDetected = true;
                    report.ThrottlingReason = "Windows Power Saver battery/power mode active.";
                }
                else if (telemetrySnap.CpuTempC is >= 92.0)
                {
                    report.ThermalOrPowerThrottlingDetected = true;
                    report.ThrottlingReason = $"High CPU package temperature ({telemetrySnap.CpuTempC:F0}°C) risks thermal frequency throttling.";
                }
                else if (telemetrySnap.CpuMaxClockMhz is > 500 && telemetrySnap.CpuClockMhz is > 0 && telemetrySnap.CpuClockMhz < telemetrySnap.CpuMaxClockMhz * 0.45 && report.OverallCpuPct is >= 50.0)
                {
                    report.ThermalOrPowerThrottlingDetected = true;
                    report.ThrottlingReason = $"CPU clock ({telemetrySnap.CpuClockMhz:F0} MHz) is significantly below base/boost ({telemetrySnap.CpuMaxClockMhz:F0} MHz) under load.";
                }
            }

            var bgList = sampledProcesses?.Where(p =>
                    !p.IsProtectedSystem &&
                    !string.Equals(p.Name, activeWorkloadProcess, StringComparison.OrdinalIgnoreCase) &&
                    p.CpuPercent >= 5.0)
                .OrderByDescending(p => p.CpuPercent)
                .Take(8)
                .ToList() ?? new List<CpuContentionProcessDto>();

            report.BackgroundInterference = bgList;

            if (report.SaturatedCoreCount > 0 || bgList.Count > 0 || report.DpcOnHotCores || report.ThermalOrPowerThrottlingDetected)
            {
                report.ContentionDetected = true;
                if (bgList.Count > 0)
                    report.Recommendations.Add($"Background CPU interference detected: {string.Join(", ", bgList.Take(3).Select(b => $"{b.Name} ({b.CpuPercent:F1}%)"))}. Close or deprioritize heavy background updaters/browsers during competitive play.");
                if (report.SaturatedCoreCount > 0 && report.CoreImbalancePct >= 45.0)
                    report.Recommendations.Add($"Single/partial-core saturation detected (Max core {report.MaxCoreLoadPct:F0}%, {report.SaturatedCoreCount} core(s) >= 88%). Check game thread scheduling or MMCSS priority.");
                if (report.DpcOnHotCores)
                    report.Recommendations.Add("High DPC latency (>1000 us) observed on saturated CPU core(s). Inspect problematic driver list.");
                if (report.ThermalOrPowerThrottlingDetected)
                    report.Recommendations.Add(report.ThrottlingReason);
            }

            report.Summary = !report.Available
                ? "Per-core CPU scheduling contention metrics unavailable."
                : report.ContentionDetected
                    ? $"Contention detected (Overall {report.OverallCpuPct:F0}%, Max Core {report.MaxCoreLoadPct:F0}%, Background hogs: {bgList.Count})."
                    : $"CPU scheduling clean (Overall {report.OverallCpuPct:F0}%, Max Core {report.MaxCoreLoadPct:F0}%, no background interference).";

            return report;
        }
    }
}
