#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Environments;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Verification;
using Xunit;
using IfaceStartup = BiosOptimizer.Core.Interfaces.ServiceStartupType;
using ProcStartup = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;
using ProcRunning = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class AiProcessKillerAdvancedServiceCleanupTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly StateJournal _journal;
        private readonly LifecycleAuditLogger _audit;
        private readonly StartupGovernanceLedger _ledger;
        private readonly V4RollbackEngine _rollback;
        private readonly GlobalAppliedStateManager _appliedState;

        public AiProcessKillerAdvancedServiceCleanupTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_apk_svc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _journal = new StateJournal(Path.Combine(_tempDir, "journal.json"));
            _audit = new LifecycleAuditLogger(Path.Combine(_tempDir, "audit.jsonl"));
            _ledger = new StartupGovernanceLedger(Path.Combine(_tempDir, "ledger.json"));
            _rollback = new V4RollbackEngine(Path.Combine(_tempDir, "tx"));
            _appliedState = new GlobalAppliedStateManager(Path.Combine(_tempDir, "applied"));
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
        }

        public void Dispose()
        {
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        private sealed class FakeServiceManager : IServiceManager
        {
            public sealed class Entry
            {
                public IfaceStartup Startup { get; set; }
                public bool Running { get; set; }
                public bool DelayedAutoStart { get; set; }
                public bool TriggerStart { get; set; }
                public bool StopShouldFail { get; set; }
                public bool SetStartupShouldFail { get; set; }
                public bool FailStartOnRestore { get; set; }
                public bool Exists { get; set; } = true;
                public uint ServiceType { get; set; } = 0x10;
                public uint ControlsAccepted { get; set; } = 0x1;
                public int HostingPid { get; set; } = 4200;
                public List<string> RunningDependents { get; set; } = new();
                public int StopCalls { get; set; }
                public int SetStartupCalls { get; set; }
                public int StartCalls { get; set; }
                public Action? BeforeStop { get; set; }
            }

            public Dictionary<string, Entry> Services { get; } = new(StringComparer.OrdinalIgnoreCase);

            public ServiceState? GetService(string serviceName) => null;
            public List<ServiceState> GetAllServices() => new();
            public IfaceStartup GetStartupType(string serviceName)
                => Services.TryGetValue(serviceName, out var e) ? e.Startup : IfaceStartup.Unknown;
            public BiosOptimizer.Core.Interfaces.ServiceRunningState GetRunningState(string serviceName)
                => Services.TryGetValue(serviceName, out var e)
                    ? (e.Running ? BiosOptimizer.Core.Interfaces.ServiceRunningState.Running : BiosOptimizer.Core.Interfaces.ServiceRunningState.Stopped)
                    : BiosOptimizer.Core.Interfaces.ServiceRunningState.Unknown;

            public bool SetStartupType(string serviceName, IfaceStartup startupType)
            {
                if (!Services.TryGetValue(serviceName, out var e) || !e.Exists)
                    return false;
                e.SetStartupCalls++;
                if (e.SetStartupShouldFail)
                    return false;
                e.Startup = startupType;
                e.DelayedAutoStart = startupType == IfaceStartup.AutomaticDelayedStart;
                return true;
            }

            public bool Start(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e) || !e.Exists)
                    return false;
                e.StartCalls++;
                if (e.FailStartOnRestore)
                    return false;
                e.Running = true;
                return true;
            }

            public bool Stop(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e) || !e.Exists)
                    return false;
                e.BeforeStop?.Invoke();
                e.StopCalls++;
                if (e.StopShouldFail)
                    return false;
                e.Running = false;
                return true;
            }

            public bool Restart(string serviceName) => Stop(serviceName) && Start(serviceName);

            public (bool Found, uint ServiceType, uint ControlsAccepted, uint StartType, bool DelayedAutoStart, bool TriggerStart, int HostingPid, ProcRunning RunningState, List<string> RunningDependents) QueryLive(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e) || !e.Exists)
                    return (false, 0, 0, 0, false, false, 0, ProcRunning.Unknown, new List<string>());

                uint rawStart = e.Startup switch
                {
                    IfaceStartup.Automatic or IfaceStartup.AutomaticDelayedStart => 2u,
                    IfaceStartup.Manual => 3u,
                    IfaceStartup.Disabled => 4u,
                    _ => 3u
                };
                return (true, e.ServiceType, e.ControlsAccepted, rawStart, e.DelayedAutoStart, e.TriggerStart, e.HostingPid,
                    e.Running ? ProcRunning.Running : ProcRunning.Stopped, new List<string>(e.RunningDependents));
            }
        }

        private static DiscoveredServiceInfo MakeService(
            string name,
            ProcStartup startup = ProcStartup.Automatic,
            ProcRunning running = ProcRunning.Running,
            bool delayed = false,
            bool trigger = false,
            uint serviceType = 0x10,
            uint controlsAccepted = 0x1,
            int hostingPid = 4200,
            string hostingProcessName = "",
            // Mock location: real Windows-directory services are never eligible (see StrictProtectionGateTests).
            string binaryPath = @"C:\Mock\Services\svchost.exe",
            string publisher = "Microsoft Corporation",
            bool isSigned = true,
            List<string>? dependsOn = null,
            List<string>? dependents = null,
            List<string>? runningDependents = null) => new()
        {
            ServiceName = name,
            DisplayName = name,
            BinaryPath = binaryPath,
            Publisher = publisher,
            IsSignatureValid = isSigned,
            SignerSubject = isSigned ? publisher : string.Empty,
            StartupType = startup,
            RawStartType = startup switch
            {
                ProcStartup.Automatic or ProcStartup.AutomaticDelayedStart => 2u,
                ProcStartup.Manual => 3u,
                ProcStartup.Disabled => 4u,
                _ => 3u
            },
            IsTriggerStart = trigger,
            RunningState = running,
            ServiceType = serviceType,
            ControlsAccepted = controlsAccepted,
            HostingProcessId = hostingPid,
            HostingProcessName = hostingProcessName,
            DependsOnServices = dependsOn ?? new List<string>(),
            DependentServices = dependents ?? new List<string>(),
            RunningDependentServices = runningDependents ?? new List<string>()
        };

        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot BuildSnapshot(
            IEnumerable<DiscoveredServiceInfo> services,
            IEnumerable<DiscoveredProcessInfo>? processes = null)
        {
            var procs = (processes ?? Array.Empty<DiscoveredProcessInfo>()).ToList();
            return new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                procs,
                procs.ToDictionary(p => p.Identity.ProcessId),
                services.ToList(),
                Array.Empty<StartupSourceCandidate>(),
                DateTime.UtcNow);
        }

        private AdaptiveProcessManagerConfig EnabledConfig() => new()
        {
            IsEnabled = true,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            GracePeriodSeconds = 0
        };

        private UnifiedLifecycleExecutor CreateExecutor(
            FakeServiceManager fakeMgr,
            ServiceDependencyEngine? svcEngine = null,
            Func<string, string, (bool, string)>? verifyOverride = null)
        {
            var depEngine = svcEngine ?? new ServiceDependencyEngine();
            var classifier = new BackgroundClassificationEngine(
                AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance,
                depEngine,
                _appliedState);

            return new UnifiedLifecycleExecutor(
                UnifiedDiscoveryAndIdentityEngine.Instance,
                classifier,
                AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance,
                SafetyKernelAdapter.Instance,
                _journal,
                _audit,
                _ledger,
                _rollback,
                fakeMgr,
                _appliedState)
            {
                LiveScmQueryOverrideForTests = fakeMgr.QueryLive,
                VerifyServiceOverrideForTests = verifyOverride
            };
        }

        [Fact]
        public void Discovery_RealHost_CapturesCanonicalIdentitySharedHostDelayedTriggerAndMissingScm()
        {
            var discovery = new UnifiedDiscoveryAndIdentityEngine();
            var all = discovery.DiscoverAllServices();

            Assert.True(all.Count >= 40, $"Expected live service discovery >= 40, found {all.Count}.");
            Assert.Contains(all, s => (s.ServiceType & 0x20u) != 0 && s.HostingProcessName.Equals("svchost", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(all, s => s.DependsOnServices.Count > 0 || s.DependentServices.Count > 0);
            Assert.Contains(all, s => s.IsTriggerStart);

            // Missing / inaccessible service fails gracefully without throwing
            bool missingOk = UnifiedDiscoveryAndIdentityEngine.TryQuerySingleServiceStartupDetails(
                $"NonExistentEoSvc_{Guid.NewGuid():N}",
                out _, out _, out _, out _, out _, out _, out _, out _, out _);
            Assert.False(missingOk);
        }

        [Fact]
        public void Classification_SeparatesAllStatesAndProtectsCriticalHardwareUpdateAndUnknown()
        {
            var env = new ServiceEnvironmentContext
            {
                WindowsBuildNumber = 26300,
                IsDomainJoined = false,
                HasAudioDevice = true,
                HasTouchScreen = false,
                HasBluetoothHardwareOrDevices = true,
                HasBiometricHardware = true,
                HasWifiAdapterActive = true,
                HasVirtualizationActive = true,
                IsGamingActive = true
            };
            var depEngine = new ServiceDependencyEngine { EnvironmentOverrideForTests = () => env };
            var classifier = new BackgroundClassificationEngine(
                AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance,
                depEngine,
                _appliedState);

            var services = new[]
            {
                MakeService("WpcMonSvc", ProcStartup.Automatic, ProcRunning.Running, trigger: false), // -> SAFE_TO_STOP_AND_DISABLE (Disabled)
                MakeService("dmwappushservice", ProcStartup.Manual, ProcRunning.Running, trigger: true), // -> SAFE_TO_STOP_ONLY (trigger preserved)
                MakeService("WbioSrvc", ProcStartup.Automatic, ProcRunning.Running, trigger: false), // Biometrics=True -> CONDITIONAL
                MakeService("XblAuthManager", ProcStartup.Automatic, ProcRunning.Running, trigger: false), // GamingActive=True -> CONDITIONAL
                MakeService("WinDefend", ProcStartup.Automatic, ProcRunning.Running, binaryPath: @"C:\ProgramData\Microsoft\Windows Defender\MsMpEng.exe"), // -> KEEP_ENABLED
                MakeService("wuauserv", ProcStartup.Manual, ProcRunning.Stopped, binaryPath: @"C:\Windows\System32\svchost.exe"), // Windows Update excluded -> KEEP_ENABLED
                MakeService("WlanSvc", ProcStartup.Automatic, ProcRunning.Running, binaryPath: @"C:\Windows\System32\svchost.exe"), // Networking -> KEEP_ENABLED
                MakeService("AudioSrv", ProcStartup.Automatic, ProcRunning.Running, binaryPath: @"C:\Windows\System32\svchost.exe"), // Audio -> KEEP_ENABLED
                MakeService("StorSvc", ProcStartup.Manual, ProcRunning.Running, trigger: true, binaryPath: @"C:\Windows\System32\svchost.exe"), // HardProtectRegistry -> BLOCKED
                MakeService("RetailDemo", ProcStartup.Disabled, ProcRunning.Stopped), // Already disabled -> ALREADY_OPTIMIZED
                MakeService("OpaqueUnverifiedSvc", ProcStartup.Automatic, ProcRunning.Running, binaryPath: "", publisher: "", isSigned: false) // -> UNKNOWN
            };

            var snap = BuildSnapshot(services);
            var cfg = EnabledConfig();
            var map = services.ToDictionary(s => s.ServiceName, s => classifier.ClassifyService(s, snap, cfg));

            Assert.Equal(ServiceAiLifecycleState.SAFE_TO_STOP_AND_DISABLE, map["WpcMonSvc"].AiServiceState);
            Assert.Equal(ProcStartup.Disabled, map["WpcMonSvc"].TargetStartupType);
            Assert.True(map["WpcMonSvc"].IsEligibleToManage);

            Assert.Equal(ServiceAiLifecycleState.SAFE_TO_STOP_ONLY, map["dmwappushservice"].AiServiceState);
            Assert.False(map["dmwappushservice"].SafeToModifyStartup);
            Assert.True(map["dmwappushservice"].IsEligibleToManage);

            Assert.Equal(ServiceAiLifecycleState.CONDITIONAL, map["WbioSrvc"].AiServiceState);
            Assert.False(map["WbioSrvc"].IsEligibleToManage);
            Assert.Equal(ServiceAiLifecycleState.CONDITIONAL, map["XblAuthManager"].AiServiceState);

            Assert.Equal(ServiceAiLifecycleState.KEEP_ENABLED, map["WinDefend"].AiServiceState);
            Assert.Equal(ServiceAiLifecycleState.KEEP_ENABLED, map["wuauserv"].AiServiceState);
            Assert.Equal(ServiceAiLifecycleState.KEEP_ENABLED, map["WlanSvc"].AiServiceState);
            Assert.Equal(ServiceAiLifecycleState.KEEP_ENABLED, map["AudioSrv"].AiServiceState);
            Assert.Equal(ServiceAiLifecycleState.BLOCKED, map["StorSvc"].AiServiceState);
            Assert.Equal(ServiceAiLifecycleState.ALREADY_OPTIMIZED, map["RetailDemo"].AiServiceState);
            Assert.False(map["RetailDemo"].IsEligibleToManage);

            Assert.Equal(ServiceAiLifecycleState.UNKNOWN, map["OpaqueUnverifiedSvc"].AiServiceState);
            Assert.Equal(CandidateLifecycleClass.Unknown, map["OpaqueUnverifiedSvc"].LifecycleClass);
            Assert.False(map["OpaqueUnverifiedSvc"].IsEligibleToManage);
        }

        [Fact]
        public async Task RuntimeCleanup_HandlesSharedSvchostTimeoutAccessDeniedAndMidExecutionDrift()
        {
            var fakeMgr = new FakeServiceManager();
            // 1. Shared svchost SAFE_TO_STOP_AND_DISABLE (must stop via SCM ONLY, never kill host process)
            fakeMgr.Services["MapsBroker"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.AutomaticDelayedStart,
                DelayedAutoStart = true,
                Running = true,
                ServiceType = 0x20,
                HostingPid = 888
            };
            // 2. Stop failure / timeout -> must abort startup disable too (§10)
            fakeMgr.Services["WpcMonSvc"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Automatic,
                Running = true,
                StopShouldFail = true
            };
            // 3. Mid-execution drift -> gains running dependent before stop
            fakeMgr.Services["RetailDemo"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Automatic,
                Running = true
            };
            // Set drift hook after classification
            fakeMgr.Services["RpcLocator"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Automatic,
                Running = true,
                SetStartupShouldFail = true // Access denied / failure during startup change AFTER stop -> triggers partial rollback!
            };

            var svcs = new[]
            {
                MakeService("MapsBroker", ProcStartup.AutomaticDelayedStart, ProcRunning.Running, delayed: true, serviceType: 0x20, hostingPid: 888, hostingProcessName: "svchost"),
                MakeService("WpcMonSvc", ProcStartup.Automatic, ProcRunning.Running),
                MakeService("RetailDemo", ProcStartup.Automatic, ProcRunning.Running),
                MakeService("RpcLocator", ProcStartup.Automatic, ProcRunning.Running)
            };

            int callStage = 0;
            var executor = CreateExecutor(fakeMgr, new ServiceDependencyEngine { EnvironmentOverrideForTests = () => new ServiceEnvironmentContext { WindowsBuildNumber = 26300 } });
            executor.SnapshotOverrideForTests = () =>
            {
                callStage = 1;
                return BuildSnapshot(svcs);
            };
            executor.LiveScmQueryOverrideForTests = name =>
            {
                if (callStage == 1 && name == "RetailDemo")
                {
                    // Simulate dependent service starting mid-execution
                    fakeMgr.Services["RetailDemo"].RunningDependents.Add("DependentWorker");
                    callStage = 2;
                }
                return fakeMgr.QueryLive(name);
            };

            var summary = await executor.ExecutePipelineAsync(EnabledConfig(), forceDryRun: false, ignoreSettingsOverride: true);

            // MapsBroker: stopped via SCM and startup Disabled
            Assert.Equal(IfaceStartup.Disabled, fakeMgr.Services["MapsBroker"].Startup);
            Assert.False(fakeMgr.Services["MapsBroker"].Running);
            Assert.Equal(1, fakeMgr.Services["MapsBroker"].StopCalls);

            // WpcMonSvc: stop failed -> MUST NOT modify startup!
            Assert.Equal(IfaceStartup.Automatic, fakeMgr.Services["WpcMonSvc"].Startup);
            Assert.True(fakeMgr.Services["WpcMonSvc"].Running);
            Assert.Equal(0, fakeMgr.Services["WpcMonSvc"].SetStartupCalls);

            // RetailDemo: mid-execution running dependent -> blocked cleanly
            Assert.Equal(IfaceStartup.Automatic, fakeMgr.Services["RetailDemo"].Startup);
            Assert.True(fakeMgr.Services["RetailDemo"].Running);

            // RpcLocator: stop succeeded, startup change failed -> partial rollback MUST restart it cleanly
            Assert.True(fakeMgr.Services["RpcLocator"].Running);
            Assert.True(fakeMgr.Services["RpcLocator"].StartCalls >= 1);
            Assert.Equal(1, summary.StoppedServicesCount);
            Assert.Equal(1, summary.ServicesStartupDisabledCount);
            Assert.Equal(2, summary.ServicesFailedCount);
        }

        [Fact]
        public async Task StartupVerificationFailureAndRollback_RestoresDelayedStartRunningStateAndHandlesMissing()
        {
            var fakeMgr = new FakeServiceManager();
            fakeMgr.Services["MapsBroker"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.AutomaticDelayedStart,
                DelayedAutoStart = true,
                Running = true
            };
            fakeMgr.Services["WpcMonSvc"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Automatic,
                Running = true
            };

            // Inject readback verification mismatch ONLY on WpcMonSvc
            var executor = CreateExecutor(
                fakeMgr,
                new ServiceDependencyEngine { EnvironmentOverrideForTests = () => new ServiceEnvironmentContext { WindowsBuildNumber = 26300 } },
                verifyOverride: (name, expected) => name == "WpcMonSvc"
                    ? (false, "Injected readback mismatch")
                    : (true, "Verified"));
            executor.SnapshotOverrideForTests = () => BuildSnapshot(new[]
            {
                MakeService("MapsBroker", ProcStartup.AutomaticDelayedStart, ProcRunning.Running, delayed: true),
                MakeService("WpcMonSvc", ProcStartup.Automatic, ProcRunning.Running)
            });

            var summary = await executor.ExecutePipelineAsync(EnabledConfig(), forceDryRun: false, ignoreSettingsOverride: true);

            // MapsBroker succeeded
            var mbDetail = summary.ServiceActionDetails.Single(d => d.ServiceName == "MapsBroker");
            Assert.Equal("VERIFIED", mbDetail.FinalStatus);
            Assert.Equal(IfaceStartup.Disabled, fakeMgr.Services["MapsBroker"].Startup);
            Assert.False(fakeMgr.Services["MapsBroker"].Running);

            // WpcMonSvc failed verification and was auto-rolled back to Automatic + Running!
            var wpcDetail = summary.ServiceActionDetails.Single(d => d.ServiceName == "WpcMonSvc");
            Assert.Equal("FAILED_VERIFICATION", wpcDetail.FinalStatus);
            Assert.True(wpcDetail.RollbackAttempted);
            Assert.True(wpcDetail.RollbackVerified);
            Assert.Equal(IfaceStartup.Automatic, fakeMgr.Services["WpcMonSvc"].Startup);
            Assert.True(fakeMgr.Services["WpcMonSvc"].Running);

            // Now run RestoreAllTrackedAsync -> restores MapsBroker back to AutomaticDelayedStart + Running
            var (total, restored, msgs) = await executor.RestoreAllTrackedAsync();
            Assert.True(total >= 1 && restored >= 1, string.Join("; ", msgs));
            Assert.Equal(IfaceStartup.AutomaticDelayedStart, fakeMgr.Services["MapsBroker"].Startup);
            Assert.True(fakeMgr.Services["MapsBroker"].DelayedAutoStart);
            Assert.True(fakeMgr.Services["MapsBroker"].Running);

            // Partial/missing service rollback fails cleanly with diagnostic message without throwing
            var missingTx = new V4TransactionRecord
            {
                TargetType = "Service",
                TargetIdentifier = "VanishedService",
                PreviousState = "Automatic",
                PreviousRunningState = "Running",
                Applied = true
            };
            bool missingOk = _rollback.TryRollbackTransaction(missingTx, fakeMgr, _ => (false, 0, false));
            Assert.False(missingOk);
            Assert.Contains("not found", missingTx.RestorationResult, StringComparison.OrdinalIgnoreCase);

            // Partial rollback when startup succeeds but restart fails keeps Restored = false
            fakeMgr.Services["MapsBroker"].FailStartOnRestore = true;
            var partialTx = new V4TransactionRecord
            {
                TargetType = "Service",
                TargetIdentifier = "MapsBroker",
                PreviousState = "Automatic",
                PreviousRunningState = "Running",
                Applied = true
            };
            fakeMgr.Services["MapsBroker"].Running = false;
            bool partialOk = _rollback.TryRollbackTransaction(partialTx, fakeMgr, s => (true, 2, false));
            Assert.False(partialOk);
            Assert.False(partialTx.Restored);
            Assert.Contains("Partial rollback", partialTx.RestorationResult, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task CrossEngineCoordination_SharedStatePreventsDuplicateTransactionsAndPreservesOriginalBaseline()
        {
            var fakeMgr = new FakeServiceManager();
            // Simulate Core Optimization having ALREADY disabled DiagTrack and recorded transaction + applied state
            fakeMgr.Services["DiagTrack"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Disabled,
                Running = false
            };
            var coreTx = new V4TransactionRecord
            {
                TransactionId = "CORE-ORIG-TX-1",
                BatchId = "V4-BATCH-CORE-1",
                TargetType = "Service",
                TargetIdentifier = "DiagTrack",
                PreviousState = "Automatic",
                NewState = "Disabled",
                PreviousRunningState = "Running",
                Applied = true
            };
            _rollback.RecordTransaction(coreTx);
            _appliedState.RecordApplied(
                GlobalOptimizationRegistry.NormalizeTarget("Service", "DiagTrack"),
                "SVC_DiagTrack",
                "MaximumPerformance",
                "MaximumPerformance",
                "Automatic",
                "Disabled",
                verified: true,
                rollbackAvailable: true,
                "V4-BATCH-CORE-1",
                "Service");

            // Also include WpcMonSvc untouched so AI Process Killer optimizes it
            fakeMgr.Services["WpcMonSvc"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.Automatic,
                Running = true
            };

            var depEngine = new ServiceDependencyEngine { EnvironmentOverrideForTests = () => new ServiceEnvironmentContext { WindowsBuildNumber = 26300 } };
            var executor = CreateExecutor(fakeMgr, depEngine);
            executor.SnapshotOverrideForTests = () => BuildSnapshot(new[]
            {
                MakeService("DiagTrack", ProcStartup.Disabled, ProcRunning.Stopped),
                MakeService("WpcMonSvc", ProcStartup.Automatic, ProcRunning.Running)
            });

            // Run 1: AI Process Killer recognizes DiagTrack as ALREADY_OPTIMIZED, optimizes WpcMonSvc only
            var run1 = await executor.ExecutePipelineAsync(EnabledConfig(), forceDryRun: false, ignoreSettingsOverride: true);
            Assert.True(run1.ServicesAlreadyOptimizedCount >= 1);
            Assert.Equal(1, run1.StoppedServicesCount);
            Assert.Equal(1, run1.ServicesStartupDisabledCount);
            Assert.Equal(0, fakeMgr.Services["DiagTrack"].StopCalls);
            Assert.Equal(0, fakeMgr.Services["DiagTrack"].SetStartupCalls);

            // Core Optimization's original backup for DiagTrack MUST remain intact and un-overwritten!
            var diagActive = _rollback.GetActiveServiceTransaction("DiagTrack");
            Assert.NotNull(diagActive);
            Assert.Equal("CORE-ORIG-TX-1", diagActive!.TransactionId);
            Assert.Equal("Automatic", diagActive.PreviousState);

            // Run 2 (Idempotency): WpcMonSvc now Disabled/Stopped -> zero mutations on second run
            executor.SnapshotOverrideForTests = () => BuildSnapshot(new[]
            {
                MakeService("DiagTrack", ProcStartup.Disabled, ProcRunning.Stopped),
                MakeService("WpcMonSvc", ProcStartup.Disabled, ProcRunning.Stopped)
            });
            var run2 = await executor.ExecutePipelineAsync(EnabledConfig(), forceDryRun: false, ignoreSettingsOverride: true);
            Assert.Equal(0, run2.StoppedServicesCount);
            Assert.Equal(0, run2.ServicesStartupDisabledCount);
            Assert.Equal(1, fakeMgr.Services["WpcMonSvc"].SetStartupCalls);

            // Core Optimization Planner checks live snapshot -> sees both ALREADY_OPTIMIZED (`Selected == 0` for them)
            var coreDep = new ServiceDependencyEngine
            {
                DiscoveryOverrideForTests = () => new[]
                {
                    MakeService("DiagTrack", ProcStartup.Disabled, ProcRunning.Stopped),
                    MakeService("WpcMonSvc", ProcStartup.Disabled, ProcRunning.Stopped)
                },
                EnvironmentOverrideForTests = () => new ServiceEnvironmentContext { WindowsBuildNumber = 26300 }
            };
            var cands = coreDep.GenerateCandidates(coreDep.ScanServices());
            Assert.Equal(2, cands.Count);
            Assert.All(cands, c => Assert.True(c.IsAlreadyOptimal));
            Assert.All(cands, c => Assert.False(c.IsSelected));
        }
    }
}
