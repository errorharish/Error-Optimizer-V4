#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using CoreUniversalEligibilityEngine = BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class UniversalCompatibilityMatrixTests
    {
        public static IEnumerable<object[]> WindowsMatrixCases()
        {
            // productName, edition, build, architecture, expectedSupported, expectedTier, expectedWin10, expectedWin11, expectedWindowedVrr
            yield return new object[] { "Windows 10 Enterprise LTSC", "EnterpriseS", 19044, "x64", true, WindowsSupportTier.Supported, true, false, false };
            yield return new object[] { "Windows 10 Home", "Core", 19045, "x64", true, WindowsSupportTier.SupportedWithEosWarning, true, false, false };
            yield return new object[] { "Windows 10 Pro", "Professional", 19045, "x64", true, WindowsSupportTier.SupportedWithEosWarning, true, false, false };
            yield return new object[] { "Windows 10 Pro", "Professional", 19042, "x64", true, WindowsSupportTier.SupportedWithEosWarning, true, false, false };
            yield return new object[] { "Windows 11 Home", "Core", 22000, "x64", true, WindowsSupportTier.SupportedWithEosWarning, false, true, false };
            yield return new object[] { "Windows 11 Home", "Core", 22621, "x64", true, WindowsSupportTier.SupportedWithEosWarning, false, true, true };
            yield return new object[] { "Windows 11 Pro", "Professional", 22631, "x64", true, WindowsSupportTier.SupportedWithEosWarning, false, true, true };
            yield return new object[] { "Windows 11 Enterprise", "Enterprise", 26100, "x64", true, WindowsSupportTier.Supported, false, true, true };
            yield return new object[] { "Windows 11 Education", "Education", 26100, "x64", true, WindowsSupportTier.Supported, false, true, true };
            yield return new object[] { "Windows 10 Pro", "Professional", 18363, "x64", true, WindowsSupportTier.SupportedWithEosWarning, true, false, false };
            yield return new object[] { "Windows 10 Home", "Core", 10240, "x64", false, WindowsSupportTier.Unsupported, true, false, false };
            yield return new object[] { "Windows 8.1 Pro", "Professional", 9600, "x64", false, WindowsSupportTier.Unsupported, false, false, false };
            yield return new object[] { "Windows Server 2022 Standard", "ServerStandard", 20348, "x64", false, WindowsSupportTier.Unsupported, false, false, false };
            yield return new object[] { "Windows 11 Pro", "Professional", 26100, "ARM64", false, WindowsSupportTier.Unsupported, false, true, true };
            yield return new object[] { "Windows 10 Home", "Core", 19045, "x86", false, WindowsSupportTier.Unsupported, true, false, false };
        }

        [Theory]
        [MemberData(nameof(WindowsMatrixCases))]
        public void WindowsCompatibilityMatrix_EvaluatesAllSupportedAndUnsupportedProfiles(
            string productName,
            string edition,
            int build,
            string architecture,
            bool expectedSupported,
            WindowsSupportTier expectedTier,
            bool expectedWin10,
            bool expectedWin11,
            bool expectedWindowedVrr)
        {
            var report = CanonicalSystemIdentity.EvaluateWindowsCompatibility(productName, edition, build, architecture);

            Assert.Equal(expectedSupported, report.IsSupported);
            Assert.Equal(expectedTier, report.Tier);
            Assert.Equal(expectedWin10, report.IsWindows10);
            Assert.Equal(expectedWin11, report.IsWindows11);
            Assert.Equal(expectedWindowedVrr, report.SupportsWindowedOptimizations);
        }

        [Fact]
        public void RegistryTweakEngine_OsRuleGate_EnforcesActualBuildAndOsFamily()
        {
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11", 19045, "x64", "Windows 10 Pro", "Professional"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11", 22631, "x64", "Windows 11 Home", "Core"));

            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 24H2+", 22631, "x64", "Windows 11 Pro", "Professional"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 24H2+", 26100, "x64", "Windows 11 Pro", "Professional"));

            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 19045, "x64", "Windows 10 Pro", "Professional"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 26100, "x64", "Windows 11 Pro", "Professional"));
            // EOS warning on runtime-compatible build (18363 >= 14393) must not block compatible capability; < 14393 (10240) must block
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 18363, "x64", "Windows 10 Pro", "Professional"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 10240, "x64", "Windows 10 Home", "Core"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 20348, "x64", "Windows Server 2022", "ServerStandard"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11", 26100, "ARM64", "Windows 11 Pro", "Professional"));
        }

        [Fact]
        public void HardwareSnapshot_HybridGpuCheck_DistinguishesDualDiscreteFromDgpuIgpu()
        {
            var dualDiscrete = new HardwareSnapshot
            {
                Gpus = new List<GpuDeviceSnapshot>
                {
                    new() { Name = "NVIDIA GeForce RTX 4090", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true },
                    new() { Name = "NVIDIA GeForce RTX 4090", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = false }
                }
            };
            Assert.True(dualDiscrete.HasDiscreteGpu);
            Assert.False(dualDiscrete.IsHybridGpu);

            var laptopHybrid = new HardwareSnapshot
            {
                IsLaptop = true,
                Gpus = new List<GpuDeviceSnapshot>
                {
                    new() { Name = "NVIDIA GeForce RTX 4050 Laptop GPU", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true },
                    new() { Name = "Intel(R) UHD Graphics", Vendor = DetectedGpuVendor.Intel, IsDiscrete = false, IsPrimary = false }
                }
            };
            Assert.True(laptopHybrid.HasDiscreteGpu);
            Assert.True(laptopHybrid.IsHybridGpu);
        }

        public static IEnumerable<object[]> RepresentativeHardwareProfiles()
        {
            // profileName, hwSnapshot, isAcPower, expectHeteroEligible, expectX3dEligible, expectHagsEligible, expectVrrEligible, expectPowerEligible
            yield return new object[]
            {
                "1. Intel Hybrid + NVIDIA RTX Laptop (AC, NVMe, 16GB, Win11 24H2)",
                new HardwareSnapshot
                {
                    IsLaptop = true,
                    Cpu = new CpuHardwareSnapshot { Name = "13th Gen Intel Core i5-13450HX", Vendor = "Intel", IsIntel = true, IsHybridCpu = true, PhysicalCores = 10, LogicalProcessors = 16 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 16, UsablePhysicalGb = 15.7 },
                    Gpus = new List<GpuDeviceSnapshot>
                    {
                        new() { Name = "NVIDIA GeForce RTX 4050 Laptop GPU", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 6.0 },
                        new() { Name = "Intel UHD Graphics", Vendor = DetectedGpuVendor.Intel, IsDiscrete = false }
                    },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Home", Edition = "Core", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                true, true, false, true, true, true
            };

            yield return new object[]
            {
                "2. Intel Non-Hybrid + GTX 1060 Desktop (AC, SATA SSD, 16GB, Win10 22H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core i5-10400", Vendor = "Intel", IsIntel = true, IsHybridCpu = false, PhysicalCores = 6, LogicalProcessors = 12 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 16, UsablePhysicalGb = 16 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "NVIDIA GeForce GTX 1060 6GB", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 6.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = false, HasSataSsd = true, SystemDriveIsNvme = false, SystemDriveType = "SATA SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 10 Pro", Edition = "Professional", BuildNumber = "19045", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, false, true, false, true
            };

            yield return new object[]
            {
                "3. AMD Ryzen Standard + NVIDIA RTX 3070 Desktop (AC, NVMe, 32GB, Win11 23H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "AMD Ryzen 5 5600X", Vendor = "AMD", IsAmd = true, IsHybridCpu = false, IsDualCcdAmd3DVcache = false, PhysicalCores = 6, LogicalProcessors = 12 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 32, UsablePhysicalGb = 31.9 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "NVIDIA GeForce RTX 3070", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 8.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Pro", Edition = "Professional", BuildNumber = "22631", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, false, true, true, true
            };

            yield return new object[]
            {
                "4. AMD Dual-CCD 7950X3D + AMD RX 7900 XTX Desktop (AC, NVMe, 64GB, Win11 24H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "AMD Ryzen 9 7950X3D", Vendor = "AMD", IsAmd = true, IsAmd3DVcache = true, IsDualCcdAmd3DVcache = true, L3CacheInstanceCount = 2, PhysicalCores = 16, LogicalProcessors = 32 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 64, UsablePhysicalGb = 63.8 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "AMD Radeon RX 7900 XTX", Vendor = DetectedGpuVendor.Amd, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 24.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Enterprise", Edition = "Enterprise", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, true, true, true, true
            };

            yield return new object[]
            {
                "5. AMD Ryzen AI Hybrid (Non-Intel!) + Radeon iGPU Laptop (AC, 16GB, Win11 24H2)",
                new HardwareSnapshot
                {
                    IsLaptop = true,
                    Cpu = new CpuHardwareSnapshot { Name = "AMD Ryzen AI 9 HX 370", Vendor = "AMD", IsAmd = true, IsIntel = false, IsHybridCpu = true, IsAmdRyzenAi = true, PhysicalCores = 12, LogicalProcessors = 24 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 16, UsablePhysicalGb = 15.2 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "AMD Radeon 890M Graphics", Vendor = DetectedGpuVendor.Amd, IsDiscrete = false, IsPrimary = true, SupportsHags = true, VramGb = 2.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Home", Edition = "Core", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, false, false, true, true
            };

            yield return new object[]
            {
                "6. Low-Memory Office Laptop (4GB RAM, Intel UHD iGPU, HDD, On Battery, Win10 22H2)",
                new HardwareSnapshot
                {
                    IsLaptop = true,
                    IsOnBattery = true,
                    BatteryPercentage = 45,
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core i3-1005G1", Vendor = "Intel", IsIntel = true, IsHybridCpu = false, PhysicalCores = 2, LogicalProcessors = 4 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 4, UsablePhysicalGb = 3.8 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "Intel UHD Graphics", Vendor = DetectedGpuVendor.Intel, IsDiscrete = false, IsPrimary = true, SupportsHags = false, VramGb = 0.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = false, HasHdd = true, SystemDriveIsNvme = false, SystemDriveType = "SATA HDD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 10 Home", Edition = "Core", BuildNumber = "19045", Architecture = "x64", IsSupportedWindows = true }
                },
                false, false, false, false, false, false
            };

            yield return new object[]
            {
                "7. Gaming Laptop on DC Battery (RTX 4050 + i5-13450HX)",
                new HardwareSnapshot
                {
                    IsLaptop = true,
                    IsOnBattery = true,
                    BatteryPercentage = 60,
                    Cpu = new CpuHardwareSnapshot { Name = "13th Gen Intel Core i5-13450HX", Vendor = "Intel", IsIntel = true, IsHybridCpu = true, PhysicalCores = 10, LogicalProcessors = 16 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "NVIDIA GeForce RTX 4050 Laptop GPU", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 6.0 } },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Home", Edition = "Core", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                false, false, false, true, true, false
            };

            yield return new object[]
            {
                "8. Unsupported EOL Windows 10 Build 18363",
                new HardwareSnapshot
                {
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core i7-13700K", Vendor = "Intel", IsIntel = true, IsHybridCpu = true },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "NVIDIA GeForce RTX 4080", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 16.0 } },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 10 Pro", Edition = "Professional", BuildNumber = "18363", Architecture = "x64", IsSupportedWindows = false, CompatibilityTier = "Unsupported", CompatibilityReason = "EOL build" }
                },
                true, false, false, false, false, false
            };

            yield return new object[]
            {
                "9. AMD Single-CCD 7800X3D + RX 7800 XT (AC, NVMe, 32GB, Win11 23H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "AMD Ryzen 7 7800X3D", Vendor = "AMD", IsAmd = true, IsAmd3DVcache = true, IsDualCcdAmd3DVcache = false, L3CacheInstanceCount = 1, PhysicalCores = 8, LogicalProcessors = 16 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 32, UsablePhysicalGb = 31.8 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "AMD Radeon RX 7800 XT", Vendor = DetectedGpuVendor.Amd, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 16.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Pro", Edition = "Professional", BuildNumber = "22631", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, false, true, true, true
            };

            yield return new object[]
            {
                "10. Intel Core Ultra + Intel Arc B580 (AC, NVMe, 32GB, Win11 24H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core Ultra 7 265K", Vendor = "Intel", IsIntel = true, IsHybridCpu = true, PhysicalCores = 20, LogicalProcessors = 20 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 32, UsablePhysicalGb = 31.7 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "Intel(R) Arc(TM) B580 Graphics", Vendor = DetectedGpuVendor.Intel, IsDiscrete = true, IsPrimary = true, SupportsHags = true, IsIntelArc = true, VramGb = 12.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Education", Edition = "Education", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                true, true, false, true, true, true
            };

            yield return new object[]
            {
                "11. Office Desktop (8GB RAM, Intel UHD, SATA SSD, Win10 LTSC 21H2 19044)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core i5-9400", Vendor = "Intel", IsIntel = true, IsHybridCpu = false, PhysicalCores = 6, LogicalProcessors = 6 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 8, UsablePhysicalGb = 7.8 },
                    Gpus = new List<GpuDeviceSnapshot> { new() { Name = "Intel UHD Graphics 630", Vendor = DetectedGpuVendor.Intel, IsDiscrete = false, IsPrimary = true, SupportsHags = false, VramGb = 0.0 } },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = false, HasSataSsd = true, SystemDriveIsNvme = false, SystemDriveType = "SATA SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 10 Enterprise LTSC", Edition = "EnterpriseS", BuildNumber = "19044", Architecture = "x64", IsSupportedWindows = true }
                },
                true, false, false, false, false, true
            };

            yield return new object[]
            {
                "12. Workstation Dual-GPU + Mixed Storage (64GB, NVMe Boot + HDD Archive, Win11 24H2)",
                new HardwareSnapshot
                {
                    IsLaptop = false,
                    Cpu = new CpuHardwareSnapshot { Name = "Intel Core i9-14900K", Vendor = "Intel", IsIntel = true, IsHybridCpu = true, PhysicalCores = 24, LogicalProcessors = 32 },
                    Memory = new MemoryHardwareSnapshot { InstalledPhysicalGb = 64, UsablePhysicalGb = 63.7 },
                    Gpus = new List<GpuDeviceSnapshot>
                    {
                        new() { Name = "NVIDIA GeForce RTX 4090", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 24.0 },
                        new() { Name = "NVIDIA GeForce RTX 4090", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = false, SupportsHags = true, VramGb = 24.0 }
                    },
                    Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, HasHdd = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                    Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Pro", Edition = "Professional", BuildNumber = "26100", Architecture = "x64", IsSupportedWindows = true }
                },
                true, true, false, true, true, true
            };
        }

        [Theory]
        [MemberData(nameof(RepresentativeHardwareProfiles))]
        public void HardwareCompatibilityMatrix_GatesCandidatesPerDeviceAndOsProfile(
            string profileName,
            HardwareSnapshot hw,
            bool isAcPower,
            bool expectHeteroEligible,
            bool expectX3dEligible,
            bool expectHagsEligible,
            bool expectVrrEligible,
            bool expectPowerEligible)
        {
            Assert.False(string.IsNullOrWhiteSpace(profileName));
            var engine = new CoreUniversalEligibilityEngine();
            var mem = new MemoryPressureDiagnosticsDto { IsActiveWorkloadProtected = false, PhysicalLoadPercent = 35, CommitHeadroomGb = 10, Severity = MemoryPressureSeverity.OptimalBaseline };

            var hetero = new OptimizationCandidateDto { CandidateId = "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY", TargetType = "Registry", TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\HeteroTest", Category = "Core Optimization" };
            var x3d = new OptimizationCandidateDto { CandidateId = "TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK", TargetType = "Registry", TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\X3dTest", Category = "Core Optimization" };
            var hags = new OptimizationCandidateDto { CandidateId = "TUNE_GPU_HAGS", TargetType = "Registry", TargetIdentifier = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchModeTest", Category = "GPU Optimization" };
            var vrr = new OptimizationCandidateDto { CandidateId = "TUNE_CORE_DIRECTX_AGILITY_SDK_HOOKS", TargetType = "Registry", TargetIdentifier = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences\VrrTest", Category = "Core Optimization" };
            var pwr = new OptimizationCandidateDto { CandidateId = "TUNE_POWER_HIGH_PERFORMANCE", TargetType = "PowerScheme", TargetIdentifier = "HighPerformanceTest", Category = "Power & Performance" };

            var map = new Dictionary<string, OptimizationCandidateDto>(StringComparer.OrdinalIgnoreCase)
            {
                [hetero.CandidateId] = hetero,
                [x3d.CandidateId] = x3d,
                [hags.CandidateId] = hags,
                [vrr.CandidateId] = vrr,
                [pwr.CandidateId] = pwr
            };

            engine.EvaluateCandidate(hetero, hw, mem, isAcPower, "Gaming", map, isCustomSelection: true);
            engine.EvaluateCandidate(x3d, hw, mem, isAcPower, "Gaming", map, isCustomSelection: true);
            engine.EvaluateCandidate(hags, hw, mem, isAcPower, "Gaming", map, isCustomSelection: true);
            engine.EvaluateCandidate(vrr, hw, mem, isAcPower, "Gaming", map, isCustomSelection: true);
            engine.EvaluateCandidate(pwr, hw, mem, isAcPower, "Gaming", map, isCustomSelection: true);

            Assert.Equal(expectHeteroEligible, hetero.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE);
            // TUNE_CORE_AMD_X3D_CACHE_SCHEDULER_LOCK executes fail-closed (unverified PPM GUID) and is an eliminated ID:
            // it must never be ELIGIBLE, even on X3D hardware where the matrix row previously expected eligibility.
            _ = expectX3dEligible;
            Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, x3d.EligibilityStatus);
            Assert.Equal(expectHagsEligible, hags.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE);
            Assert.Equal(expectVrrEligible, vrr.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE);
            Assert.Equal(expectPowerEligible, pwr.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE);
        }

        [Fact]
        public void LiveHostHardwareProbe_PopulatesAllUniversalSnapshotsSafely()
        {
            var winId = CanonicalSystemIdentity.GetWindowsIdentity(forceRefresh: true);
            var winCompat = CanonicalSystemIdentity.EvaluateWindowsCompatibility(winId);
            var snap = HardwareDetectionService.Instance.GetSnapshot(forceRefresh: true);

            Assert.True(winId.Build >= 19041);
            Assert.True(winCompat.IsSupported);
            Assert.False(string.IsNullOrWhiteSpace(snap.Cpu.Name));
            Assert.NotEqual("Unknown", snap.Cpu.Vendor);
            Assert.True(snap.Memory.InstalledPhysicalGb > 0);
            Assert.NotEmpty(snap.Gpus);
            Assert.True(snap.Windows.IsSupportedWindows);
            Assert.NotNull(snap.Network);
            Assert.NotNull(snap.Thermal);
            Assert.NotNull(snap.Privileges);
            Assert.True(snap.Privileges.PowerCfgAvailable);
            Assert.False(string.IsNullOrWhiteSpace(snap.Storage.SystemDriveType));
        }
    }
}
