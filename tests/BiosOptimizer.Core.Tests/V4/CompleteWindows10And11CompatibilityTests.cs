#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Xunit;
using LegacyEligibilityEngine = BiosOptimizer.Core.Implementations.UniversalEligibilityEngine;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class CompleteWindows10And11CompatibilityTests
    {
        private static readonly DateTime ReferenceDateUtc = new(2026, 12, 8);

        public static IEnumerable<object[]> Windows10LifecycleCases()
        {
            // feature, productName, editionId, build, isEsu, expectedTier, expectedServiced, expectedRuntimeFloor, expectedGameMode, expectedPowerThrot, expectedGpuPref, expectedHags
            yield return new object[] { "1507", "Windows 10 Home", "Core", 10240, false, WindowsSupportTier.Unsupported, false, false, false, false, false, false };
            yield return new object[] { "1511", "Windows 10 Pro", "Professional", 10586, false, WindowsSupportTier.Unsupported, false, false, false, false, false, false };
            yield return new object[] { "1607", "Windows 10 Pro", "Professional", 14393, false, WindowsSupportTier.SupportedWithEosWarning, false, true, false, false, false, false };
            yield return new object[] { "1607", "Windows 10 Enterprise LTSC 2016", "EnterpriseS", 14393, false, WindowsSupportTier.SupportedWithEosWarning, false, true, false, false, false, false }; // LTSC 2016 extended ended 2026-10-13
            yield return new object[] { "1703", "Windows 10 Pro", "Professional", 15063, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, false, false, false };
            yield return new object[] { "1709", "Windows 10 Education", "Education", 16299, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, false, false };
            yield return new object[] { "1803", "Windows 10 Enterprise", "Enterprise", 17134, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, false };
            yield return new object[] { "1809", "Windows 10 Pro", "Professional", 17763, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, false };
            yield return new object[] { "1809", "Windows 10 Enterprise LTSC 2019", "EnterpriseS", 17763, false, WindowsSupportTier.Supported, true, true, true, true, true, false }; // LTSC 2019 serviced until 2029-01-09
            yield return new object[] { "1903", "Windows 10 Home", "Core", 18362, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, false };
            yield return new object[] { "1909", "Windows 10 Pro", "Professional", 18363, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, false };
            yield return new object[] { "2004", "Windows 10 Pro", "Professional", 19041, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, true };
            yield return new object[] { "20H2", "Windows 10 Enterprise", "Enterprise", 19042, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, true };
            yield return new object[] { "21H1", "Windows 10 Education", "Education", 19043, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, true };
            yield return new object[] { "21H2", "Windows 10 Enterprise LTSC 2021", "EnterpriseS", 19044, false, WindowsSupportTier.Supported, true, true, true, true, true, true }; // LTSC 2021 until 2027-01-12
            yield return new object[] { "21H2", "Windows 10 IoT Enterprise LTSC 2021", "IoTEnterpriseS", 19044, false, WindowsSupportTier.Supported, true, true, true, true, true, true }; // IoT LTSC until 2032-01-13
            yield return new object[] { "22H2", "Windows 10 Home", "Core", 19045, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, true }; // Standard EOS 2025-10-14
            yield return new object[] { "22H2", "Windows 10 Pro", "Professional", 19045, false, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, true, true };
            yield return new object[] { "22H2", "Windows 10 Enterprise", "Enterprise", 19045, true, WindowsSupportTier.Supported, true, true, true, true, true, true }; // Commercial ESU until 2028-10-10
        }

        [Theory]
        [MemberData(nameof(Windows10LifecycleCases))]
        public void Windows10FullBuildMatrix_EvaluatesRuntimeCapabilitiesAndServicing(
            string expectedFeature,
            string productName,
            string editionId,
            int build,
            bool isEsu,
            WindowsSupportTier expectedTier,
            bool expectedServiced,
            bool expectedRuntimeFloor,
            bool expectedGameMode,
            bool expectedPowerThrot,
            bool expectedGpuPref,
            bool expectedHags)
        {
            var r = CanonicalSystemIdentity.EvaluateWindowsCompatibility(productName, editionId, build, "x64", null, isEsu, ReferenceDateUtc);

            Assert.Equal(expectedFeature, r.FeatureUpdate);
            Assert.Equal(expectedTier, r.Tier);
            Assert.Equal(expectedServiced, r.IsMicrosoftServiced);
            Assert.Equal(expectedRuntimeFloor, r.SupportsDotNet8AndWebView2);
            Assert.Equal(expectedRuntimeFloor, r.IsRuntimeCompatible);
            Assert.True(r.IsWindows10);
            Assert.False(r.IsWindows11);
            Assert.Equal(expectedGameMode, r.SupportsGameMode);
            Assert.Equal(expectedPowerThrot, r.SupportsPowerThrottling);
            Assert.Equal(expectedGpuPref, r.SupportsGpuPreference);
            Assert.Equal(expectedHags, r.SupportsHags);
            Assert.False(r.SupportsBypassIo);
            Assert.False(r.SupportsEfficiencyMode);
        }

        public static IEnumerable<object[]> Windows11LifecycleCases()
        {
            // feature, productName, editionId, build, expectedTier, expectedServiced, expectedBypassIo, expectedCopilot, expectedRecallSudo, expectedFuture
            yield return new object[] { "21H2", "Windows 11 Home", "Core", 22000, WindowsSupportTier.SupportedWithEosWarning, false, false, false, false, false }; // Home/Pro EOS 2023-10-10
            yield return new object[] { "22H2", "Windows 11 Pro", "Professional", 22621, WindowsSupportTier.SupportedWithEosWarning, false, true, true, false, false }; // Home/Pro EOS 2024-10-08
            yield return new object[] { "23H2", "Windows 11 Enterprise", "Enterprise", 22631, WindowsSupportTier.SupportedWithEosWarning, false, true, true, false, false }; // Ent/Edu EOS 2026-11-10
            yield return new object[] { "24H2", "Windows 11 Home", "Core", 26100, WindowsSupportTier.SupportedWithEosWarning, false, true, true, true, false }; // 24H2 Home/Pro EOS 2026-10-13
            yield return new object[] { "24H2", "Windows 11 Education", "Education", 26100, WindowsSupportTier.Supported, true, true, true, true, false }; // 24H2 Ent/Edu until 2027-10-12
            yield return new object[] { "24H2", "Windows 11 Enterprise LTSC 2024", "EnterpriseS", 26100, WindowsSupportTier.Supported, true, true, true, true, false }; // LTSC 2024 until 2029-10-09
            yield return new object[] { "25H2", "Windows 11 Pro", "Professional", 26200, WindowsSupportTier.Supported, true, true, true, true, false }; // 25H2 Home/Pro until 2027-10-12
            yield return new object[] { "Build 27500", "Windows 11 Pro", "Professional", 27500, WindowsSupportTier.Supported, true, true, true, true, true };
        }

        [Theory]
        [MemberData(nameof(Windows11LifecycleCases))]
        public void Windows11AndFutureBuildMatrix_AdaptsByCapability(
            string expectedFeature,
            string productName,
            string editionId,
            int build,
            WindowsSupportTier expectedTier,
            bool expectedServiced,
            bool expectedBypassIo,
            bool expectedCopilot,
            bool expectedRecallSudo,
            bool expectedFuture)
        {
            var r = CanonicalSystemIdentity.EvaluateWindowsCompatibility(productName, editionId, build, "x64", null, false, ReferenceDateUtc);

            Assert.Equal(expectedFeature, r.FeatureUpdate);
            Assert.Equal(expectedTier, r.Tier);
            Assert.Equal(expectedServiced, r.IsMicrosoftServiced);
            Assert.True(r.IsWindows11);
            Assert.False(r.IsWindows10);
            Assert.True(r.SupportsDotNet8AndWebView2);
            Assert.True(r.SupportsEfficiencyMode);
            Assert.True(r.SupportsGlobalTimerRequests);
            Assert.Equal(expectedBypassIo, r.SupportsBypassIo);
            Assert.Equal(expectedCopilot, r.SupportsCopilotPolicy);
            Assert.Equal(expectedRecallSudo, r.SupportsRecallAndSudoPolicy);
            Assert.Equal(expectedFuture, r.IsFutureBuild);
        }

        [Fact]
        public void CentralTargetCompatibilityEngine_ProducesAllFiveVerdictsCleanly()
        {
            var win11Pro24H2 = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows 11 Pro", "Professional", 26100, "x64");
            var win11Home23H2 = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows 11 Home", "Core", 22631, "x64");
            var win10Pro22H2 = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows 10 Pro", "Professional", 19045, "x64");
            var server2022 = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows Server 2022", "ServerStandard", 20348, "x64");
            var future27500 = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows 11 Pro", "Professional", 27500, "x64");

            // 1. Applicable (including EOS-warned platforms whose runtime & capabilities match cleanly)
            var ok = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "STORAGE.BYPASSIO", SupportedOsRule = "Windows 11 Build 22621+", RequiresAdmin = true, IsElevated = true },
                win11Pro24H2);
            Assert.Equal(CompatibilityEvaluationStatus.Applicable, ok.Status);

            var okOnWin10Eos = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "GPU.HAGS", SupportedOsRule = "Windows 10 Build 2004+ / Windows 11", RequiresAdmin = true, IsElevated = true },
                win10Pro22H2);
            Assert.Equal(WindowsSupportTier.SupportedWithEosWarning, okOnWin10Eos.SupportTier);
            Assert.Equal(CompatibilityEvaluationStatus.Applicable, okOnWin10Eos.Status);

            // Consumer ESU (expired 2026-10-13) vs Commercial ESU (active until 2028-10-10)
            var consumerEsu = CanonicalSystemIdentity.EvaluateWindowsCompatibility("Windows 10 Home", "Core", 19045, "x64", null, isEsuEnrolled: true, asOfUtc: ReferenceDateUtc);
            Assert.Equal(WindowsSupportTier.SupportedWithEosWarning, consumerEsu.Tier);
            Assert.False(consumerEsu.IsMicrosoftServiced);
            Assert.Equal("2026-10-13", consumerEsu.ServicingEndDate);

            // 2. NotApplicable (Win11 Copilot on Win10 22H2, Pro feature on Home, missing HW)
            var notAppWin10 = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "DEBLOAT.COPILOT", SupportedOsRule = "Windows 11 Build 22621+" },
                win10Pro22H2);
            Assert.Equal(CompatibilityEvaluationStatus.NotApplicable, notAppWin10.Status);

            var notAppEdition = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "GPEDIT", RequiredEdition = "Pro / Enterprise" },
                win11Home23H2);
            Assert.Equal(CompatibilityEvaluationStatus.NotApplicable, notAppEdition.Status);

            // 3. Unsupported (Server / missing Windows API feature)
            var unsuppServer = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "ANY" },
                server2022);
            Assert.Equal(CompatibilityEvaluationStatus.Unsupported, unsuppServer.Status);

            var unsuppApi = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "WMI_FEATURE", HasRequiredWindowsFeature = false, WindowsFeatureName = "SecurityCenter2" },
                win11Pro24H2);
            Assert.Equal(CompatibilityEvaluationStatus.Unsupported, unsuppApi.Status);

            // 4. Blocked (policy protection or missing elevation)
            var blockedUcpd = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "DEFENDER", PolicyRestrictionReason = "Tamper Protection enabled." },
                win11Pro24H2);
            Assert.Equal(CompatibilityEvaluationStatus.Blocked, blockedUcpd.Status);

            var blockedPriv = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "SVC", RequiresAdmin = true, IsElevated = false },
                win11Pro24H2);
            Assert.Equal(CompatibilityEvaluationStatus.Blocked, blockedPriv.Status);

            // 5. NotValidated (build exceeds MaxValidatedBuild)
            var notValidated = CanonicalSystemIdentity.EvaluateTargetCompatibility(
                new TargetCompatibilitySpec { TargetId = "EXPERIMENTAL_KERNEL_TWEAK", MaxValidatedBuild = 26300 },
                future27500);
            Assert.Equal(CompatibilityEvaluationStatus.NotValidated, notValidated.Status);
        }

        [Fact]
        public void RegistryTweakEngine_AllOsAndEditionThresholds_EnforcedAccurately()
        {
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 Build 1703+ / Windows 11", 19045, "x64", "Windows 10 Pro", "Professional"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 Build 1709+ / Windows 11", 14393, "x64", "Windows 10 Enterprise LTSC 2016", "EnterpriseS"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11 Pro / Enterprise", 22631, "x64", "Windows 11 Pro", "Professional"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 10 / 11 Pro / Enterprise", 22631, "x64", "Windows 11 Home", "Core"));
            Assert.False(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 Build 22621+", 22000, "x64", "Windows 11 Home", "Core"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 Build 22621+", 22621, "x64", "Windows 11 Home", "Core"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 24H2+", 26200, "x64", "Windows 11 Pro", "Professional"));
            Assert.True(RegistryTweakEngine.IsWindowsVersionSupportedForProfile("Windows 11 24H2+", 27500, "x64", "Windows 11 Pro", "Professional"));
        }

        [Fact]
        public void OptimizationCatalog_RunFullAudit_ExcludesWin11FeaturesOnWin10AndWin11_21H2()
        {
            var catalog = new OptimizationCatalog();

            var win10Hw = new HardwareSnapshot
            {
                Cpu = new CpuHardwareSnapshot { Name = "AMD Ryzen 5 5600X", Vendor = "AMD", IsAmd = true, IsIntel = false },
                Gpus = new List<GpuDeviceSnapshot> { new() { Name = "NVIDIA GeForce RTX 3070", Vendor = DetectedGpuVendor.Nvidia, IsDiscrete = true, IsPrimary = true, SupportsHags = true, VramGb = 8 } },
                Storage = new StorageHardwareSnapshot { HasNvmeDrive = true, SystemDriveIsNvme = true, SystemDriveType = "NVMe SSD" },
                Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 10 Pro", Edition = "Professional", BuildNumber = "19045", Architecture = "x64", IsSupportedWindows = true }
            };

            var win10Report = catalog.RunFullAudit(win10Hw, dryRun: true);
            foreach (string id in new[] { "DEBLOAT.COPILOT_RUNTIME_DISABLE", "STORAGE.DIRECT_STORAGE_BYPASS_IO", "CPU.INTEL_THREAD_DIRECTOR_HINT" })
            {
                var item = win10Report.Details.FirstOrDefault(d => d.OptimizationId == id);
                Assert.NotNull(item);
                Assert.Equal(OptimizationAuditStatus.NotApplicable, item!.Status);
            }

            var win11_21H2 = new HardwareSnapshot
            {
                Cpu = win10Hw.Cpu,
                Gpus = win10Hw.Gpus,
                Storage = win10Hw.Storage,
                Windows = new WindowsEnvironmentSnapshot { ProductName = "Windows 11 Home", Edition = "Core", BuildNumber = "22000", Architecture = "x64", IsSupportedWindows = true }
            };

            var report21H2 = catalog.RunFullAudit(win11_21H2, dryRun: true);
            var bypassIo21H2 = report21H2.Details.FirstOrDefault(d => d.OptimizationId == "STORAGE.DIRECT_STORAGE_BYPASS_IO");
            Assert.NotNull(bypassIo21H2);
            Assert.Equal(OptimizationAuditStatus.NotApplicable, bypassIo21H2!.Status);
        }

        [Fact]
        public void LegacyEligibilityEngine_IsOsSupported_HandlesSimulatedWin10AndWin11Cleanly()
        {
            var win10Env = new EnvironmentContext { IsWindows10 = true, IsWindows11 = false };
            var win11Env = new EnvironmentContext { IsWindows10 = false, IsWindows11 = true };

            var copilotEntry = new OptimizationEntry { Id = "TEST_COPILOT", Os = new List<string> { "Windows 11 Build 22621+" } };
            var universalEntry = new OptimizationEntry { Id = "TEST_UNIV", Os = new List<string> { "Windows 10", "Windows 11" } };

            Assert.False(LegacyEligibilityEngine.IsOsSupported(copilotEntry, win10Env));
            Assert.True(LegacyEligibilityEngine.IsOsSupported(copilotEntry, win11Env));
            Assert.True(LegacyEligibilityEngine.IsOsSupported(universalEntry, win10Env));
            Assert.True(LegacyEligibilityEngine.IsOsSupported(universalEntry, win11Env));
        }
    }
}
