#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using IpcRunningState = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;
using IpcStartupType = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;
using InterfaceStartupType = BiosOptimizer.Core.Interfaces.ServiceStartupType;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Core Optimization protected-application regression tests. Isolated fixtures and mocks only:
    /// no live service is queried, configured or stopped.
    /// </summary>
    [Collection("SequentialServiceTests")]
    public sealed class ProtectedAppsCoreOptimizationTests
    {
        private static readonly ProtectedApplicationPolicy Policy = ProtectedApplicationPolicy.Instance;

        private static DiscoveredServiceInfo Svc(
            string name, string binary = @"C:\Windows\System32\svchost.exe", string publisher = "",
            string? display = null, List<string>? dependsOn = null,
            IpcRunningState running = IpcRunningState.Running, IpcStartupType startup = IpcStartupType.Automatic) => new()
        {
            ServiceName = name,
            DisplayName = display ?? name,
            Description = $"{name} description",
            BinaryPath = binary,
            Publisher = publisher,
            ServiceAccount = "LocalSystem",
            ServiceGroup = "netsvcs",
            ServiceType = 0x20,
            ControlsAccepted = 0x1,
            RawStartType = startup == IpcStartupType.Disabled ? 4u : 2u,
            StartupType = startup,
            RunningState = running,
            DependsOnServices = dependsOn ?? new List<string>(),
            DependentServices = new List<string>(),
            RunningDependentServices = new List<string>()
        };

        private static ServiceEnvironmentContext CleanEnv() => new()
        {
            WindowsBuildNumber = 26300,
            HasAudioDevice = true,
            HasCameraHardware = true
        };

        private static List<ServiceIntelligenceItem> Scan(
            IReadOnlyList<DiscoveredServiceInfo> services,
            IReadOnlyList<ProcessIdentityDto>? processes = null,
            Func<ProcessIdentityDto, IReadOnlyList<string>>? modules = null,
            ServiceDependencyEngine? engine = null,
            Action<ServiceDependencyEngine>? configure = null)
        {
            engine ??= new ServiceDependencyEngine();
            engine.EnvironmentOverrideForTests = () => CleanEnv();
            engine.DiscoveryOverrideForTests = () => services;
            engine.LoadedModulesProviderForTests = modules ?? (_ => Array.Empty<string>());
            configure?.Invoke(engine);
            return engine.ScanServicesWithTelemetry(out _, out _, processes ?? Array.Empty<ProcessIdentityDto>());
        }

        // ── UltraViewer ───────────────────────────────────────────────────────

        [Theory]
        [InlineData("UltraViewService", "", "", "")]
        [InlineData("UltraViewer_Service", "", "", "")]
        [InlineData("RandomServiceName", "UltraViewer Service", "", "")]
        [InlineData("RandomServiceName", "", @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe", "")]
        [InlineData("RandomServiceName", "", "", "DucFabulous Co., Ltd")]
        public void UltraViewer_IsProtectedByNameDisplayPathAndSigner(string name, string display, string path, string publisher)
        {
            var m = Policy.EvaluateService(name, display, path, publisher);
            Assert.True(m.IsProtected);
            Assert.Equal(ProtectedAppCategory.RemoteAccess, m.Category);
            Assert.True(ProtectedApplicationPolicy.IsNeverGovernableCategory(m.Category));
        }

        [Fact]
        public void UltraViewer_CannotBeSelectedForCoreOptimization_EvenWhenAutomaticAndIdle()
        {
            var items = Scan(new[]
            {
                Svc("UltraViewService", @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe", "DucFabulous Co., Ltd", "UltraViewer Service"),
                Svc("DiagTrack")
            });

            var uv = items.Single(i => i.ServiceName == "UltraViewService");
            Assert.True(uv.IsProtected);
            Assert.Equal(ServiceClassificationStates.BLOCKED, uv.ClassificationState);
            Assert.False(uv.IsReducible);

            var cands = new ServiceDependencyEngine().GenerateCandidates(items);
            Assert.DoesNotContain(cands, c => c.TargetIdentifier == "UltraViewService");
            Assert.Contains(cands, c => c.TargetIdentifier == "DiagTrack"); // normal verified-safe service stays eligible
        }

        [Fact]
        public void UltraViewer_KernelDeniesStopEvenWithClosedAppGovernance_AndWithoutName()
        {
            var kernel = new SafetyKernel(new ProtectedProcessPolicy());
            Assert.Equal(SafetyVerdict.Deny, kernel.EvaluateServiceStop(
                "UltraViewService", 0x10u, 0x1u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out string rule, out _));
            Assert.Equal("S07_PROTECTED_SERVICE", rule);

            // Renamed service identified only by its binary path / signer
            Assert.Equal(SafetyVerdict.Deny, kernel.EvaluateServiceStop(
                "RenamedRemoteSvc", 0x10u, 0x1u, 2u, false, false, false, allowClosedAppServiceGovernance: true, out _, out _,
                displayName: "Remote Helper", binaryPath: @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe"));
        }

        [Fact]
        public void UltraViewer_IdleServiceIsNoLongerAnUnwantedAutoStartCandidate()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var snapshot = new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                Array.Empty<DiscoveredProcessInfo>(), new Dictionary<int, DiscoveredProcessInfo>(),
                Array.Empty<DiscoveredServiceInfo>(), Array.Empty<StartupSourceCandidate>(), DateTime.UtcNow);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true, AutoCleanupEnabled = true, ModifyPermanentStartupConfig = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            var res = classifier.ClassifyService(
                Svc("UltraViewService", @"C:\Program Files (x86)\UltraViewer\UltraViewService.exe", "DucFabulous", "UltraViewer Auto-Start Service", running: IpcRunningState.Stopped),
                snapshot, cfg);
            Assert.False(res.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Protected, res.LifecycleClass);
            Assert.False(res.SafeToModifyStartup);
        }

        // ── Direct executor / bypass attempts ─────────────────────────────────

        [Fact]
        public void DirectExecutorCall_CannotConfigureProtectedService_EvenWhenPlannerMarkedItEligible()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"eo_prot_exec_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            V4RollbackEngine.InvalidateCache();
            var rollback = new V4RollbackEngine(dir);
            int setterCalls = 0;
            try
            {
                var executor = new MaximumPerformanceExecutor(rollbackEngine: rollback)
                {
                    ServiceStartupSetterForTests = (n, t) => { setterCalls++; return (true, 0); },
                    ServiceStopperForTests = n => { setterCalls++; return true; }
                };
                MaximumPerformanceExecutor.ServiceIdentityHookForTests = n => ("UltraViewer Service", @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe");

                // A hand-built candidate that a buggy planner marked fully eligible
                var candidate = new OptimizationCandidateDto
                {
                    CandidateId = "SVC_RenamedRemoteSvc",
                    TargetType = "Service",
                    TargetIdentifier = "RenamedRemoteSvc",     // unknown name: only identity (path) reveals UltraViewer
                    TargetState = "Disabled",
                    InitialState = "Automatic",
                    CurrentRunningState = "Running",
                    SafeToStopRuntime = true,
                    IsSelected = true
                };

                var modify = typeof(MaximumPerformanceExecutor).GetMethod("ModifyServiceTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
                bool ok = (bool)modify.Invoke(executor, new object[] { candidate, "BATCH1" })!;

                Assert.False(ok);
                Assert.Equal(0, setterCalls);
                Assert.Empty(rollback.GetTransactions("BATCH1"));
                var codeField = typeof(MaximumPerformanceExecutor).GetField("_lastServiceErrorCode", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.Equal("ERROR_PROTECTED_POLICY", codeField.GetValue(executor));
            }
            finally
            {
                MaximumPerformanceExecutor.ServiceIdentityHookForTests = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public void PlannerManualStartupOverride_NoLongerLetsAProtectedServiceThrough()
        {
            // The planner's S02-style "Manual startup only" exemption must not apply to protection verdicts (S07).
            var kernel = new SafetyKernel(new ProtectedProcessPolicy());
            var verdict = kernel.EvaluateServiceStop("UltraViewService", 0x10u, 0x0u, 2u, false, false, false,
                out string rule, out _);
            Assert.Equal(SafetyVerdict.Deny, verdict);
            Assert.DoesNotContain(rule, new[] { "S02", "S03", "S04" });
        }

        // ── Rollback / restore of earlier changes ─────────────────────────────

        [Fact]
        public void PreviouslyDisabledUltraViewer_IsRestoredFromOriginalTransaction_WithoutForceStart()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"eo_prot_restore_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            V4RollbackEngine.InvalidateCache();
            var rollback = new V4RollbackEngine(dir);

            var readback = new Dictionary<string, (bool Exists, int Start, bool Delayed)>(StringComparer.OrdinalIgnoreCase)
            {
                ["UltraViewService"] = (true, 4, false),
                ["DiagTrack"] = (true, 4, false)
            };
            var mgr = new RestoreFakeServiceManager(readback);
            V4RollbackEngine.ServiceManagerOverrideForTests = mgr;
            V4RollbackEngine.ServiceReadbackOverrideForTests = n => readback.TryGetValue(n, out var s) ? (s.Exists, s.Start, s.Delayed) : (false, -1, false);
            try
            {
                // Original baseline (Automatic, previously Stopped) then a later change by another workflow
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD", TargetType = "Service", TargetIdentifier = "UltraViewService",
                    PreviousState = "Automatic", NewState = "Disabled", PreviousRunningState = "Stopped", Applied = true,
                    Timestamp = DateTime.UtcNow.AddDays(-2)
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD2", TargetType = "Service", TargetIdentifier = "UltraViewService",
                    PreviousState = "Disabled", NewState = "Disabled", PreviousRunningState = "Stopped", Applied = true,
                    Timestamp = DateTime.UtcNow.AddDays(-1)
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD", TargetType = "Service", TargetIdentifier = "DiagTrack",
                    PreviousState = "Automatic", NewState = "Disabled", PreviousRunningState = "Running", Applied = true
                });

                var kernel = new SafetyKernel(new ProtectedProcessPolicy());
                var restored = rollback.RestoreProtectedServiceConfigurations(n => kernel.IsProtectedService(n));

                Assert.Equal(new[] { "UltraViewService" }, restored);
                Assert.Contains("UltraViewService:Automatic", mgr.StartupCalls);   // original baseline, not the later Disabled->Disabled
                Assert.DoesNotContain(mgr.StartupCalls, c => c.StartsWith("DiagTrack"));  // unprotected services untouched
                Assert.Empty(mgr.StartCalls);                                       // previously Stopped -> never force-started
            }
            finally
            {
                V4RollbackEngine.ServiceManagerOverrideForTests = null;
                V4RollbackEngine.ServiceReadbackOverrideForTests = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ── OEM / laptop utilities ────────────────────────────────────────────

        [Theory]
        [InlineData("LenovoVantageService", "Lenovo Vantage Service", "")]
        [InlineData("ArmouryCrateControlInterface", "ArmouryCrate Control Interface", "")]
        [InlineData("AsusCertService", "ASUS Certificate Service", "")]
        [InlineData("OmenHsaService", "OMEN HSA Service", "")]
        [InlineData("HPSystemEventUtilityHost", "HP System Event Utility", "")]
        [InlineData("DellPowerManagerService", "Dell Power Manager Service", "")]
        [InlineData("SupportAssistAgent", "Dell SupportAssist", "")]
        [InlineData("AcerQuickAccess", "Acer Quick Access", "")]
        [InlineData("PredatorService", "PredatorSense Service", "")]
        [InlineData("MSI_Central_Service", "MSI Center Service", "")]
        [InlineData("MSI Foundation Service", "MSI Foundation Service", "")]
        public void OemSoftwareServices_RemainProtected_AsLaptopOem(string name, string display, string path)
        {
            var m = Policy.EvaluateService(name, display, path);
            Assert.True(m.IsProtected);
            Assert.Equal(ProtectedAppCategory.LaptopOem, m.Category);
        }

        [Fact]
        public void WindowsInstaller_IsNotCaughtByMsiVendorProtection()
        {
            ProtectedApplicationPolicy.OemManufacturerOverrideForTests = "Micro-Star International Co., Ltd.";
            try
            {
                Assert.False(Policy.EvaluateService("msiserver", "Windows Installer", @"C:\Windows\System32\msiexec.exe /V", "Microsoft Windows").IsProtected);
                Assert.True(Policy.EvaluateService("SomeHelper", "Helper", @"C:\Program Files\MSI\Helper\helper.exe", "Micro-Star International Co., Ltd.").IsProtected);
            }
            finally { ProtectedApplicationPolicy.OemManufacturerOverrideForTests = null; }
        }

        [Fact]
        public void DetectedManufacturer_ProtectsItsUnlistedSoftware_ButNotMicrosoftComponents()
        {
            ProtectedApplicationPolicy.OemManufacturerOverrideForTests = "Framework Computer Inc.";
            try
            {
                var m = Policy.EvaluateService("FrameworkLedService", "Framework LED Matrix", @"C:\Program Files\Framework\led.exe", "Framework Computer Inc.");
                Assert.True(m.IsProtected);
                Assert.Equal(ProtectedAppCategory.LaptopOem, m.Category);
                Assert.False(Policy.EvaluateService("W32Time", "Windows Time", @"C:\Windows\System32\svchost.exe -k LocalService", "Microsoft Corporation").IsProtected);
            }
            finally { ProtectedApplicationPolicy.OemManufacturerOverrideForTests = null; }
        }

        // ── Gaming / editing / rendering / streaming hosts and their plugins ──

        [Theory]
        [InlineData("Steam Client Service", ProtectedAppCategory.Gaming)]
        [InlineData("MaxonAppService", ProtectedAppCategory.CreativeEditing)]
        [InlineData("Red Giant Service", ProtectedAppCategory.CreativeEditing)]
        [InlineData("AdobeGenuineMonitorService", ProtectedAppCategory.CreativeEditing)]
        [InlineData("FNPLicensingService64", ProtectedAppCategory.CreativeEditing)]
        [InlineData("BorisFXLicensing", ProtectedAppCategory.CreativeEditing)]
        [InlineData("ElgatoCaptureDeviceService", ProtectedAppCategory.StreamingBroadcast)]
        public void CreativeGamingAndStreamingServices_AreProtected(string name, ProtectedAppCategory expected)
        {
            var m = Policy.EvaluateService(name);
            Assert.True(m.IsProtected);
            Assert.Equal(expected, m.Category);
        }

        [Fact]
        public void HostApp_ProtectsPluginLicensingAndHelperServices_ByInstallDirAndLoadedModules()
        {
            var afterFx = new ProcessIdentityDto
            {
                ProcessId = 5100, ProcessName = "AfterFX",
                ExecutablePath = @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe",
                ParentProcessId = 4000, StartTime = DateTime.UtcNow.AddMinutes(-30)
            };
            var items = Scan(new[]
            {
                // unnamed third-party plugin helper living beside a module loaded into the host (no vendor profile)
                Svc("DiagTrack", @"C:\Program Files\AcmeFx\Plugins\acmefx_helper.exe", "Acme FX Ltd"),
                Svc("dmwappushservice", @"C:\Program Files\OtherVendor\other.exe", "Other Vendor")   // unrelated: stays eligible
            },
            processes: new[] { afterFx },
            modules: p => new[] { @"C:\Program Files\AcmeFx\Plugins\acmefx.aex", @"C:\Windows\System32\kernel32.dll" });

            var blocked = items.Single(i => i.ServiceName == "DiagTrack");
            Assert.True(blocked.IsProtected);
            Assert.Equal(ServiceClassificationStates.BLOCKED, blocked.ClassificationState);
            Assert.Contains("loaded by running protected application", blocked.Reason);

            var free = items.Single(i => i.ServiceName == "dmwappushservice");
            Assert.False(free.IsProtected);
            Assert.True(free.IsReducible);
        }

        [Fact]
        public void HostApp_ProtectsServicesInItsInstallDirectory()
        {
            var resolve = new ProcessIdentityDto
            {
                ProcessId = 6100, ProcessName = "Resolve",
                ExecutablePath = @"C:\Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe",
                ParentProcessId = 4000, StartTime = DateTime.UtcNow.AddMinutes(-5)
            };
            var items = Scan(new[] { Svc("DiagTrack", @"C:\Program Files\Blackmagic Design\DaVinci Resolve\panel\daemon.exe", "") },
                processes: new[] { resolve });
            Assert.True(items.Single().IsProtected);
        }

        [Fact]
        public void BackgroundHostWithoutWindow_StillProtectsItsServices()
        {
            // No window/foreground information is consulted: a minimized/tray/background host is simply a running process.
            var obs = new ProcessIdentityDto
            {
                ProcessId = 7100, ProcessName = "obs64",
                ExecutablePath = @"C:\Program Files\obs-studio\bin\64bit\obs64.exe",
                ParentProcessId = 4000, StartTime = DateTime.UtcNow.AddHours(-3), HasVisibleWindow = false, IsForeground = false
            };
            var items = Scan(new[] { Svc("DiagTrack", @"C:\Program Files\obs-studio\bin\helper.exe", "") }, processes: new[] { obs });
            Assert.True(items.Single().IsProtected);
        }

        // ── Dependencies: service graph and shared hosts ──────────────────────

        [Fact]
        public void ServicesRequiredByProtectedServices_AreProtected_Transitively()
        {
            var items = Scan(new[]
            {
                Svc("LenovoVantageService", @"C:\Program Files\Lenovo\Vantage\svc.exe", "Lenovo", dependsOn: new List<string> { "DiagTrack" }),
                Svc("DiagTrack", @"C:\Windows\System32\svchost.exe -k utcsvc", "Microsoft Corporation"),
                Svc("dmwappushservice")
            });

            var dep = items.Single(i => i.ServiceName == "DiagTrack");
            Assert.True(dep.IsProtected);
            Assert.Contains("Required dependency of protected service", dep.Reason);
            Assert.False(items.Single(i => i.ServiceName == "dmwappushservice").IsProtected);
        }

        [Fact]
        public void ServicesSharingAHostExecutableWithAProtectedService_AreProtected_ButSvchostSharingIsIgnored()
        {
            var items = Scan(new[]
            {
                Svc("Razer Synapse Service", @"C:\Tools\SharedHost\host.exe", ""),
                Svc("DiagTrack", @"C:\Tools\SharedHost\host.exe", ""),
                Svc("dmwappushservice", @"C:\Windows\System32\svchost.exe -k netsvcs", "Microsoft Corporation")
            });
            Assert.True(items.Single(i => i.ServiceName == "DiagTrack").IsProtected);
            Assert.False(items.Single(i => i.ServiceName == "dmwappushservice").IsProtected);
        }

        // ── Peripherals ───────────────────────────────────────────────────────

        [Theory]
        [InlineData("LGHUBConfigService", "Logitech G HUB")]
        [InlineData("Razer Synapse Service", "Razer Synapse Service")]
        [InlineData("CorsairService", "Corsair Service")]
        [InlineData("SteelSeriesGG", "SteelSeries GG")]
        [InlineData("WTabletServicePro", "Wacom Professional Service")]
        [InlineData("JabraDirectService", "Jabra Direct")]
        [InlineData("FocusriteControlServer", "Focusrite Control Server")]
        public void PeripheralSoftwareServices_AreProtected(string name, string display)
        {
            var m = Policy.EvaluateService(name, display);
            Assert.True(m.IsProtected);
            Assert.Equal(ProtectedAppCategory.PeripheralHardware, m.Category);
        }

        [Fact]
        public void ConnectedPeripheralVendors_ProtectUnlistedVendorSoftware_OnlyWhileDeviceIsPresent()
        {
            try
            {
                ProtectedApplicationPolicy.ConnectedPeripheralVendorIdsOverrideForTests = () => new[] { "0499" }; // Yamaha USB audio
                var withDevice = Policy.EvaluateService("YamahaSteinbergUsbSvc", "Yamaha Steinberg USB Driver Service",
                    @"C:\Program Files\Yamaha\Steinberg\svc.exe", "Yamaha Corporation");
                Assert.True(withDevice.IsProtected);
                Assert.Equal(ProtectedAppCategory.PeripheralHardware, withDevice.Category);

                ProtectedApplicationPolicy.ConnectedPeripheralVendorIdsOverrideForTests = () => Array.Empty<string>();
                var withoutDevice = Policy.EvaluateService("YamahaSteinbergUsbSvc", "Yamaha Steinberg USB Driver Service",
                    @"C:\Program Files\Yamaha\Steinberg\svc.exe", "Yamaha Corporation");
                Assert.False(withoutDevice.IsProtected);
            }
            finally { ProtectedApplicationPolicy.ConnectedPeripheralVendorIdsOverrideForTests = null; }
        }

        // ── Fail-closed ───────────────────────────────────────────────────────

        [Fact]
        public void UnknownOrAmbiguousServices_FailClosed_NeverSafeToDisable()
        {
            var items = Scan(new[]
            {
                Svc("MysteryVendorSvc", @"C:\Program Files\Mystery\m.exe", ""),
                Svc("NoPathNoPublisherSvc", "", ""),
                Svc("AnotherUnknown", @"C:\Windows\System32\svchost.exe -k netsvcs", "")
            });

            Assert.All(items, i =>
            {
                Assert.NotEqual(ServiceClassificationStates.SAFE_TO_DISABLE, i.ClassificationState);
                Assert.NotEqual(ServiceClassificationStates.SAFE_TO_STOP_AND_DISABLE, i.ClassificationState);
                Assert.False(i.IsReducible);
            });
            Assert.Empty(new ServiceDependencyEngine().GenerateCandidates(items));
        }

        [Fact]
        public void SafetyKernel_BlankServiceName_FailsClosed_AndExistingCoreProtectionsRemain()
        {
            var kernel = new SafetyKernel(new ProtectedProcessPolicy());
            Assert.Equal(SafetyVerdict.Deny, kernel.EvaluateServiceStop("", 0x10u, 0x1u, 2u, false, false, false, out _, out _));
            Assert.Equal(SafetyVerdict.Deny, kernel.EvaluateServiceStop("WinDefend", 0x10u, 0x1u, 2u, false, false, false, out _, out _));
            Assert.Equal(SafetyVerdict.Deny, kernel.EvaluateServiceStop("DiagTrackKernelDriver", 0x1u, 0x1u, 2u, false, false, false, out string r, out _));
            Assert.True(kernel.IsProtectedService(""));
        }

        private sealed class RestoreFakeServiceManager : IServiceManager
        {
            private readonly Dictionary<string, (bool Exists, int Start, bool Delayed)> _readback;
            public List<string> StartupCalls { get; } = new();
            public List<string> StartCalls { get; } = new();

            public RestoreFakeServiceManager(Dictionary<string, (bool Exists, int Start, bool Delayed)> readback) => _readback = readback;

            public List<ServiceState> GetAllServices() => new();
            public ServiceState? GetService(string serviceName) => null;
            public InterfaceStartupType GetStartupType(string serviceName) => InterfaceStartupType.Unknown;
            public BiosOptimizer.Core.Interfaces.ServiceRunningState GetRunningState(string serviceName) =>
                BiosOptimizer.Core.Interfaces.ServiceRunningState.Unknown;

            public bool SetStartupType(string serviceName, InterfaceStartupType startupType)
            {
                StartupCalls.Add($"{serviceName}:{startupType}");
                _readback[serviceName] = (true, startupType switch
                {
                    InterfaceStartupType.Disabled => 4,
                    InterfaceStartupType.Manual => 3,
                    _ => 2
                }, startupType == InterfaceStartupType.AutomaticDelayedStart);
                return true;
            }

            public bool Start(string serviceName) { StartCalls.Add(serviceName); return true; }
            public bool Stop(string serviceName) => true;
            public bool Restart(string serviceName) => true;
        }
    }
}
