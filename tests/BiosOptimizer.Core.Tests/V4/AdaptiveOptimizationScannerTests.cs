#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Safety;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class AdaptiveOptimizationScannerTests
    {
        private const double GiB = 1024.0 * 1024.0 * 1024.0;

        private sealed class FakeProfileSource : IAdaptiveHardwareProfileSource
        {
            public AdaptiveDeviceProfile Current { get; set; }
            public int InvalidateCount { get; private set; }
            public int RefreshCalls { get; private set; }

            public FakeProfileSource(AdaptiveDeviceProfile initial) => Current = initial;

            public AdaptiveDeviceProfile GetCurrent(bool forceRefresh = false)
            {
                if (forceRefresh) RefreshCalls++;
                return Current;
            }

            public System.Threading.Tasks.Task<AdaptiveDeviceProfile> GetCurrentAsync(bool forceRefresh = false, System.Threading.CancellationToken ct = default)
                => System.Threading.Tasks.Task.FromResult(GetCurrent(forceRefresh));

            public void Invalidate() => InvalidateCount++;
            public event Action<AdaptiveDeviceProfile>? HardwareProfileChanged { add { } remove { } }
        }

        private sealed class FakeDeviceAdapter : IEligibilityDeviceAdapter
        {
            public DeviceOsContextSnapshot Context { get; set; } = new()
            {
                OsName = "Windows 11 Pro",
                EditionId = "Professional",
                BuildNumber = 26100,
                Architecture = "X64",
                IsElevated = true,
                IsOnAcPower = true
            };

            public RegistryWriteProbeResult NextRegistryProbe { get; set; } = new()
            {
                Exists = true,
                KeyExists = true,
                ParentExists = true,
                CanWrite = true
            };

            public ServiceProbeResult NextServiceProbe { get; set; } = new()
            {
                Exists = true,
                StartType = 3,
                CanWriteConfig = true
            };

            public DeviceOsContextSnapshot CaptureDeviceContext() => Context;
            public bool IsElevated() => Context.IsElevated;
            public bool IsRunningAsSystem() => Context.IsRunningAsSystem;
            public string? ResolveActiveUserSid(out string unavailableReason)
            {
                unavailableReason = string.IsNullOrWhiteSpace(Context.ActiveUserSid) ? "No active interactive session." : string.Empty;
                return Context.ActiveUserSid;
            }
            public bool IsOnAcPower() => Context.IsOnAcPower;
            public bool IsModernStandby() => Context.IsModernStandby;
            public bool HasPendingServicingReboot() => Context.HasPendingServicingReboot;
            public RegistryWriteProbeResult ProbeRegistryWrite(string hive, string subKey, string? valueName, RegistryValueKind? expectedKind = null, bool allowCreateSubKey = true)
                => NextRegistryProbe;
            public ServiceProbeResult ProbeServiceAccess(string serviceName) => NextServiceProbe;
            public bool ServiceKeyExists(string serviceKeyName) => NextServiceProbe.Exists;
            public bool HasEnumSubKeys(string relativeSubKeyPath) => true;
            public bool HasRegistrySubKeys(string hive, string subKey, string? namePrefix = null) => true;
            public bool FileExists(string path) => true;
            public bool DirectoryExists(string path) => true;
        }

        private static HardwareSnapshot CreateAttributedSnapshot(
            bool isLaptop = false,
            bool batteryPresent = false,
            bool touch = false,
            string manufacturer = "ASUS",
            string model = "ROG MAXIMUS",
            string edition = "Professional",
            int cores = 8,
            double ramGb = 32,
            string cpuModel = "Intel Core i7-14700K",
            string cpuVendor = "GenuineIntel",
            double vramGb = 12,
            string gpuDriver = "32.0.15.6094",
            int build = 26100)
        {
            var diag = new HardwareDetectionDiagnostics();
            foreach (var s in new[]
            {
                HardwareDetectionSections.Cpu, HardwareDetectionSections.CpuInstructionSet, HardwareDetectionSections.SystemIdentity,
                HardwareDetectionSections.Memory, HardwareDetectionSections.MemoryModules, HardwareDetectionSections.Gpu,
                HardwareDetectionSections.OperatingSystem, HardwareDetectionSections.Power, HardwareDetectionSections.Storage,
                HardwareDetectionSections.Firmware, HardwareDetectionSections.FirmwareVirtualization, HardwareDetectionSections.Thermal,
                HardwareDetectionSections.Privileges, HardwareDetectionSections.Network
            })
            {
                diag.MarkCompleted(s);
            }

            var snap = new HardwareSnapshot
            {
                TimestampUtc = DateTime.UtcNow,
                Diagnostics = diag,
                Manufacturer = manufacturer,
                Model = model,
                BiosVersion = "1.0",
                IsLaptop = isLaptop,
                HasTouchScreen = touch,
                HasAudioDevice = true,
                AcLineStatusRaw = 1,
                BatteryFlagRaw = batteryPresent ? (byte)1 : (byte)128,
                Cpu = new CpuHardwareSnapshot
                {
                    Name = cpuModel,
                    VendorIdentifier = cpuVendor,
                    InstructionArchitecture = "X64",
                    PhysicalCores = cores,
                    LogicalProcessors = cores * 2,
                    IsTopologyExact = true,
                    TopologySource = "Simulated",
                    IsHybridCpu = cpuVendor == "GenuineIntel",
                    PerformanceCores = cpuVendor == "GenuineIntel" ? Math.Max(2, cores / 2) : 0,
                    EfficientCores = cpuVendor == "GenuineIntel" ? Math.Max(2, cores / 2) : 0,
                    L3CacheSizesBytes = new List<long> { 30L * 1024 * 1024 },
                    InstructionSetProbed = true,
                    InstructionSetExtensions = new List<string> { "SSE2", "AVX2" },
                    BaseFrequencyGhz = 3.5
                },
                Memory = new MemoryHardwareSnapshot
                {
                    InstalledPhysicalGb = ramGb,
                    UsablePhysicalGb = ramGb - 0.3,
                    SpeedMhz = 5600,
                    DimmCount = 2,
                    TotalSlots = 4
                },
                Windows = new WindowsEnvironmentSnapshot
                {
                    ProductName = $"Windows 11 {edition}",
                    DisplayVersion = "24H2",
                    BuildNumber = build.ToString(),
                    Ubr = 1000,
                    Edition = edition,
                    Architecture = "64-bit (x64)"
                },
                Firmware = new FirmwareHardwareSnapshot { FirmwareTypeRaw = 2, SecureBootRegistryValue = 1, TpmServicePresent = true, VirtualizationFirmwareEnabled = true },
                Thermal = new ThermalHardwareSnapshot { HasThermalSensors = true, SensorCount = 2, ThermalSource = "ACPI ThermalZone" },
                Network = new NetworkHardwareSnapshot { ActiveAdapterCount = 1, HasPhysicalNic = true, MaxLinkSpeedMbps = 2500 },
                Storage = new StorageHardwareSnapshot
                {
                    Devices = new List<StorageDeviceSnapshot>
                    {
                        new()
                        {
                            VolumeName = "C:\\",
                            IsSystemVolume = true,
                            IsMappedToPhysicalDisk = true,
                            Model = "NVMe Drive",
                            InterfaceType = "NVMe",
                            MediaType = "NVMe SSD",
                            PhysicalDiskTotalBytes = 1_000_000_000_000,
                            VolumeTotalBytes = 1_000_000_000_000,
                            VolumeFreeBytes = 500_000_000_000,
                            SmartStatus = "OK"
                        }
                    }
                }
            };
            snap.Gpus.Add(new GpuDeviceSnapshot
            {
                Name = "NVIDIA GeForce RTX 4070",
                VendorId = 0x10DE,
                PciDeviceId = 0x2786,
                IsDiscrete = true,
                IsPrimary = true,
                VramGb = vramGb,
                DriverVersion = gpuDriver,
                DriverDate = "1-1-2026"
            });
            return snap;
        }

        [Fact]
        public void Phase1_DeviceClassification_HandlesAllSixCategoriesAndPartialInputsSafely()
        {
            var desktop = UniversalHardwareProfileBuilder.Build(CreateAttributedSnapshot(isLaptop: false, batteryPresent: false));
            Assert.Equal(DeviceClassificationKind.Desktop, desktop.DeviceClassification.Value);

            var laptop = UniversalHardwareProfileBuilder.Build(CreateAttributedSnapshot(isLaptop: true, batteryPresent: true, manufacturer: "Lenovo", model: "Legion 5"));
            Assert.Equal(DeviceClassificationKind.Laptop, laptop.DeviceClassification.Value);

            var hybrid = UniversalHardwareProfileBuilder.Build(CreateAttributedSnapshot(isLaptop: true, batteryPresent: true, touch: true, manufacturer: "Microsoft", model: "Surface Laptop Studio"));
            Assert.Equal(DeviceClassificationKind.Hybrid, hybrid.DeviceClassification.Value);

            var workstation = UniversalHardwareProfileBuilder.Build(CreateAttributedSnapshot(isLaptop: false, batteryPresent: false, manufacturer: "Dell", model: "Precision 7960", edition: "ProfessionalWorkstation", cores: 24, ramGb: 128, cpuModel: "AMD Ryzen Threadripper PRO"));
            Assert.Equal(DeviceClassificationKind.Workstation, workstation.DeviceClassification.Value);

            var vm = UniversalHardwareProfileBuilder.Build(CreateAttributedSnapshot(isLaptop: false, batteryPresent: false, manufacturer: "VMware, Inc.", model: "VMware Virtual Platform"));
            Assert.Equal(DeviceClassificationKind.VirtualMachine, vm.DeviceClassification.Value);

            var unattributed = UniversalHardwareProfileBuilder.Build(null);
            Assert.Equal(HardwareFieldStatus.Unknown, unattributed.DeviceClassification.Status);
        }

        [Fact]
        public void Phase4_AdaptiveValueIntelligence_SelectsHardwarePowerAndDeviceSpecificValues()
        {
            var desktopSnap = CreateAttributedSnapshot(isLaptop: false, batteryPresent: false, vramGb: 12, gpuDriver: "32.0.15.6094");
            var desktopProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(desktopSnap),
                Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                SourceSnapshot = desktopSnap
            };

            var adapter = new FakeDeviceAdapter();
            // Desktop on AC -> HAGS validated (WDDM 3.2, 12GB VRAM) & Win32PrioritySeparation=38
            var hagsDesktop = AdaptiveOptimizationScanner.SelectAdaptiveValue(desktopProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "gpu.universal.hags",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                    ProposedValue = "2"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE");
            Assert.Equal(AdaptiveValueStatus.Validated, hagsDesktop.ValidationStatus);
            Assert.Equal("2", hagsDesktop.SelectedValue);

            var prioDesktop = AdaptiveOptimizationScanner.SelectAdaptiveValue(desktopProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "core.win32priority",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation",
                    ProposedValue = "38"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION");
            Assert.Equal(AdaptiveValueStatus.Validated, prioDesktop.ValidationStatus);
            Assert.Equal("38", prioDesktop.SelectedValue);

            // Workstation -> Win32PrioritySeparation=24 (sustained compute)
            var wsSnap = CreateAttributedSnapshot(isLaptop: false, batteryPresent: false, manufacturer: "Dell", model: "Precision 7960", edition: "ProfessionalWorkstation", cores: 24, ramGb: 128, cpuModel: "AMD Ryzen Threadripper PRO");
            var wsProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(wsSnap),
                Runtime = desktopProfile.Runtime,
                SourceSnapshot = wsSnap
            };
            var prioWs = AdaptiveOptimizationScanner.SelectAdaptiveValue(wsProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "core.win32priority",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation",
                    ProposedValue = "38"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION");
            Assert.Equal(AdaptiveValueStatus.Validated, prioWs.ValidationStatus);
            Assert.Equal("24", prioWs.SelectedValue);

            // Laptop on Battery -> Aggressive AC power overrides rejected
            var laptopSnap = CreateAttributedSnapshot(isLaptop: true, batteryPresent: true);
            var laptopProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(laptopSnap),
                Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Battery, "Test") },
                SourceSnapshot = laptopSnap
            };
            adapter.Context.IsOnAcPower = false;
            var powerBattery = AdaptiveOptimizationScanner.SelectAdaptiveValue(laptopProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "TUNE_POWER_PLAN_HIGH_PERFORMANCE",
                    ActionType = "SetPowerPlan",
                    RawTarget = "POWER:HIGH_PERFORMANCE",
                    ProposedValue = "Active"
                },
                @"POWER:HIGH_PERFORMANCE");
            Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, powerBattery.ValidationStatus);

            // Virtual Machine -> HAGS / physical power overrides rejected
            var vmSnap = CreateAttributedSnapshot(manufacturer: "VMware, Inc.", model: "VMware Virtual Platform");
            var vmProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(vmSnap),
                Runtime = desktopProfile.Runtime,
                SourceSnapshot = vmSnap
            };
            adapter.Context.IsOnAcPower = true;
            var hagsVm = AdaptiveOptimizationScanner.SelectAdaptiveValue(vmProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "gpu.universal.hags",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                    ProposedValue = "2"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE");
            Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, hagsVm.ValidationStatus);

            // Preserve existing valid SystemResponsiveness=10 instead of blindly overwriting with 20
            var resp = AdaptiveOptimizationScanner.SelectAdaptiveValue(desktopProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "val.mmcss.system_responsiveness",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness",
                    CurrentValue = "10",
                    ProposedValue = "20"
                },
                @"REG:HKLM\SOFTWARE\MICROSOFT\WINDOWS NT\CURRENTVERSION\MULTIMEDIA\SYSTEMPROFILE\SYSTEMRESPONSIVENESS");
            Assert.Equal(AdaptiveValueStatus.PreservedDefault, resp.ValidationStatus);
            Assert.Equal("10", resp.SelectedValue);

            // HAGS rejected on low-VRAM (4GB) adapter
            var lowVramSnap = CreateAttributedSnapshot(vramGb: 4.0);
            var lowVramProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(lowVramSnap),
                Runtime = desktopProfile.Runtime,
                SourceSnapshot = lowVramSnap
            };
            var hagsLowVram = AdaptiveOptimizationScanner.SelectAdaptiveValue(lowVramProfile, adapter.Context,
                new AdaptiveCandidateInput
                {
                    CandidateId = "gpu.universal.hags",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                    ProposedValue = "2"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE");
            Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, hagsLowVram.ValidationStatus);
        }

        [Fact]
        public void Phase2to8_PipelineEnforcesElevenGates_FreshScan_PostRescan_AndDuplicatePreventionAcrossRestarts()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_adaptive_scan_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            try
            {
                string liveState = "0";
                const string rawTarget = @"HKCU\Control Panel\Mouse\CustomTestSetting";
                const string canTarget = @"REG:HKCU\CONTROL PANEL\MOUSE\CUSTOMTESTSETTING";
                GlobalAppliedStateManager.LiveValueOverrideHook = target =>
                    string.Equals(target, canTarget, StringComparison.OrdinalIgnoreCase) ? liveState : null;

                var snap = CreateAttributedSnapshot();
                var hwProf = UniversalHardwareProfileBuilder.Build(snap);
                var profileSource = new FakeProfileSource(new AdaptiveDeviceProfile
                {
                    Revision = 1,
                    Hardware = hwProf,
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = snap
                });
                var adapter = new FakeDeviceAdapter();
                var stateMgr1 = new GlobalAppliedStateManager(tempDir);
                var scanner1 = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgr1);

                var candidates = new[]
                {
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                        CandidateId = "reg.safe.test_item",
                        DisplayName = "Safe Input/Registry Test Setting",
                        ActionType = "SetRegistryValue",
                        RawTarget = rawTarget,
                        ProposedValue = "1",
                        CatalogVersion = "4.2.0",
                        RequiresAdmin = false
                    },
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                        CandidateId = "reg.blocked.spectre",
                        DisplayName = "Blocked Spectre Regressive Test",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\FeatureSettingsOverride",
                        ProposedValue = "3",
                        RequiresAdmin = true
                    },
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.BiosSafe,
                        CandidateId = "bios.audit.secure_boot",
                        DisplayName = "Secure Boot Audit",
                        ActionType = "DiagnosticReadOnly",
                        RawTarget = "SecureBoot",
                        IsReadOnlyAudit = true,
                        SupportsBackup = false
                    }
                };

                // Initial scan must be read-only and pass all 11 gates only for safe item
                var scan1 = scanner1.Scan(AdaptiveScanEngineKind.RegistryIntelligence, candidates, catalogVersion: "4.2.0");
                Assert.True(scan1.IsReadOnlyScan);
                Assert.Equal(1, scan1.EligibleCount);
                Assert.Equal("reg.safe.test_item", Assert.Single(scan1.FinalEligibleCatalog).CandidateId);
                Assert.True(scan1.FinalEligibleCatalog[0].Gates.AllGatesPassed);

                // Safe item stays eligible before execution, blocked stays denied, read-only audit excluded
                var blocked = scan1.Candidates.Single(c => c.CandidateId == "reg.blocked.spectre");
                Assert.False(blocked.Gates.SafetyKernelApproved);
                Assert.False(blocked.IsExecutable);

                // Phase 6 fresh pre-execution scan always forces profile refresh
                int prevRefresh = profileSource.RefreshCalls;
                var freshPre = scanner1.RunFreshPreExecutionScan(AdaptiveScanEngineKind.RegistryIntelligence, candidates, catalogVersion: "4.2.0");
                Assert.True(freshPre.IsFreshPreExecutionScan);
                Assert.True(profileSource.RefreshCalls > prevRefresh);
                Assert.Equal(1, freshPre.EligibleCount);

                // Phase 7+8 simulated verified execution & live state update
                liveState = "1";
                stateMgr1.RecordApplied(
                    canTarget,
                    "reg.safe.test_item",
                    "RegistryIntelligence",
                    "RegistryIntelligence",
                    "0",
                    "1",
                    verified: true,
                    rollbackAvailable: true,
                    "TX_TEST_1",
                    "SetRegistryValue",
                    catalogVersion: "4.2.0",
                    definitionHash: freshPre.FinalEligibleCatalog[0].DefinitionHash,
                    deviceProfileFingerprint: hwProf.Fingerprint,
                    deviceClassification: hwProf.DeviceClassification.Value.ToString());

                // Phase 8 post-execution rescan excludes newly applied optimization
                var postRescan = scanner1.RunPostExecutionRescan(AdaptiveScanEngineKind.RegistryIntelligence, candidates, catalogVersion: "4.2.0");
                Assert.True(postRescan.IsPostExecutionRescan);
                Assert.Equal(0, postRescan.EligibleCount);
                Assert.Equal(1, postRescan.AlreadyOptimizedCount);

                // Simulate full application restart with brand new GlobalAppliedStateManager instance on same tempDir
                var stateMgrRestarted = new GlobalAppliedStateManager(tempDir);
                var scannerRestarted = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgrRestarted);
                var restartScan = scannerRestarted.Scan(AdaptiveScanEngineKind.RegistryIntelligence, candidates, catalogVersion: "4.2.0");
                Assert.Equal(0, restartScan.EligibleCount);
                Assert.Equal(1, restartScan.AlreadyOptimizedCount);

                // Duplicate execution must NOT re-execute when catalog & live state are unchanged;
                // ONLY re-opens when live target state genuinely reverted externally OR catalog/definition materially changed
                liveState = "0";
                var revertedScan = scannerRestarted.RunFreshPreExecutionScan(AdaptiveScanEngineKind.RegistryIntelligence, candidates, catalogVersion: "4.2.0");
                Assert.Equal(1, revertedScan.EligibleCount);
                Assert.Equal(GlobalAppliedStatus.EXTERNALLY_MODIFIED, revertedScan.FinalEligibleCatalog[0].AppliedState);

                // Catalog/definition change re-opens revalidation even when state matched previous version
                liveState = "1";
                var catBumpCandidates = new[]
                {
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                        CandidateId = "reg.safe.test_item",
                        DisplayName = "Safe Input/Registry Test Setting",
                        ActionType = "SetRegistryValue",
                        RawTarget = rawTarget,
                        ProposedValue = "1",
                        CatalogVersion = "4.3.0",
                        RequiresAdmin = false
                    }
                };
                var catalogChangedScan = scannerRestarted.RunFreshPreExecutionScan(AdaptiveScanEngineKind.RegistryIntelligence, catBumpCandidates, catalogVersion: "4.3.0");
                Assert.Equal(1, catalogChangedScan.EligibleCount);
                Assert.Equal(GlobalAppliedStatus.REVALIDATION_REQUIRED, catalogChangedScan.FinalEligibleCatalog[0].AppliedState);
            }
            finally
            {
                GlobalAppliedStateManager.LiveValueOverrideHook = prevHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Phase3And8_AllSevenEngineKindsSupported_AndIncompleteRollbackFlagged()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_adaptive_7eng_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            try
            {
                var snap = CreateAttributedSnapshot();
                var profileSource = new FakeProfileSource(new AdaptiveDeviceProfile
                {
                    Revision = 1,
                    Hardware = UniversalHardwareProfileBuilder.Build(snap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = snap
                });
                var adapter = new FakeDeviceAdapter();
                adapter.Context.IsElevated = false; // Standard user: HKLM/Service targets must be blocked at Preflight Permissions!
                const string hklmCan = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\SESSION MANAGER\MEMORY MANAGEMENT\LARGESYSTEMCACHE";
                GlobalAppliedStateManager.LiveValueOverrideHook = t => t.Equals(hklmCan, StringComparison.OrdinalIgnoreCase) ? "1" : null;
                var stateMgr = new GlobalAppliedStateManager(tempDir);
                var scanner = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgr);

                var hklmBlocked = scanner.Scan(AdaptiveScanEngineKind.CoreOptimization, new[]
                {
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.CoreOptimization,
                        CandidateId = "core.hklm.test",
                        DisplayName = "HKLM Preflight Permission Check",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache",
                        ProposedValue = "0",
                        RequiresAdmin = true
                    }
                });
                Assert.Equal(0, hklmBlocked.EligibleCount);
                Assert.Equal(1, hklmBlocked.RequiresAdminCount);
                Assert.Equal("ExecutionPreflight", hklmBlocked.Candidates[0].Gates.FirstBlockingGate);

                // Incomplete rollback detection
                adapter.Context.IsElevated = true;
                const string rbCan = @"REG:HKCU\CONTROL PANEL\DESKTOP\TESTVALUE";
                GlobalAppliedStateManager.LiveValueOverrideHook = t => t.Equals(rbCan, StringComparison.OrdinalIgnoreCase) ? "1" : null;
                stateMgr.RecordIncompleteRollback("REG:HKCU\\CONTROL PANEL\\DESKTOP\\TESTVALUE", "rb.test", "InputOptimizer", "1", "0", "TX_RB");

                var rbScan = scanner.Scan(AdaptiveScanEngineKind.InputOptimizer, new[]
                {
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.InputOptimizer,
                        CandidateId = "rb.test",
                        DisplayName = "Incomplete Rollback Target",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKCU\Control Panel\Desktop\TestValue",
                        ProposedValue = "0"
                    }
                });
                Assert.Equal(1, rbScan.IncompleteRollbackCount);
                Assert.Equal(GlobalAppliedStatus.INCOMPLETE_ROLLBACK, rbScan.Candidates[0].AppliedState);

                // Verify all 7 engine enum values scan cleanly
                foreach (AdaptiveScanEngineKind engineKind in Enum.GetValues(typeof(AdaptiveScanEngineKind)))
                {
                    var report = scanner.Scan(engineKind, Array.Empty<AdaptiveCandidateInput>());
                    Assert.Equal(engineKind, report.Engine);
                    Assert.True(report.IsReadOnlyScan);
                }
            }
            finally
            {
                GlobalAppliedStateManager.LiveValueOverrideHook = prevHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Synchronization_HardwareAndPowerTransition_ForcesFreshScanAndReevaluates()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_sync_hw_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            try
            {
                const string canHags = @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\GRAPHICSDRIVERS\HWSCHMODE";
                GlobalAppliedStateManager.LiveValueOverrideHook = t =>
                    t.Equals(canHags, StringComparison.OrdinalIgnoreCase) ? "1" : "Balanced";

                var laptopSnap = CreateAttributedSnapshot(isLaptop: true, batteryPresent: true, vramGb: 12, gpuDriver: "32.0.15.6094");
                var profileSource = new FakeProfileSource(new AdaptiveDeviceProfile
                {
                    Hardware = UniversalHardwareProfileBuilder.Build(laptopSnap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = laptopSnap
                });
                var adapter = new FakeDeviceAdapter();
                adapter.Context.IsOnAcPower = true;
                var stateMgr = new GlobalAppliedStateManager(tempDir);
                var scanner = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgr);

                var powerInput = new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.CoreOptimization,
                    CandidateId = "TUNE_POWER_PLAN_HIGH_PERFORMANCE",
                    DisplayName = "High Performance Power Plan",
                    ActionType = "SetPowerPlan",
                    RawTarget = "POWER:HIGH_PERFORMANCE",
                    CurrentValue = "Balanced",
                    ProposedValue = "Active",
                    RequiresAdmin = true
                };

                var acScan = scanner.RunFreshPreExecutionScan(AdaptiveScanEngineKind.CoreOptimization, new[] { powerInput });
                Assert.True(profileSource.RefreshCalls >= 1);
                Assert.True(acScan.Candidates[0].IsExecutable);
                Assert.Equal(AdaptiveValueStatus.Validated, acScan.Candidates[0].AdaptiveValue.ValidationStatus);

                // Transition to Battery on Laptop -> AC power plan override must be blocked by fresh scan without stale cache
                adapter.Context.IsOnAcPower = false;
                profileSource.Current = new AdaptiveDeviceProfile
                {
                    Hardware = UniversalHardwareProfileBuilder.Build(laptopSnap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Battery, "Test") },
                    SourceSnapshot = laptopSnap
                };

                var batteryScan = scanner.RunFreshPreExecutionScan(AdaptiveScanEngineKind.CoreOptimization, new[] { powerInput });
                Assert.True(profileSource.RefreshCalls >= 2);
                Assert.False(batteryScan.Candidates[0].IsExecutable);
                Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, batteryScan.Candidates[0].AdaptiveValue.ValidationStatus);

                // Transition hardware to VirtualMachine -> HAGS blocked on hypervisor
                adapter.Context.IsOnAcPower = true;
                var vmSnap = CreateAttributedSnapshot(manufacturer: "VMware, Inc.", model: "VMware Virtual Platform");
                profileSource.Current = new AdaptiveDeviceProfile
                {
                    Hardware = UniversalHardwareProfileBuilder.Build(vmSnap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = vmSnap
                };
                var vmHagsScan = scanner.RunFreshPreExecutionScan(AdaptiveScanEngineKind.GpuValues, new[]
                {
                    new AdaptiveCandidateInput
                    {
                        Engine = AdaptiveScanEngineKind.GpuValues,
                        CandidateId = "gpu.universal.hags",
                        DisplayName = "Hardware-Accelerated GPU Scheduling",
                        ActionType = "SetRegistryValue",
                        RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode",
                        CurrentValue = "1",
                        ProposedValue = "2",
                        RequiresAdmin = true
                    }
                });
                Assert.False(vmHagsScan.Candidates[0].IsExecutable);
                Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, vmHagsScan.Candidates[0].AdaptiveValue.ValidationStatus);

                // Ensure GPU engine cache invalidation clears cached hardware safely
                BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.Instance.InvalidateCache();
            }
            finally
            {
                GlobalAppliedStateManager.LiveValueOverrideHook = prevHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Synchronization_AdaptiveValueClampsAndDeviceOverrides_EnforceValidatedTargets()
        {
            var wsSnap = CreateAttributedSnapshot(
                isLaptop: false,
                batteryPresent: false,
                manufacturer: "Dell",
                model: "Precision 7960",
                edition: "ProfessionalWorkstation",
                cores: 24,
                ramGb: 128,
                cpuModel: "AMD Ryzen Threadripper PRO");
            var wsProfile = new AdaptiveDeviceProfile
            {
                Hardware = UniversalHardwareProfileBuilder.Build(wsSnap),
                Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                SourceSnapshot = wsSnap
            };
            var ctx = new DeviceOsContextSnapshot { IsElevated = true, IsOnAcPower = true, BuildNumber = 26100 };

            // Regressive queue underflow (<100) must fail closed before write
            var mouseUnderflow = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                wsProfile, ctx,
                new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.InputOptimizer,
                    CandidateId = "input.mouse_queue",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize",
                    ProposedValue = "20"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\MOUCLASS\PARAMETERS\MOUSEDATAQUEUESIZE");
            Assert.Equal(AdaptiveValueStatus.RejectedUnsupported, mouseUnderflow.ValidationStatus);
            Assert.False(mouseUnderflow.IsValidForExecution);

            // Safe baseline 100 validates cleanly
            var mouseSafe = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                wsProfile, ctx,
                new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.InputOptimizer,
                    CandidateId = "input.mouse_queue",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize",
                    ProposedValue = "100"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\SERVICES\MOUCLASS\PARAMETERS\MOUSEDATAQUEUESIZE");
            Assert.Equal(AdaptiveValueStatus.Validated, mouseSafe.ValidationStatus);
            Assert.Equal("100", mouseSafe.SelectedValue);

            var wsPriority = AdaptiveOptimizationScanner.SelectAdaptiveValue(
                wsProfile, ctx,
                new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.CoreOptimization,
                    CandidateId = "core.win32priority",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation",
                    ProposedValue = "38"
                },
                @"REG:HKLM\SYSTEM\CURRENTCONTROLSET\CONTROL\PRIORITYCONTROL\WIN32PRIORITYSEPARATION");
            Assert.Equal(AdaptiveValueStatus.Validated, wsPriority.ValidationStatus);
            Assert.Equal("24", wsPriority.SelectedValue);
        }

        [Fact]
        public void Synchronization_ExternalDriftAndRollback_ReopensReoptimizationEligibility()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_sync_drift_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            try
            {
                const string canTarget = @"REG:HKCU\CONTROL PANEL\DESKTOP\DRIFTTESTVALUE";
                string liveVal = "0";
                GlobalAppliedStateManager.LiveValueOverrideHook = t =>
                    t.Equals(canTarget, StringComparison.OrdinalIgnoreCase) ? liveVal : null;

                var snap = CreateAttributedSnapshot();
                var profileSource = new FakeProfileSource(new AdaptiveDeviceProfile
                {
                    Hardware = UniversalHardwareProfileBuilder.Build(snap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = snap
                });
                var adapter = new FakeDeviceAdapter();
                var stateMgr = new GlobalAppliedStateManager(tempDir);
                var scanner = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgr);

                var input = new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                    CandidateId = "tweak.sync.drift",
                    DisplayName = "Sync Drift Test",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKCU\Control Panel\Desktop\DriftTestValue",
                    CurrentValue = liveVal,
                    ProposedValue = "0"
                };

                stateMgr.RecordApplied(canTarget, input.CandidateId, "RegistryIntelligence", "RegistryIntelligence", "1", "0", verified: true, rollbackAvailable: true, transactionId: "TX1", operation: "SetRegistryValue");
                var appliedReport = scanner.Scan(AdaptiveScanEngineKind.RegistryIntelligence, new[] { input });
                Assert.False(appliedReport.Candidates[0].IsExecutable);
                Assert.Equal(1, appliedReport.AlreadyOptimizedCount);

                // Simulate external OS modification away from optimal "0" -> "1"
                liveVal = "1";
                var driftedInput = new AdaptiveCandidateInput
                {
                    Engine = AdaptiveScanEngineKind.RegistryIntelligence,
                    CandidateId = "tweak.sync.drift",
                    DisplayName = "Sync Drift Test",
                    ActionType = "SetRegistryValue",
                    RawTarget = @"HKCU\Control Panel\Desktop\DriftTestValue",
                    CurrentValue = liveVal,
                    ProposedValue = "0"
                };
                var driftedReport = scanner.Scan(AdaptiveScanEngineKind.RegistryIntelligence, new[] { driftedInput });
                Assert.Equal(GlobalAppliedStatus.EXTERNALLY_MODIFIED, driftedReport.Candidates[0].AppliedState);
                Assert.True(driftedReport.Candidates[0].IsExecutable);
                Assert.Equal(1, driftedReport.EligibleCount);

                // Simulate rollback to original "1"
                stateMgr.RecordRollback(canTarget, "1");
                var rbReport = scanner.Scan(AdaptiveScanEngineKind.RegistryIntelligence, new[] { driftedInput });
                Assert.Equal(GlobalAppliedStatus.NOT_APPLIED, rbReport.Candidates[0].AppliedState);
                Assert.True(rbReport.Candidates[0].IsExecutable);
            }
            finally
            {
                GlobalAppliedStateManager.LiveValueOverrideHook = prevHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Synchronization_PostExecutionRescan_ReportsExecutedTargetsAndAlreadyOptimal()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_sync_post_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevHook = GlobalAppliedStateManager.LiveValueOverrideHook;
            try
            {
                const string canTarget = @"REG:HKCU\CONTROL PANEL\DESKTOP\POSTRESCANTEST";
                GlobalAppliedStateManager.LiveValueOverrideHook = t =>
                    t.Equals(canTarget, StringComparison.OrdinalIgnoreCase) ? "1" : null;

                var snap = CreateAttributedSnapshot();
                var profileSource = new FakeProfileSource(new AdaptiveDeviceProfile
                {
                    Hardware = UniversalHardwareProfileBuilder.Build(snap),
                    Runtime = new RuntimeConditionsProfile { PowerSource = ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "Test") },
                    SourceSnapshot = snap
                });
                var adapter = new FakeDeviceAdapter();
                var stateMgr = new GlobalAppliedStateManager(tempDir);
                var scanner = new AdaptiveOptimizationScanner(profileSource, adapter, stateMgr);

                var postReport = scanner.RunPostExecutionRescan(
                    AdaptiveScanEngineKind.ApexOptimization,
                    new[]
                    {
                        new AdaptiveCandidateInput
                        {
                            Engine = AdaptiveScanEngineKind.ApexOptimization,
                            CandidateId = "apex.post_rescan.test",
                            DisplayName = "Post Rescan Verification",
                            ActionType = "SetRegistryValue",
                            RawTarget = @"HKCU\Control Panel\Desktop\PostRescanTest",
                            CurrentValue = "1",
                            ProposedValue = "1",
                            HardwareOsCompatible = true,
                            Applicable = true
                        }
                    });

                Assert.True(postReport.IsReadOnlyScan);
                Assert.True(postReport.IsPostExecutionRescan);
                Assert.Equal(1, postReport.TotalCatalogCount);
                Assert.Equal(1, postReport.AlreadyOptimizedCount);
                Assert.Equal(0, postReport.EligibleCount);
            }
            finally
            {
                GlobalAppliedStateManager.LiveValueOverrideHook = prevHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
