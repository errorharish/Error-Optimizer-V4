#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.Implementations.Input
{
    public enum InputOptimizationProfileKind
    {
        SafeInputStability,
        CompetitiveGaming,
        FrameTimeStability,
        Custom
    }

    public static class AimShakeClassificationCodes
    {
        public const string WindowsInputPath = "WINDOWS_INPUT_PATH";
        public const string MouseSensorOrDevice = "MOUSE_SENSOR_OR_DEVICE";
        public const string UsbOrDriver = "USB_OR_DRIVER";
        public const string FrameTimeInstability = "FRAME_TIME_INSTABILITY";
        public const string EmulatorInputMapping = "EMULATOR_INPUT_MAPPING";
        public const string GameSpecificBehaviour = "GAME_SPECIFIC_BEHAVIOUR";
        public const string Unknown = "UNKNOWN";
    }

    public sealed class RawInputPacketSample
    {
        public long QpcTicks { get; set; }
        public double IntervalFromPrevMs { get; set; }
        public double DispatchLatencyUs { get; set; }
        public string DeviceHandle { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public bool IsMouse { get; set; } = true;
        public bool IsKeyboard { get; set; }
        public int Dx { get; set; }
        public int Dy { get; set; }
        public ushort RawFlags { get; set; }
    }

    public sealed class PerDeviceInputTimingDto
    {
        public string DeviceHandle { get; set; } = string.Empty;
        public string DeviceName { get; set; } = "Unknown Device";
        public string DeviceKind { get; set; } = "Mouse";
        public int TotalEvents { get; set; }
        public int ActiveIntervals { get; set; }
        public int IdleGapsExcluded { get; set; }
        public int BurstCoalescedCount { get; set; }
        public int LongGapCount { get; set; }
        public double? DevicePollingRateHz { get; set; }
        public double? WindowsArrivalRateHz { get; set; }
        public double? AppDispatchMeanUs { get; set; }
        public double? MedianIntervalMs { get; set; }
        public double? MeanIntervalMs { get; set; }
        public double? StdDevJitterMs { get; set; }
        public double? VarianceMs2 { get; set; }
        public double? P95IntervalMs { get; set; }
        public double? P99IntervalMs { get; set; }
        public double? MaxIntervalMs { get; set; }
        public bool InsufficientData { get; set; }
        public string PollingStatus { get; set; } = "UNKNOWN";
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class RawInputDiagnosticReportDto
    {
        public double DurationSeconds { get; set; }
        public bool Cancelled { get; set; }
        public bool HasInput { get; set; }
        public int TotalMouseEvents { get; set; }
        public int TotalKeyboardEvents { get; set; }
        public double? TimerResolutionMs { get; set; }
        public double? MedianIntervalMs { get; set; }
        public double? MeanIntervalMs { get; set; }
        public double? StdDevJitterMs { get; set; }
        public double? VarianceMs2 { get; set; }
        public double? P95IntervalMs { get; set; }
        public double? P99IntervalMs { get; set; }
        public double? MaxIntervalMs { get; set; }
        public double? EstimatedPollingHz { get; set; }
        public double? EffectiveArrivalHz { get; set; }
        public double? AppDispatchMeanUs { get; set; }
        public int LongGapCount { get; set; }
        public int BurstCount { get; set; }
        public string PipelineRateNote { get; set; } =
            "Windows Raw Input event arrival rate depends on OS scheduling and USB HID transport coalescing; it is related to but distinct from native USB hardware sensor polling and in-game processing rate.";
        public List<PerDeviceInputTimingDto> PerDeviceTimings { get; set; } = new();
        public MouseMotionStabilityMetrics? MotionStability { get; set; }
        public string Status { get; set; } = "NO_DATA"; // MEASURED | INSUFFICIENT | NO_DATA | CANCELLED
        public string Message { get; set; } = string.Empty;
    }

    public sealed class MouseMotionStabilityMetrics
    {
        public int SampleCount { get; set; }
        public double DurationMs { get; set; }
        public double TotalPathCounts { get; set; }
        public double NetDisplacementCounts { get; set; }
        public int DirectionReversalCount { get; set; }
        public int StationaryMicroNoiseCount { get; set; }
        public int VelocitySpikeCount { get; set; }
        public double? AngleSnapScore { get; set; }
        public bool AngleSnapSuspected { get; set; }
        public string Confidence { get; set; } = "Low";
        public string MotionMode { get; set; } = "Mixed"; // Stationary | ActiveMotion | Insufficient
        public string Limitations { get; set; } =
            "Angle-snap scoring compares 8 ms integrated movement vectors to 45° cardinal/diagonal axes; straight deliberate horizontal/vertical drags can naturally elevate the ratio. Circular or figure-8 motion yields higher confidence.";
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class AimShakeFindingDto
    {
        public string Classification { get; set; } = AimShakeClassificationCodes.Unknown;
        public string Severity { get; set; } = "Info"; // Critical | Warning | Info
        public string Confidence { get; set; } = "Low";
        public string Summary { get; set; } = string.Empty;
        public string Evidence { get; set; } = string.Empty;
        public string RecommendedAction { get; set; } = string.Empty;
    }

    public sealed class DpcIsrSampleRecord
    {
        public DateTime TimestampUtc { get; set; }
        public double DurationUs { get; set; }
        public bool IsIsr { get; set; }
        public int CpuCore { get; set; }
        public ulong RoutineAddress { get; set; }
        public string DriverName { get; set; } = "Unknown";
    }

    public sealed class DpcIsrDriverStatsDto
    {
        public string DriverName { get; set; } = string.Empty;
        public string DriverCategory { get; set; } = "Other"; // GPU | USB | Network | Audio | Storage | Kernel/ACPI | Other
        public int DpcCount { get; set; }
        public int IsrCount { get; set; }
        public int TotalEvents => DpcCount + IsrCount;
        public double MeanDurationUs { get; set; }
        public double P95DurationUs { get; set; }
        public double P99DurationUs { get; set; }
        public double MaxDurationUs { get; set; }
        public int SpikesOver500Us { get; set; }
        public int SpikesOver1000Us { get; set; }
        public List<int> CpuCores { get; set; } = new();
        public string Confidence { get; set; } = "Low";
        public bool FlaggedAsSpikeSource { get; set; }
        public string RecommendedAction { get; set; } = string.Empty;
    }

    public sealed class DpcIsrTraceReportDto
    {
        public bool EtwAvailable { get; set; }
        public string UnavailableReason { get; set; } = string.Empty;
        public bool RequiresElevation { get; set; }
        public double TraceDurationSeconds { get; set; }
        public int TotalDpcEvents { get; set; }
        public int TotalIsrEvents { get; set; }
        public double? OverallP95Us { get; set; }
        public double? OverallP99Us { get; set; }
        public double? OverallMaxUs { get; set; }
        public int SpikesOver1000Us { get; set; }
        public string WorkloadContext { get; set; } = "Desktop Idle";
        public Dictionary<int, int> CoreEventDistribution { get; set; } = new();
        public Dictionary<int, double> CoreMaxDurationUs { get; set; } = new();
        public List<DpcIsrDriverStatsDto> Drivers { get; set; } = new();
        public List<DpcIsrDriverStatsDto> ProblematicDrivers { get; set; } = new();
        public string Summary { get; set; } = string.Empty;
    }

    public sealed class CpuContentionProcessDto
    {
        public int Pid { get; set; }
        public string Name { get; set; } = string.Empty;
        public double CpuPercent { get; set; }
        public double WorkingSetMb { get; set; }
        public bool IsProtectedSystem { get; set; }
    }

    public sealed class CpuContentionReportDto
    {
        public bool Available { get; set; }
        public List<double> PerCoreLoadPct { get; set; } = new();
        public double? OverallCpuPct { get; set; }
        public double? MaxCoreLoadPct { get; set; }
        public int SaturatedCoreCount { get; set; }
        public double? CoreImbalancePct { get; set; }
        public string ActiveWorkloadProcess { get; set; } = string.Empty;
        public string ActiveWorkloadCategory { get; set; } = "Desktop / None";
        public double? ActiveWorkloadCpuPct { get; set; }
        public bool DpcOnHotCores { get; set; }
        public bool ThermalOrPowerThrottlingDetected { get; set; }
        public string ThrottlingReason { get; set; } = string.Empty;
        public string PowerPlanName { get; set; } = string.Empty;
        public List<CpuContentionProcessDto> BackgroundInterference { get; set; } = new();
        public bool ContentionDetected { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Recommendations { get; set; } = new();
    }

    public sealed class PresentMonFrameSample
    {
        public string Application { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public double MsBetweenPresents { get; set; }
        public double? MsBetweenDisplayChange { get; set; }
        public double? MsInPresentApi { get; set; }
        public double? MsUntilRenderComplete { get; set; }
        public double? MsUntilDisplayed { get; set; }
        public double? CpuBusyMs { get; set; }
        public double? GpuBusyMs { get; set; }
        public string PresentMode { get; set; } = "Unknown";
        public bool Dropped { get; set; }
        public bool AllowsTearing { get; set; }
    }

    public sealed class PresentMonFrameMetricsDto
    {
        public bool Available { get; set; }
        public string Status { get; set; } = "UNAVAILABLE"; // MEASURED | INSUFFICIENT_SAMPLES | PROCESS_EXITED | UNAVAILABLE | FAILED
        public string UnavailableReason { get; set; } = string.Empty;
        public string PresentMonPath { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public bool ProcessExitedEarly { get; set; }
        public int SampleCount { get; set; }
        public double DurationSeconds { get; set; }
        public double? AverageFps { get; set; }
        public double? OnePercentLowFps { get; set; }
        public double? PointOnePercentLowFps { get; set; }
        public string PointOnePercentNote { get; set; } = "Requires >= 1,000 frame samples for statistical validity.";
        public double? MedianFrameTimeMs { get; set; }
        public double? MeanFrameTimeMs { get; set; }
        public double? P95FrameTimeMs { get; set; }
        public double? P99FrameTimeMs { get; set; }
        public double? MaxFrameTimeMs { get; set; }
        public double? FrameTimeStdDevMs { get; set; }
        public double? FrameTimeVarianceMs2 { get; set; }
        public double? CoeffVariationPct { get; set; }
        public double? CpuBusyMeanMs { get; set; }
        public double? GpuBusyMeanMs { get; set; }
        public double? MsUntilDisplayedMeanMs { get; set; }
        public int DroppedFrames { get; set; }
        public int StutterSpikeCount { get; set; }
        public Dictionary<string, int> PresentModeDistribution { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string BottleneckClassification { get; set; } = "UNKNOWN"; // CPU_BOTTLENECK | GPU_BOTTLENECK | COMPOSITOR_SYNC | DPC_STALL | MEMORY_OR_STREAMING | BALANCED | UNKNOWN
        public string FormulaDocumentation { get; set; } =
            "Average FPS = 1000 / Mean(MsBetweenPresents); 1% Low FPS = 1000 / P99(MsBetweenPresents); 0.1% Low FPS = 1000 / P99.9(MsBetweenPresents) when samples >= 1000.";
        public List<string> Correlations { get; set; } = new();
    }

    public sealed class PresentMonBenchmarkComparisonDto
    {
        public string ProcessName { get; set; } = string.Empty;
        public List<PresentMonFrameMetricsDto> BaselineRuns { get; set; } = new();
        public List<PresentMonFrameMetricsDto> PostOptimizationRuns { get; set; } = new();
        public double? BaselineMeanAvgFps { get; set; }
        public double? PostMeanAvgFps { get; set; }
        public double? BaselineMeanOnePercentLowFps { get; set; }
        public double? PostMeanOnePercentLowFps { get; set; }
        public double? BaselineMeanP99Ms { get; set; }
        public double? PostMeanP99Ms { get; set; }
        public double? OnePercentLowDeltaPct { get; set; }
        public double? P99FrameTimeDeltaMs { get; set; }
        public string Verdict { get; set; } = "INSUFFICIENT_DATA"; // IMPROVED | NO_PROVEN_IMPROVEMENT | REGRESSED | INSUFFICIENT_DATA
        public bool RecommendRollback { get; set; }
        public string Summary { get; set; } = string.Empty;
    }
}
