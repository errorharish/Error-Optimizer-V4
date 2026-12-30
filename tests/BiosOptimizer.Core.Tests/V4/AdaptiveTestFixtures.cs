#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Detection;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Tests.V4
{
    internal sealed class SimulatedDeviceAdapter : IEligibilityDeviceAdapter
    {
        public DeviceOsContextSnapshot Context { get; set; } = new()
        {
            OsName = "Microsoft Windows 11 Home",
            EditionId = "Core",
            BuildNumber = 22631,
            IsElevated = true,
            IsRunningAsSystem = false,
            IsOnAcPower = true,
            IsModernStandby = false
        };

        public HashSet<string> PresentServices { get; } = new(StringComparer.OrdinalIgnoreCase) { "winmgmt", "Dnscache" };
        public HashSet<string> PresentEnumPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PresentRegistrySubKeyParents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, string, string?, RegistryValueKind?, bool, RegistryWriteProbeResult>? RegistryProbeOverride { get; set; }
        public Func<string, ServiceProbeResult>? ServiceProbeOverride { get; set; }
        public string? ActiveUserSidValue { get; set; } = "S-1-5-21-1000-1000-1000-1001";
        public string ActiveUserUnavailableReason { get; set; } = "No interactive console user logged in.";

        public DeviceOsContextSnapshot CaptureDeviceContext() => Context;
        public bool IsElevated() => Context.IsElevated;
        public bool IsRunningAsSystem() => Context.IsRunningAsSystem;
        public string? ResolveActiveUserSid(out string unavailableReason)
        {
            unavailableReason = ActiveUserSidValue == null ? ActiveUserUnavailableReason : string.Empty;
            return ActiveUserSidValue;
        }
        public bool IsOnAcPower() => Context.IsOnAcPower;
        public bool IsModernStandby() => Context.IsModernStandby;
        public bool HasPendingServicingReboot() => Context.HasPendingServicingReboot;

        public RegistryWriteProbeResult ProbeRegistryWrite(
            string hive,
            string subKey,
            string? valueName,
            RegistryValueKind? expectedKind = null,
            bool allowCreateSubKey = true)
        {
            if (RegistryProbeOverride != null)
                return RegistryProbeOverride(hive, subKey, valueName, expectedKind, allowCreateSubKey);

            bool requiresActive = Context.IsRunningAsSystem && hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ActiveUserSidValue);
            bool reqAdmin = !hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) && !Context.IsElevated;
            return new RegistryWriteProbeResult
            {
                Exists = true,
                KeyExists = true,
                ParentExists = true,
                CanWrite = !requiresActive && !reqAdmin,
                RequiresAdmin = reqAdmin,
                RequiresActiveUserSession = requiresActive,
                ResolvedPath = $"{hive}\\{subKey}",
                Reason = reqAdmin
                    ? $"Administrator privileges required to modify '{hive}\\{subKey}'."
                    : (requiresActive ? ActiveUserUnavailableReason : "Simulated writable key.")
            };
        }

        public ServiceProbeResult ProbeServiceAccess(string serviceName)
        {
            if (ServiceProbeOverride != null) return ServiceProbeOverride(serviceName);
            bool exists = PresentServices.Contains(serviceName);
            bool reqAdmin = exists && !Context.IsElevated;
            return new ServiceProbeResult
            {
                Exists = exists,
                StartType = exists ? 3 : null,
                CanWriteConfig = exists && !reqAdmin,
                RequiresAdmin = reqAdmin,
                Reason = !exists
                    ? $"Service '{serviceName}' not found."
                    : (reqAdmin ? $"Administrator privileges required for service '{serviceName}'." : "Writable.")
            };
        }

        public bool ServiceKeyExists(string serviceKeyName) => PresentServices.Contains(serviceKeyName);
        public bool HasEnumSubKeys(string relativeSubKeyPath) => PresentEnumPaths.Contains(relativeSubKeyPath);
        public bool HasRegistrySubKeys(string hive, string subKey, string? namePrefix = null) =>
            PresentRegistrySubKeyParents.Contains($"{hive}\\{subKey}") || PresentEnumPaths.Contains(subKey);
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
    }

    internal sealed record HwScenario(
        string CpuVendor,
        string CpuArch,
        bool IsHybridCpu,
        bool IsDualCcdAmd3DVcache,
        int LogicalCores,
        bool ExactTopology,
        int PciVendorId,
        double VramGb,
        string DriverVersion,
        bool SupportsHags,
        int GpuCount,
        string StorageName,
        string StorageBus,
        string OsBuild,
        string OsName,
        double RamGb,
        int PhysicalCores,
        int ThreadCount)
    {
        public void Apply(HardwareSnapshot s)
        {
            s.Cpu.VendorIdentifier = CpuVendor;
            s.Cpu.InstructionArchitecture = CpuArch;
            s.Cpu.IsHybridCpu = IsHybridCpu;
            s.Cpu.PerformanceCores = IsHybridCpu ? Math.Max(1, PhysicalCores) : 0;
            s.Cpu.EfficientCores = IsHybridCpu ? Math.Max(1, PhysicalCores) : 0;
            s.Cpu.IsDualCcdAmd3DVcache = IsDualCcdAmd3DVcache;
            s.Cpu.LogicalProcessors = LogicalCores;
            s.Cpu.PhysicalCores = PhysicalCores;
            s.Cpu.IsTopologyExact = ExactTopology;

            if (s.Gpus.Count > 0)
            {
                s.Gpus[0].VendorId = (uint)PciVendorId;
                s.Gpus[0].VramGb = VramGb;
                s.Gpus[0].DriverVersion = DriverVersion;
                s.Gpus[0].SupportsHags = SupportsHags;
            }
            s.Windows.BuildNumber = OsBuild;
            s.Windows.Edition = OsName;
            s.Memory.InstalledPhysicalGb = RamGb;
        }

        public AdaptiveDeviceProfile Profile() => SimulatedStrategy.Profile(Apply);

        public static HwScenario Random(Random r)
        {
            string vendor = r.Next(2) == 0 ? "GenuineIntel" : "AuthenticAMD";
            return new HwScenario(
                vendor, "X64", r.Next(2) == 0, false, r.Next(4, 33), r.Next(2) == 0,
                r.Next(2) == 0 ? 0x10DE : 0x1002, r.Next(4, 25), "32.0.15.6094",
                true, 1, "NVMe SSD", "NVMe", "26100", "Windows 11 Pro", r.Next(16, 129), 8, 16);
        }
    }
}
