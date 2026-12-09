#nullable enable
using System;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Power;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.V4.Safety;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    public class SystemIdentityAndPowerTests
    {
        [Fact]
        public void Windows11BuildWithLegacyWin10RegistryProductNameResolvesToWindows11AndPreservesFullEdition()
        {
            var resolved = CanonicalSystemIdentity.ResolveWindowsIdentity(
                registryProductName: "Windows 10 Home Single Language",
                registryEditionId: "CoreSingleLanguage",
                compositionEditionId: "Core",
                displayVersion: "26H2",
                buildNumber: "26300",
                ubr: 10075,
                installationType: "Client",
                wmiCaption: "Microsoft Windows 11 Home Single Language",
                wmiBuildNumber: "26300",
                wmiArchitecture: "64-bit",
                wmiProductType: 1,
                language: "en-GB");

            Assert.True(resolved.IsWindows11);
            Assert.False(resolved.IsWindows10);
            Assert.Equal("Windows 11", resolved.OsFamily);
            Assert.Equal("Home Single Language", resolved.Edition);
            Assert.Equal("Windows 11 Home Single Language", resolved.ProductName);
            Assert.Equal("Windows 11 Home Single Language 26H2", resolved.EditionAndVersion);
            Assert.Equal("26300.10075", resolved.FullBuild);
            Assert.Equal("en-GB", resolved.Language);
            Assert.True(resolved.DiscrepancyDetected);
        }

        [Fact]
        public void Windows10BuildResolvesToWindows10WithEdition()
        {
            var resolved = CanonicalSystemIdentity.ResolveWindowsIdentity(
                registryProductName: "Windows 10 Pro",
                registryEditionId: "Professional",
                compositionEditionId: "Professional",
                displayVersion: "22H2",
                buildNumber: "19045",
                ubr: 4046,
                installationType: "Client",
                wmiCaption: "Microsoft Windows 10 Pro",
                wmiBuildNumber: "19045",
                wmiArchitecture: "64-bit",
                wmiProductType: 1);

            Assert.False(resolved.IsWindows11);
            Assert.True(resolved.IsWindows10);
            Assert.Equal("Windows 10 Pro", resolved.ProductName);
            Assert.Equal("Windows 10 Pro 22H2", resolved.EditionAndVersion);
            Assert.False(resolved.DiscrepancyDetected);
        }

        [Fact]
        public void CanonicalHardwareAndOsIdentityStayConsistentAcrossEngines()
        {
            var os = CanonicalSystemIdentity.GetWindowsIdentity(forceRefresh: true);
            var cpu = CanonicalSystemIdentity.GetCpuTopology(forceRefresh: true);
            var hw = HardwareDetectionService.Instance.GetSnapshot(forceRefresh: true);
            var prof = HardwareProfiler.GetQuickProfile(forceRefresh: true);
            var powerHw = HardwareAnalyzer.Instance.Collect();

            Assert.True(cpu.PhysicalCores > 0);
            Assert.True(cpu.LogicalProcessors >= cpu.PhysicalCores);
            Assert.Equal(cpu.PhysicalCores, hw.Cpu.PhysicalCores);
            Assert.Equal(cpu.LogicalProcessors, hw.Cpu.LogicalProcessors);
            Assert.Equal(cpu.PhysicalCores, prof.CpuPhysicalCores);
            Assert.Equal(cpu.LogicalProcessors, prof.CpuLogicalCores);
            Assert.Equal(cpu.PhysicalCores, powerHw.PhysicalCores);
            Assert.Equal(cpu.LogicalProcessors, powerHw.LogicalCores);
            Assert.False(string.IsNullOrWhiteSpace(os.Language));

            if (os.Build >= 22000)
            {
                Assert.True(os.IsWindows11);
                Assert.StartsWith("Windows 11", hw.Windows.ProductName, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("Windows 11", prof.WindowsVersion, StringComparison.OrdinalIgnoreCase);
                var gpuInfo = GpuRegistryValueEngine.Instance.DetectGpuHardware(forceRescan: true);
                Assert.StartsWith("Windows 11", gpuInfo.WindowsVersion, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task ApplyPowerPlanRejectsNonexistentGuidHonestlyWithoutFalseSuccess()
        {
            var engine = PowerPlanEngine.Instance;
            var (beforeGuid, _) = engine.GetActiveSchemeNative();

            var res = await engine.ApplyPowerPlanAsync(
                "99999999-9999-9999-9999-999999999999",
                PowerPlanChangeSource.USER_REQUEST);

            var (afterGuid, _) = engine.GetActiveSchemeNative();

            Assert.False(res.Success);
            Assert.False(res.Verified);
            Assert.False(res.ActiveSchemeVerified);
            Assert.Contains("not installed", res.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(beforeGuid, afterGuid);
        }

        [Fact]
        public void SafetyKernelStillProtectsTopazAgainstTermination()
        {
            var pol = ProtectedApplicationPolicy.Instance.EvaluateProcessIdentity(
                "Topaz Video AI.exe",
                @"C:\Program Files\Topaz Labs LLC\Topaz Video AI\Topaz Video AI.exe");
            Assert.True(pol.IsProtected);
            Assert.Equal(ProtectedAppCategory.CreativeEditing, pol.Category);
        }
    }
}
