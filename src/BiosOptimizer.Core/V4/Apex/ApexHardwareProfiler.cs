#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Workloads;

namespace BiosOptimizer.Core.V4.Apex
{
    public sealed class ApexHardwareProfiler
    {
        private static readonly Lazy<ApexHardwareProfiler> _instance = new(() => new ApexHardwareProfiler());
        public static ApexHardwareProfiler Instance => _instance.Value;

        private readonly WorkloadDetectionEngine _workloadEngine = new();

        public Task<ApexHardwareProfileDto> CaptureProfileAsync(bool forceRefresh = false)
        {
            var profile = new ApexHardwareProfileDto
            {
                IsAdministrator = ApexRuntimeServices.IsAdministrator()
            };

            try
            {
                var (_, devCtx) = BiosOptimizer.Core.V4.Architecture.AdaptiveOptimizationScanner.Instance
                    .CaptureNormalizedEnvironment(forceRefresh: forceRefresh);
                var hw = HardwareDetectionService.Instance.GetSnapshot();
                var mem = MemoryPressureIntelligenceEngine.Instance.SampleMemoryState();
                bool isAcPower = BiosOptimizer.Core.V4.Architecture.NativePowerMethods.IsOnAcPower() && devCtx.IsOnAcPower;

                profile.CpuName = hw.Cpu.Name;
                profile.PhysicalCores = hw.Cpu.PhysicalCores;
                profile.LogicalProcessors = hw.Cpu.LogicalProcessors;
                profile.IsHybridCpu = hw.Cpu.IsHybridCpu;
                profile.PCoreCount = hw.Cpu.PerformanceCores;
                profile.ECoreCount = hw.Cpu.EfficientCores;
                profile.IsAmdX3D = hw.Cpu.IsAmd3DVcache;
                profile.IsDualCcdAmd3DVcache = hw.Cpu.IsDualCcdAmd3DVcache;

                var primaryGpu = hw.PrimaryGpu;
                profile.GpuName = primaryGpu.Name;
                profile.VramGb = primaryGpu.VramGb;
                profile.SupportsHags = primaryGpu.SupportsHags;
                profile.IsDiscreteGpu = primaryGpu.IsDiscrete;

                profile.TotalRamGb = hw.Memory.InstalledPhysicalGb;
                profile.AvailableRamGb = hw.Memory.AvailablePhysicalGb;
                profile.RamLoadPercent = hw.Memory.LoadPercentage;
                profile.MemoryPressureSeverity = mem.Severity.ToString();

                profile.HasNvmeStorage = hw.Storage.HasNvmeDrive || hw.Storage.SystemDriveIsNvme || HasActiveNvmeController();
                profile.SupportsBypassIo = profile.HasNvmeStorage;
                profile.PrimaryDriveType = profile.HasNvmeStorage && string.Equals(hw.Storage.SystemDriveType, "Fixed Drive", StringComparison.OrdinalIgnoreCase)
                    ? "NVMe SSD"
                    : hw.Storage.SystemDriveType;

                profile.IsOnAcPower = isAcPower;
                profile.ActivePowerPlan = isAcPower ? "AC Performance Capable" : "DC Battery Conserving";

                profile.OsName = string.IsNullOrWhiteSpace(hw.Windows.EditionAndVersion)
                    ? hw.Windows.ProductName
                    : hw.Windows.EditionAndVersion;
                profile.OsBuild = hw.Windows.Ubr > 0
                    ? $"{hw.Windows.BuildNumber}.{hw.Windows.Ubr}"
                    : hw.Windows.BuildNumber;
                profile.IsWindows11 = hw.Windows.OsFamily.Contains("11", StringComparison.OrdinalIgnoreCase) ||
                                      hw.Windows.ProductName.Contains("11", StringComparison.OrdinalIgnoreCase) ||
                                      (int.TryParse(hw.Windows.BuildNumber, out int b) && b >= 22000);

                Process[] allProcs = Array.Empty<Process>();
                try
                {
                    allProcs = Process.GetProcesses();
                    profile.CurrentProcessCount = allProcs.Length;
                    int bg = 0;
                    foreach (var p in allProcs)
                    {
                        try
                        {
                            if (p.SessionId == 0 || p.MainWindowHandle == IntPtr.Zero) bg++;
                        }
                        catch { }
                    }
                    profile.CurrentBackgroundProcessCount = bg;
                }
                catch { }

                var detected = _workloadEngine.DetectActiveWorkloads(allProcs);
                profile.ActiveWorkload = detected.IsGamingDetected ? "Gaming" :
                                         detected.IsStreamingDetected ? "Streaming" :
                                         detected.IsEditingDetected ? "ContentCreation" : "Universal";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ApexHardwareProfiler] {ex.Message}");
            }

            return Task.FromResult(profile);
        }

        private static bool HasActiveNvmeController()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var enumKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\stornvme\Enum", false);
                if (enumKey?.GetValue("Count") is int count && count > 0) return true;
                if (int.TryParse(enumKey?.GetValue("Count")?.ToString(), out int parsed) && parsed > 0) return true;
            }
            catch { }
            return false;
        }

        private static bool GetAcOnlineFallback()
        {
            try
            {
                return GetSystemPowerStatus(out var status) && status.ACLineStatus != 0;
            }
            catch
            {
                return true;
            }
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
    }
}
