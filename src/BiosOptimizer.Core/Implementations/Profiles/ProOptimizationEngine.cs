#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using BiosOptimizer.Core.Models;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Profiles
{
    public class ProOptimizationDiagnostics
    {
        public bool IsHybridCpu { get; set; }
        public int PerformanceCoreCount { get; set; }
        public int EfficientCoreCount { get; set; }
        public bool CppcSupported { get; set; }
        public bool HasDedicatedGpu { get; set; }
        public double DedicatedVramGb { get; set; }
        public bool NvmeStorageDetected { get; set; }
        public int MmcssSystemResponsiveness { get; set; }
        public bool RssEnabled { get; set; }
        public List<string> ContentionWarnings { get; set; } = new();
        public List<string> Recommendations { get; set; } = new();
    }

    public class ProOptimizationEngine
    {
        private static readonly Lazy<ProOptimizationEngine> _instance = new(() => new ProOptimizationEngine());
        public static ProOptimizationEngine Instance => _instance.Value;

        public ProOptimizationDiagnostics RunDiagnostics()
        {
            var diag = new ProOptimizationDiagnostics();

            // 1. CPU Topology & Hybrid Architecture via Win32 GetLogicalProcessorInformationEx
            int logicalProcessors = Environment.ProcessorCount;
            diag.PerformanceCoreCount = logicalProcessors;
            try
            {
                var (pLogical, eLogical) = DetectHybridLogicalCoreSplit();
                if (eLogical > 0 && pLogical > 0)
                {
                    diag.IsHybridCpu = true;
                    diag.PerformanceCoreCount = pLogical;
                    diag.EfficientCoreCount = eLogical;
                }
            }
            catch { }

            // 2. CPPC (Collaborative Processor Performance Control)
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\89e37796-a416-4a73-9ef1-77886f795cb9");
                diag.CppcSupported = key != null;
            }
            catch { }

            // 3. GPU & VRAM Diagnostics
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
                if (key != null)
                {
                    object? vram = key.GetValue("HardwareInformation.qwMemorySize");
                    if (vram != null)
                    {
                        diag.DedicatedVramGb = Convert.ToDouble(vram) / (1024.0 * 1024.0 * 1024.0);
                        diag.HasDedicatedGpu = diag.DedicatedVramGb >= 2.0;
                    }
                }
            }
            catch { }

            // 4. MMCSS Responsiveness
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile");
                diag.MmcssSystemResponsiveness = Convert.ToInt32(key?.GetValue("SystemResponsiveness") ?? 20);
            }
            catch { }

            // 5. NVMe Storage (authoritative MSFT_PhysicalDisk BusType==17 / Win32_DiskDrive NVMe query)
            try
            {
                diag.NvmeStorageDetected = DetectNvmeDiskPresent();
            }
            catch
            {
                diag.NvmeStorageDetected = false;
            }

            // 6. Build Recommendations
            if (diag.IsHybridCpu)
                diag.Recommendations.Add("Intel Hybrid topology detected: configure Thread Director and CPU Sets to route primary threads to P-Cores.");

            if (diag.CppcSupported)
                diag.Recommendations.Add("CPPC v2 supported: enable autonomous preferred core targeting for high-clock single-threaded boosts.");

            if (diag.MmcssSystemResponsiveness < 20)
                diag.ContentionWarnings.Add($"MMCSS SystemResponsiveness is configured to {diag.MmcssSystemResponsiveness}. Microsoft clamps values <10 to 20; safe clamp of 20 is recommended.");

            if (diag.HasDedicatedGpu)
                diag.Recommendations.Add($"Discrete GPU with {diag.DedicatedVramGb:F1}GB VRAM detected: enable high-performance WDDM priority and 8-second TDR delay.");

            return diag;
        }

        private static (int PLoigical, int ELogical) DetectHybridLogicalCoreSplit()
        {
            int pLogical = 0, eLogical = 0;
            uint len = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref len);
            if (len == 0) return (0, 0);

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, buf, ref len)) return (0, 0);
                var classes = new List<(byte EffClass, int LogicalCount)>();
                int offset = 0;
                while (offset + 8 <= len)
                {
                    int rel = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size <= 0 || offset + size > len) break;
                    if (rel == 0 && size >= 48)
                    {
                        byte effClass = Marshal.ReadByte(buf, offset + 9);
                        ushort groupCount = (ushort)Marshal.ReadInt16(buf, offset + 30);
                        int coreLogical = 0;
                        int gmOffset = offset + 32;
                        for (int g = 0; g < groupCount && gmOffset + 16 <= offset + size; g++)
                        {
                            ulong mask = (ulong)Marshal.ReadInt64(buf, gmOffset);
                            coreLogical += System.Numerics.BitOperations.PopCount(mask);
                            gmOffset += 16;
                        }
                        classes.Add((effClass, coreLogical));
                    }
                    offset += size;
                }
                if (classes.Select(c => c.EffClass).Distinct().Count() > 1)
                {
                    byte maxEff = classes.Max(c => c.EffClass);
                    pLogical = classes.Where(c => c.EffClass == maxEff).Sum(c => c.LogicalCount);
                    eLogical = classes.Where(c => c.EffClass < maxEff).Sum(c => c.LogicalCount);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            return (pLogical, eLogical);
        }

        private static bool DetectNvmeDiskPresent()
        {
#pragma warning disable CA1416
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT BusType FROM MSFT_PhysicalDisk");
                foreach (ManagementObject obj in searcher.Get())
                {
                    if (obj["BusType"] != null && Convert.ToInt32(obj["BusType"]) == 17)
                        return true;
                }
            }
            catch { }
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT PNPDeviceID, Model FROM Win32_DiskDrive");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string pnp = obj["PNPDeviceID"]?.ToString() ?? string.Empty;
                    string model = obj["Model"]?.ToString() ?? string.Empty;
                    if (pnp.Contains("NVME", StringComparison.OrdinalIgnoreCase) || model.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
#pragma warning restore CA1416
            return false;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformationEx(int RelationshipType, IntPtr Buffer, ref uint ReturnedLength);
    }
}
