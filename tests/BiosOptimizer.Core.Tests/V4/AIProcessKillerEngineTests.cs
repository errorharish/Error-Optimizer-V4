#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AIProcessKiller;
using BiosOptimizer.Core.V4.Persistent;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class AIProcessKillerEngineTests : IDisposable
    {
        private readonly string _tempDir;

        public AIProcessKillerEngineTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_aipk_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private sealed class FakeProcessControl : IProcessSystemControl
        {
            private readonly Dictionary<int, (bool Alive, DateTime StartUtc)> _procs = new();
            private readonly Dictionary<string, bool> _services = new(StringComparer.OrdinalIgnoreCase);

            public List<int> TerminatedPids { get; } = new();
            public List<string> StoppedServices { get; } = new();
            public bool SimulateKillDoesNotExit { get; set; }
            public Action<int>? OnTerminateCallback { get; set; }
            public Dictionary<int, string> ProcessNames { get; } = new();
            public List<LaunchSourceSuppressionRecord> SuppressedLaunchSources { get; } = new();
            public List<LaunchSourceSuppressionRecord> RestoredLaunchSources { get; } = new();
            public List<string> StartedServices { get; } = new();
            public string? SimulatedRunEntryPath { get; set; }

            public void AddProcess(int pid, DateTime startUtc, string? procName = null)
            {
                _procs[pid] = (true, startUtc);
                if (!string.IsNullOrWhiteSpace(procName)) ProcessNames[pid] = procName;
            }
            public void AddService(string name, bool running) => _services[name] = running;

            public bool IsProcessAlive(int pid, out DateTime actualStartUtc)
            {
                if (_procs.TryGetValue(pid, out var st) && st.Alive)
                {
                    actualStartUtc = st.StartUtc;
                    return true;
                }
                actualStartUtc = DateTime.MinValue;
                return false;
            }

            public bool TerminateProcess(int pid, out string nativeStatus)
            {
                TerminatedPids.Add(pid);
                if (!SimulateKillDoesNotExit && _procs.TryGetValue(pid, out var st))
                {
                    _procs[pid] = (false, st.StartUtc);
                }
                OnTerminateCallback?.Invoke(pid);
                nativeStatus = "OK";
                return true;
            }

            public bool IsServiceRunning(string serviceName)
                => _services.TryGetValue(serviceName, out bool running) && running;

            public bool StopService(string serviceName, out string nativeStatus)
            {
                StoppedServices.Add(serviceName);
                _services[serviceName] = false;
                nativeStatus = "OK";
                return true;
            }

            public string? GetProcessName(int pid) =>
                ProcessNames.TryGetValue(pid, out var name) ? name : null;

            public bool StartService(string serviceName, out string nativeStatus)
            {
                StartedServices.Add(serviceName);
                _services[serviceName] = true;
                nativeStatus = "STARTED_VERIFIED";
                return true;
            }

            public IReadOnlyList<LaunchSourceSuppressionRecord> SuppressThirdPartyLaunchSources(string executablePath, out string detail)
            {
                detail = string.Empty;
                if (!string.IsNullOrWhiteSpace(SimulatedRunEntryPath) &&
                    SimulatedRunEntryPath.Equals(executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    var rec = new LaunchSourceSuppressionRecord(
                        "StartupApprovedRun",
                        @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
                        "RespawnHelper",
                        string.Empty,
                        executablePath);
                    SuppressedLaunchSources.Add(rec);
                    return new[] { rec };
                }
                return Array.Empty<LaunchSourceSuppressionRecord>();
            }

            public bool RestoreLaunchSource(LaunchSourceSuppressionRecord record, out string nativeStatus)
            {
                RestoredLaunchSources.Add(record);
                nativeStatus = "RESTORED_VERIFIED";
                return true;
            }
        }

        private AIProcessConfigManager CreateConfig(bool enabled = true, int intervalMinutes = 1, bool startOnLogin = true)
        {
            var cfg = new AIProcessConfigManager(Path.Combine(_tempDir, $"cfg_{Guid.NewGuid():N}.json"), syncUnifiedSettings: false);
            cfg.SetEnabled(enabled);
            cfg.SetScanIntervalMinutes(intervalMinutes);
            cfg.SetStartMonitoringOnLogin(startOnLogin);
            return cfg;
        }

        private AIProcessOptimizationLogger CreateLogger()
            => new(Path.Combine(_tempDir, $"log_{Guid.NewGuid():N}.jsonl"));

        private static DiscoveredProcessInfo MakeProc(
            int pid,
            string name,
            string exePath,
            string publisher = "ThirdParty Software LLC",
            string productName = "ThirdParty Tool",
            string installDir = @"C:\Program Files\ThirdPartyApp",
            int parentPid = 4,
            string parentName = "explorer",
            bool hasVisibleWindow = false,
            bool isSigned = true,
            DateTime? startUtc = null,
            string commandLine = "",
            string? hostedService = null,
            uint hostedSvcType = 0)
        {
            return new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(
                    pid,
                    startUtc ?? new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc),
                    name,
                    exePath,
                    1,
                    parentPid,
                    parentName),
                Publisher = publisher,
                ProductName = productName,
                FileDescription = productName,
                InstallDirectory = installDir,
                CommandLine = commandLine,
                WorkingSetMb = 28.5,
                IsSignedOrHasPublisher = !string.IsNullOrWhiteSpace(publisher),
                IsSignatureValid = isSigned,
                SignerSubject = publisher,
                HasVisibleWindow = hasVisibleWindow,
                HostedServiceName = hostedService,
                HostedServiceType = hostedSvcType
            };
        }

        private static SystemDiscoverySnapshot BuildSnapshot(
            IEnumerable<DiscoveredProcessInfo> procs,
            IEnumerable<DiscoveredServiceInfo>? services = null)
        {
            var list = procs.ToList();
            var byPid = list.ToDictionary(p => p.Identity.ProcessId);
            return new SystemDiscoverySnapshot(
                list,
                byPid,
                services?.ToList() ?? new List<DiscoveredServiceInfo>(),
                DateTime.UtcNow);
        }

        [Fact]
        public void ConfigManager_DefaultsToOneMinute_ClampsRange_AndPersists()
        {
            string path = Path.Combine(_tempDir, "persist_cfg.json");
            var cfg = new AIProcessConfigManager(path, syncUnifiedSettings: false);
            Assert.Equal(1, cfg.GetSnapshot().ScanIntervalMinutes);
            Assert.True(cfg.GetSnapshot().Enabled);
            Assert.True(cfg.GetSnapshot().StartMonitoringOnLogin);

            cfg.SetScanIntervalMinutes(0);
            Assert.Equal(1, cfg.GetSnapshot().ScanIntervalMinutes);

            cfg.SetScanIntervalMinutes(9999);
            Assert.Equal(1, cfg.GetSnapshot().ScanIntervalMinutes);

            cfg.SetScanIntervalMinutes(5);
            cfg.SetStartMonitoringOnLogin(false);
            cfg.SetEnabled(false);

            var reloaded = new AIProcessConfigManager(path, syncUnifiedSettings: false);
            var snap = reloaded.GetSnapshot();
            Assert.Equal(1, snap.ScanIntervalMinutes);
            Assert.False(snap.StartMonitoringOnLogin);
            Assert.False(snap.Enabled);
        }

        [Fact]
        public async Task Scheduler_EnforcesFixedInterval_PreventsDuplicateSchedulers_AndStopsCleanly()
        {
            string path = Path.Combine(_tempDir, "sched_cfg.json");
            var cfg = new AIProcessConfigManager(path, syncUnifiedSettings: false);
            cfg.SetEnabled(true);
            var logger = CreateLogger();
            var scanner = new ThirdPartyProcessServiceScanner(new UniversalProtectedComponentDetector(), () => BuildSnapshot(Array.Empty<DiscoveredProcessInfo>()));
            using var engine = new AIProcessKillerEngine(
                configManager: cfg,
                logger: logger,
                scanner: scanner,
                requireEngineEnableForCleanup: false,
                fixedInterval: TimeSpan.FromMilliseconds(120));

            engine.StartMonitoring();
            engine.StartMonitoring();
            Assert.True(engine.GetStatusSnapshot().IsMonitoring);
            Assert.Equal(1, engine.GetStatusSnapshot().ScanIntervalMinutes);

            for (int i = 0; i < 40 && !engine.GetStatusSnapshot().LastScanUtc.HasValue; i++)
            {
                await Task.Delay(50);
            }
            engine.StopMonitoring();
            Assert.False(engine.GetStatusSnapshot().IsMonitoring);
            Assert.True(engine.GetStatusSnapshot().LastScanUtc.HasValue);

            engine.StartMonitoring();
            Assert.True(engine.GetStatusSnapshot().IsMonitoring);
            engine.StopMonitoring();
        }

        [Fact]
        public async Task StartupManager_ObeysLicenseMasterAndStartupPolicy_AndDeduplicatesPerBoot()
        {
            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var logger = CreateLogger();
            var startup = new AIProcessStartupManager(cfg, logger);
            var settings = UnifiedAppSettings.CreateDefaults();

            Assert.False(startup.ShouldStartMonitoringOnBoot(settings, isLicenseActive: false));
            Assert.False(startup.ShouldStartMonitoringOnBoot(settings, isLicenseActive: true));

            settings.StartWithWindows = true;
            Assert.False(startup.ShouldStartMonitoringOnBoot(settings, isLicenseActive: true));

            settings.StartMinimized = true;
            Assert.True(startup.ShouldStartMonitoringOnBoot(settings, isLicenseActive: true));

            settings.AiOptimizationEnabled = false;
            Assert.False(startup.ShouldStartMonitoringOnBoot(settings, isLicenseActive: true));

            settings.AiOptimizationEnabled = true;
            int scanCalls = 0;
            Task<AIProcessCycleResult> Trigger(string _, CancellationToken __)
            {
                Interlocked.Increment(ref scanCalls);
                return Task.FromResult(new AIProcessCycleResult { Success = true });
            }

            bool first = await startup.EnsureStartupMonitoringAsync(Trigger, settings, true, "Boot1");
            bool second = await startup.EnsureStartupMonitoringAsync(Trigger, settings, true, "Boot2");
            Assert.True(first);
            Assert.True(second);
            Assert.Equal(1, scanCalls);
        }

        [Theory]
        [InlineData("NVIDIA", "NvTelemetryContainer", "NVIDIA Corporation")]
        [InlineData("AMD", "RadeonSoftware", "Advanced Micro Devices, Inc.")]
        [InlineData("Intel", "igfxCUIService", "Intel Corporation")]
        public void ProtectedDetector_DynamicallyProtectsDetectedGpuVendorComponents(
            string detectedGpuVendor, string procName, string publisher)
        {
            var hw = new DeviceHardwareFacts
            {
                SystemManufacturer = "CustomBuild",
                GpuVendors = new List<string> { detectedGpuVendor },
                GpuNames = new List<string> { $"{detectedGpuVendor} Graphics" }
            };
            var detector = new UniversalProtectedComponentDetector(() => hw);

            var decision = detector.Evaluate(new DiscoveredComponentRecord
            {
                ComponentKey = $"proc:{procName}",
                Kind = ComponentKind.Process,
                ProcessId = 4500,
                Name = procName,
                Publisher = publisher,
                IsSignatureValid = true,
                ExecutablePath = $@"C:\Program Files\{detectedGpuVendor}\{procName}.exe"
            }, hw);

            Assert.True(decision.IsProtected);
            Assert.Equal(ProtectionCategory.GpuInfrastructure, decision.Category);
        }

        [Theory]
        [InlineData("Dell Inc.", "DellSupportAssistAgent", "Dell Technologies")]
        [InlineData("HP", "HPAudioAnalytics", "HP Inc.")]
        [InlineData("LENOVO", "LenovoVantageService", "Lenovo")]
        [InlineData("Micro-Star International Co., Ltd.", "MSI_Companion_Service", "MSI")]
        public void ProtectedDetector_DynamicallyProtectsDetectedOemVendorSoftware(
            string oemManufacturer, string procName, string publisher)
        {
            var hw = new DeviceHardwareFacts
            {
                SystemManufacturer = oemManufacturer,
                SystemProductName = $"{oemManufacturer} Laptop"
            };
            var detector = new UniversalProtectedComponentDetector(() => hw);

            var decision = detector.Evaluate(new DiscoveredComponentRecord
            {
                ComponentKey = $"proc:{procName}",
                Kind = ComponentKind.Process,
                ProcessId = 4600,
                Name = procName,
                Publisher = publisher,
                IsSignatureValid = true,
                ExecutablePath = $@"C:\Program Files\OEM\{procName}.exe"
            }, hw);

            Assert.True(decision.IsProtected);
            Assert.Equal(ProtectionCategory.OemDeviceManagement, decision.Category);
        }

        [Fact]
        public void ProtectedDetector_FailsClosedOnUnknownOrSelfHostComponents()
        {
            var detector = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var hw = detector.CaptureHardwareFacts();

            var unknownDecision = detector.Evaluate(new DiscoveredComponentRecord
            {
                ComponentKey = "proc:unknown_bin",
                Kind = ComponentKind.Process,
                SessionId = 1,
                ProcessId = 7100,
                Name = "unknown_bin",
                ExecutablePath = string.Empty,
                Publisher = string.Empty,
                IsSignatureValid = false
            }, hw);
            Assert.True(unknownDecision.IsProtected);
            Assert.Equal(ProtectionCategory.UnknownOrUncertain, unknownDecision.Category);

            var selfDecision = detector.Evaluate(new DiscoveredComponentRecord
            {
                ComponentKey = "proc:self",
                Kind = ComponentKind.Process,
                ProcessId = Process.GetCurrentProcess().Id,
                Name = "testhost"
            }, hw);
            Assert.True(selfDecision.IsProtected);
            Assert.Equal(ProtectionCategory.SelfHost, selfDecision.Category);
        }

        [Fact]
        public void Planner_ProtectsActiveAppAndAllDependencies_WhileAllowingIsolatedUnusedHelper()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var activeMain = MakeProc(10001, "MyCreativeApp", @"C:\Program Files\MyCreative\MyCreativeApp.exe",
                "Creative Corp", "MyCreative Suite", @"C:\Program Files\MyCreative", hasVisibleWindow: true, startUtc: start);
            var activeChildPlugin = MakeProc(10002, "CreativePluginHost", @"C:\Program Files\MyCreative\CreativePluginHost.exe",
                "Creative Corp", "CreativePluginHost", @"C:\Program Files\OtherPluginDir", parentPid: 10001, parentName: "MyCreativeApp", startUtc: start);
            var licensingProc = MakeProc(10003, "FNPLicensingService", @"C:\Program Files\Common Files\FlexNet\FNPLicensingService.exe",
                "Flexera Software LLC", "FlexNet Licensing", @"C:\Program Files\Common Files\FlexNet", startUtc: start);
            var closedIdleHelper = MakeProc(10004, "AcmeLeftoverTrayUpdater", @"C:\Program Files\AcmeOldTool\AcmeLeftoverTrayUpdater.exe",
                "Acme Tools Inc.", "Acme Old Tool Tray", @"C:\Program Files\AcmeOldTool", parentPid: 4, parentName: "explorer", startUtc: start);

            var snapshot = BuildSnapshot(new[] { activeMain, activeChildPlugin, licensingProc, closedIdleHelper });
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => snapshot);
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts
            {
                ForegroundPid = 10001,
                ActiveGuiPids = new HashSet<int> { 10001 }
            });
            var planner = new AdaptiveCleanupPlanner(scanner, own, new ProcessDependencyAnalyzer(), new ServiceDependencyAnalyzer());

            var plan = planner.BuildPlan();

            Assert.DoesNotContain(plan.CleanupCandidates, c => c.ProcessId == 10001);
            Assert.DoesNotContain(plan.CleanupCandidates, c => c.ProcessId == 10002);
            Assert.DoesNotContain(plan.CleanupCandidates, c => c.ProcessId == 10003);
            var candidate = Assert.Single(plan.CleanupCandidates);
            Assert.Equal(10004, candidate.ProcessId);
            Assert.Equal("AcmeLeftoverTrayUpdater", candidate.Name);
        }

        [Fact]
        public void ServiceDependencyAnalyzer_NeverTerminatesServiceMerelyBecauseGuiAppClosed()
        {
            var analyzer = new ServiceDependencyAnalyzer();
            var sharedSvc = new DiscoveredComponentRecord
            {
                ComponentKey = "svc:SharedVendorSvc",
                Kind = ComponentKind.Service,
                Name = "SharedVendorSvc",
                ServiceName = "SharedVendorSvc",
                Publisher = "Vendor Inc",
                ExecutablePath = @"C:\Program Files\Vendor\SharedVendorSvc.exe",
                ServiceType = 0x20, // Shared host
                StartupType = BiosOptimizer.Core.V4.Persistent.ServiceStartupType.Automatic,
                RunningState = BiosOptimizer.Core.V4.Persistent.ServiceRunningState.Running
            };
            var standaloneSvc = new DiscoveredComponentRecord
            {
                ComponentKey = "svc:StandaloneAppSvc",
                Kind = ComponentKind.Service,
                Name = "StandaloneAppSvc",
                ServiceName = "StandaloneAppSvc",
                Publisher = "Vendor Inc",
                ExecutablePath = @"C:\Program Files\Vendor\StandaloneAppSvc.exe",
                ServiceType = 0x10,
                StartupType = BiosOptimizer.Core.V4.Persistent.ServiceStartupType.Automatic,
                RunningState = BiosOptimizer.Core.V4.Persistent.ServiceRunningState.Running
            };

            var closedOwn = new OwnershipAnalysisResult
            {
                ComponentKey = standaloneSvc.ComponentKey,
                ApplicationName = "Vendor App",
                HasCertainOwnership = true,
                IsUserActive = false
            };
            var sharedRes = analyzer.AnalyzeService(sharedSvc, closedOwn, new[] { sharedSvc }, new Dictionary<string, OwnershipAnalysisResult>());
            var standaloneRes = analyzer.AnalyzeService(standaloneSvc, closedOwn, new[] { standaloneSvc }, new Dictionary<string, OwnershipAnalysisResult>());

            Assert.True(sharedRes.HasDependencyOrUncertainty);
            Assert.Equal(ProtectionCategory.SharedDependency, sharedRes.Category);

            // Closed-app protection prevents stopping StandaloneAppSvc just because Vendor App GUI is closed
            Assert.True(standaloneRes.HasDependencyOrUncertainty);
            Assert.Equal(ProtectionCategory.ActiveServiceClient, standaloneRes.Category);
        }

        [Fact]
        public async Task CleanupExecutor_VerifiesRealExit_BlocksDriftAndPidReuse_AndDetectsFakeExitFailure()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var idleHelper = MakeProc(11001, "IdleThirdPartyHelper", @"C:\Program Files\IdleApp\IdleThirdPartyHelper.exe",
                "Idle Corp", "IdleApp", @"C:\Program Files\IdleApp", startUtc: start);

            bool processBecameActiveBeforeCleanup = false;
            var fakeCtrl = new FakeProcessControl();
            fakeCtrl.AddProcess(11001, start);

            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var logger = CreateLogger();
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => BuildSnapshot(new[] { idleHelper }));
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts
            {
                ForegroundPid = processBecameActiveBeforeCleanup ? 11001 : 0,
                ActiveGuiPids = processBecameActiveBeforeCleanup ? new HashSet<int> { 11001 } : new HashSet<int>()
            });

            using var engine = new AIProcessKillerEngine(cfg, logger, hw, scanner, own, fakeCtrl, requireEngineEnableForCleanup: true);

            // 1. Live drift: user brings process active right before cleanup -> preflight must block before killing
            processBecameActiveBeforeCleanup = true;
            var initialPlan = engine.Planner.BuildPlan();
            Assert.Empty(initialPlan.CleanupCandidates); // actively protected

            // Also test fresh preflight catching drift on an already-built candidate
            processBecameActiveBeforeCleanup = false;
            var builtPlan = engine.Planner.BuildPlan();
            var candidate = Assert.Single(builtPlan.CleanupCandidates);
            processBecameActiveBeforeCleanup = true;
            var (_, driftOutcomes) = engine.CleanupExecutor.ExecuteCandidates(new[] { candidate }, "RUN-DRIFT");
            var driftOutcome = Assert.Single(driftOutcomes);
            Assert.False(driftOutcome.Executed);
            Assert.Empty(fakeCtrl.TerminatedPids);

            // 2. PID reuse protection: recycled PID with mismatched StartTimeUtc must abort before kill
            processBecameActiveBeforeCleanup = false;
            fakeCtrl.AddProcess(11001, start.AddSeconds(30));
            var reuseDecision = engine.PreflightValidator.ValidateFresh(candidate, builtPlan, requireEngineEnabled: true);
            Assert.False(reuseDecision.Allowed);
            Assert.Equal("PidReuseDrift", reuseDecision.BlockingGate);

            // 3. Normal verified cleanup: real exit verified & duplicate suppressed afterward
            fakeCtrl.AddProcess(11001, start);
            var cycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "TestVerifiedCleanup");
            Assert.True(cycle.Success);
            Assert.Equal(1, cycle.VerifiedCount);
            Assert.Single(fakeCtrl.TerminatedPids);

            // Immediate repeat is blocked by duplicate suppression if process were still present
            fakeCtrl.AddProcess(11001, start);
            var duplicateCycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "DuplicateAttempt");
            Assert.Equal(0, duplicateCycle.VerifiedCount);
            Assert.True(duplicateCycle.BlockedCount >= 1);

            // 4. Verification failure when OS says process is still alive after kill attempt
            engine.PreflightValidator.ClearCooldownForTests();
            fakeCtrl.SimulateKillDoesNotExit = true;
            fakeCtrl.AddProcess(11001, start);
            var failCycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "VerifyFailureTest");
            Assert.Equal(0, failCycle.VerifiedCount);
            Assert.Equal(1, failCycle.FailedCount);
        }

        [Fact]
        public async Task Engine_ConcurrentScanAndCycleCalls_SerializeWithoutRace()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var helper = MakeProc(12001, "SlowIdleHelper", @"C:\Program Files\SlowApp\SlowIdleHelper.exe",
                "Slow Co", "SlowApp", @"C:\Program Files\SlowApp", startUtc: start);
            var fakeCtrl = new FakeProcessControl();
            fakeCtrl.AddProcess(12001, start);

            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => BuildSnapshot(new[] { helper }));
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts());

            using var engine = new AIProcessKillerEngine(cfg, CreateLogger(), hw, scanner, own, fakeCtrl, requireEngineEnableForCleanup: true);

            var tasks = Enumerable.Range(0, 6)
                .Select(i => i % 2 == 0
                    ? engine.RunScanOnlyAsync($"ConcurrentScan_{i}")
                    : engine.RunCycleAsync(executeCleanup: true, trigger: $"ConcurrentCycle_{i}"))
                .ToArray();

            var results = await Task.WhenAll(tasks);
            Assert.All(results, r => Assert.True(r.Success));
            // Process killed at most once across concurrent execution attempts due to single-flight + cooldown
            Assert.Single(fakeCtrl.TerminatedPids);
        }

        [Fact]
        public void OwnershipDetector_ProtectsSiblingHelperInParentOrSubfolder()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var mainApp = MakeProc(13001, "MainStudio", @"C:\Program Files\StudioSuite\MainStudio.exe",
                "Studio Inc", "", @"C:\Program Files\StudioSuite", hasVisibleWindow: true, startUtc: start);
            var subHelper = MakeProc(13002, "SuiteHelper", @"C:\Program Files\StudioSuite\helpers\SuiteHelper.exe",
                "Studio Inc", "Helper", @"C:\Program Files\StudioSuite\helpers", parentPid: 4, parentName: "explorer", startUtc: start);

            var snap = BuildSnapshot(new[] { mainApp, subHelper });
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => snap);
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts
            {
                ForegroundPid = 13001,
                ActiveGuiPids = new HashSet<int> { 13001 }
            });
            var planner = new AdaptiveCleanupPlanner(scanner, own, new ProcessDependencyAnalyzer(), new ServiceDependencyAnalyzer());

            var plan = planner.BuildPlan();
            Assert.Empty(plan.CleanupCandidates);
        }

        [Theory]
        [InlineData("wireguard", "WireGuard LLC")]
        [InlineData("tailscaled", "Tailscale Inc.")]
        [InlineData("vmware-vmx", "VMware, Inc.")]
        public void ProtectedDetector_ProtectsNetworkVpnAndVirtualizationComponents(string procName, string publisher)
        {
            var detector = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var decision = detector.Evaluate(new DiscoveredComponentRecord
            {
                ComponentKey = $"proc:{procName}",
                Kind = ComponentKind.Process,
                SessionId = 1,
                ProcessId = 14001,
                Name = procName,
                Publisher = publisher,
                IsSignatureValid = true,
                ExecutablePath = $@"C:\Program Files\Net\{procName}.exe"
            }, new DeviceHardwareFacts());

            Assert.True(decision.IsProtected);
            Assert.Equal(ProtectionCategory.SecurityInfrastructure, decision.Category);
        }

        [Fact]
        public void CleanupExecutor_RevalidatesFreshlyBetweenSequentialCandidates()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var helperA = MakeProc(15001, "AlphaUnused", @"C:\Program Files\AlphaApp\AlphaUnused.exe",
                "Alpha Co", "AlphaApp", @"C:\Program Files\AlphaApp", startUtc: start);
            var helperB = MakeProc(15002, "BetaBecomesActive", @"C:\Program Files\BetaApp\BetaBecomesActive.exe",
                "Beta Co", "BetaApp", @"C:\Program Files\BetaApp", startUtc: start);

            bool betaActivated = false;
            var fakeCtrl = new FakeProcessControl();
            fakeCtrl.AddProcess(15001, start);
            fakeCtrl.AddProcess(15002, start);
            fakeCtrl.OnTerminateCallback = pid =>
            {
                if (pid == 15001) betaActivated = true;
            };

            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => BuildSnapshot(new[] { helperA, helperB }));
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts
            {
                ForegroundPid = betaActivated ? 15002 : 0,
                ActiveGuiPids = betaActivated ? new HashSet<int> { 15002 } : new HashSet<int>()
            });

            using var engine = new AIProcessKillerEngine(cfg, CreateLogger(), hw, scanner, own, fakeCtrl, requireEngineEnableForCleanup: true);
            var plan = engine.Planner.BuildPlan();
            Assert.Equal(2, plan.CleanupCandidates.Count);

            var (_, outcomes) = engine.CleanupExecutor.ExecuteCandidates(plan.CleanupCandidates, "RUN-SEQ-DRIFT");
            Assert.Equal(2, outcomes.Count);
            Assert.Contains(outcomes, o => o.ProcessId == 15001 && o.Verified);
            Assert.Contains(outcomes, o => o.ProcessId == 15002 && !o.Executed && o.Disposition == ComponentDisposition.SkippedDrift);
            Assert.Equal(new[] { 15001 }, fakeCtrl.TerminatedPids);
        }

        [Fact]
        public void Planner_PropagatesParentChildProtection_RegardlessOfProcessEnumerationOrder()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            // Child is listed BEFORE parent, and parent is listed BEFORE its licensing child.
            // Both depend on LicensingService (16003), so fixed-point propagation must protect all 3 regardless of PID order.
            var grandChild = MakeProc(16001, "AlphaRenderWorker", @"C:\Program Files\AlphaSuite\AlphaRenderWorker.exe",
                "Alpha Co", "Alpha Worker", @"C:\Program Files\AlphaWorkerDir", parentPid: 16002, parentName: "AlphaBridge", startUtc: start);
            var middleParent = MakeProc(16002, "AlphaBridge", @"C:\Program Files\AlphaBridge\AlphaBridge.exe",
                "Alpha Co", "Alpha Bridge", @"C:\Program Files\AlphaBridge", parentPid: 16003, parentName: "FNPLicensingService", startUtc: start);
            var licensingRoot = MakeProc(16003, "FNPLicensingService", @"C:\Program Files\FlexNet\FNPLicensingService.exe",
                "Flexera Software LLC", "FlexNet Licensing", @"C:\Program Files\FlexNet", parentPid: 4, parentName: "explorer", startUtc: start);

            var snap = BuildSnapshot(new[] { grandChild, middleParent, licensingRoot });
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => snap);
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts());
            var planner = new AdaptiveCleanupPlanner(scanner, own, new ProcessDependencyAnalyzer(), new ServiceDependencyAnalyzer());

            var plan = planner.BuildPlan();
            Assert.Empty(plan.CleanupCandidates);
            Assert.Equal(3, plan.ProtectedComponents.Count);
        }

        [Fact]
        public async Task Engine_TracksLaunchExit_DetectsSilentRespawn_NeutralizesAndRestoresLaunchSources_AndHonorsFailures()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            string helperPath = @"C:\Program Files\SampleEditor\SampleHelper.exe";
            var mainApp = MakeProc(17001, "SampleEditor", @"C:\Program Files\SampleEditor\SampleEditor.exe",
                "Sample Co", "Sample Editor", @"C:\Program Files\SampleEditor", hasVisibleWindow: true, startUtc: start);
            var helperProc = MakeProc(17002, "SampleHelper", helperPath,
                "Sample Co", "Sample Editor", @"C:\Program Files\SampleEditor", parentPid: 4, parentName: "explorer", startUtc: start);

            bool appRunning = true;
            bool helperRunning = true;
            int helperPid = 17002;
            DateTime helperStart = start;
            var fakeCtrl = new FakeProcessControl { SimulatedRunEntryPath = helperPath };
            fakeCtrl.AddProcess(17001, start, "SampleEditor");
            fakeCtrl.AddProcess(17002, start, "SampleHelper");

            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var logger = CreateLogger();
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () =>
            {
                var list = new List<DiscoveredProcessInfo>();
                if (appRunning) list.Add(mainApp);
                if (helperRunning)
                {
                    list.Add(MakeProc(helperPid, "SampleHelper", helperPath,
                        "Sample Co", "Sample Editor", @"C:\Program Files\SampleEditor", parentPid: 4, parentName: "explorer", startUtc: helperStart));
                }
                return BuildSnapshot(list);
            });
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts
            {
                ForegroundPid = appRunning ? 17001 : 0,
                ActiveGuiPids = appRunning ? new HashSet<int> { 17001 } : new HashSet<int>()
            });

            using var engine = new AIProcessKillerEngine(cfg, logger, hw, scanner, own, fakeCtrl, requireEngineEnableForCleanup: true);

            // 1. App running -> helper protected; active session visible
            var activeCycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "ActiveSession");
            Assert.True(activeCycle.Success);
            Assert.Equal(0, activeCycle.VerifiedCount);
            var snapActive = engine.GetStatusSnapshot();
            Assert.Equal(1, snapActive.ActiveAppsCount);
            Assert.Single(snapActive.ActiveSessions);

            // 2. App exits, failed kill attempt does NOT suppress retry cooldown
            appRunning = false;
            fakeCtrl.SimulateKillDoesNotExit = true;
            var failedAttempt = await engine.RunCycleAsync(executeCleanup: true, trigger: "ExitTransientFailure");
            Assert.False(failedAttempt.Success);
            Assert.Equal(1, failedAttempt.FailedCount);
            Assert.Equal(0, failedAttempt.VerifiedCount);

            // Retry succeeds immediately without blocked cooldown
            fakeCtrl.SimulateKillDoesNotExit = false;
            var exitCleaned = await engine.RunCycleAsync(executeCleanup: true, trigger: "ExitRetryCleanup");
            Assert.True(exitCleaned.Success);
            Assert.Equal(1, exitCleaned.VerifiedCount);

            // 3. Helper silently restarts with new PID while app remains closed -> RespawnDetected + launch trigger neutralized
            helperPid = 17003;
            helperStart = start.AddSeconds(10);
            fakeCtrl.AddProcess(helperPid, helperStart, "SampleHelper");
            var respawnCycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "RespawnCheck");
            Assert.True(respawnCycle.Success);
            Assert.Equal(1, respawnCycle.VerifiedCount);
            Assert.Single(fakeCtrl.SuppressedLaunchSources);
            Assert.Equal(1, engine.GetStatusSnapshot().NeutralizedLaunchSourcesCount);
            Assert.Equal(1, engine.GetStatusSnapshot().RollbackAvailableCount);

            // 4. Re-launching the app automatically restores its neutralized launch source
            helperRunning = false;
            appRunning = true;
            var relaunchCycle = await engine.RunCycleAsync(executeCleanup: true, trigger: "AppRelaunch");
            Assert.True(relaunchCycle.Success);
            Assert.Single(fakeCtrl.RestoredLaunchSources);
            Assert.Equal(0, engine.GetStatusSnapshot().RollbackAvailableCount);
        }

        [Fact]
        public async Task Engine_TargetedBlockedCleanup_DoesNotReportFakeSuccess()
        {
            var start = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
            var idle = MakeProc(18001, "LockedHelper", @"C:\Program Files\Locked\LockedHelper.exe",
                "Locked Co", "Locked App", @"C:\Program Files\Locked", startUtc: start);

            var fakeCtrl = new FakeProcessControl();
            fakeCtrl.AddProcess(18001, start, "OtherProcessName"); // mismatched PID owner triggers PidReuseDrift block

            var cfg = CreateConfig(enabled: true, intervalMinutes: 1, startOnLogin: true);
            var hw = new UniversalProtectedComponentDetector(() => new DeviceHardwareFacts());
            var scanner = new ThirdPartyProcessServiceScanner(hw, () => BuildSnapshot(new[] { idle }));
            var own = new ApplicationOwnershipDetector(() => new ActiveUserSessionFacts());

            using var engine = new AIProcessKillerEngine(cfg, CreateLogger(), hw, scanner, own, fakeCtrl, requireEngineEnableForCleanup: true);
            var cycle = await engine.RunCycleAsync(
                executeCleanup: true,
                trigger: "TargetedBlockTest",
                selectedComponentKeys: new[] { ThirdPartyProcessServiceScanner.BuildProcessKey(18001, start) });

            Assert.False(cycle.Success);
            Assert.Equal(0, cycle.VerifiedCount);
            Assert.Equal(1, cycle.BlockedCount);
        }
    }
}
