#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Rollback;
using Xunit;
using IfaceStartup = BiosOptimizer.Core.Interfaces.ServiceStartupType;
using IfaceRunning = BiosOptimizer.Core.Interfaces.ServiceRunningState;
using ProcStartup = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;
using ProcRunning = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Application-aware plugin dependency protection. All processes, services and plugin vendor metadata
    /// here are mocked; nothing on the test machine is stopped or reconfigured.
    /// </summary>
    [Collection("UnifiedSettingsSerial")]
    public sealed class HostPluginDependencyProtectionTests : IDisposable
    {
        private readonly string _dir;
        private readonly StateJournal _journal;
        private readonly V4RollbackEngine _rollback;
        private readonly FakeServices _services = new();
        private readonly BackgroundClassificationEngine _classifier;
        private readonly UnifiedLifecycleExecutor _executor;

        public HostPluginDependencyProtectionTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"eo_hostdep_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();

            _journal = new StateJournal(Path.Combine(_dir, "journal.json"));
            _rollback = new V4RollbackEngine(Path.Combine(_dir, "tx"));
            var applied = new GlobalAppliedStateManager(Path.Combine(_dir, "applied"));
            _classifier = new BackgroundClassificationEngine(
                AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance, new ServiceDependencyEngine(), applied)
            {
                PluginVendorInventoryOverrideForTests = host => host == CreativeHost.AfterEffects
                    ? new[] { "Acme Optics, Inc." }
                    : Array.Empty<string>()
            };
            _executor = new UnifiedLifecycleExecutor(
                UnifiedDiscoveryAndIdentityEngine.Instance, _classifier, AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance, SafetyKernelAdapter.Instance, _journal,
                new LifecycleAuditLogger(Path.Combine(_dir, "audit.jsonl")),
                new StartupGovernanceLedger(Path.Combine(_dir, "ledger.json")), _rollback, _services, applied)
            {
                LiveScmQueryOverrideForTests = _services.Query
            };
        }

        public void Dispose()
        {
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            try { Directory.Delete(_dir, true); } catch { }
        }

        private static AdaptiveProcessManagerConfig Config() => new()
        {
            IsEnabled = true,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            GracePeriodSeconds = 0
        };

        private static DiscoveredServiceInfo Service(string name, string path, string publisher, ProcRunning running = ProcRunning.Running,
            ProcStartup startup = ProcStartup.Automatic) => new()
        {
            ServiceName = name,
            DisplayName = name,
            BinaryPath = path,
            InstallDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            Publisher = publisher,
            IsSignatureValid = true,
            SignerSubject = publisher,
            RunningState = running,
            StartupType = startup,
            ServiceType = 0x10,
            ControlsAccepted = 0x1
        };

        private static DiscoveredServiceInfo RedGiant(ProcRunning running = ProcRunning.Running, ProcStartup startup = ProcStartup.Automatic) =>
            Service("Red Giant Service", @"C:\Program Files\Red Giant\Services\Red Giant Service.exe", "Red Giant LLC", running, startup);

        private static DiscoveredServiceInfo MaxonHelper() =>
            Service("Maxon Install Helper", @"C:\Program Files\Maxon\Services\InstallHelper.exe", "Maxon Computer GmbH");

        private static DiscoveredServiceInfo Unrelated() =>
            Service("ContosoCloudSync", @"C:\Program Files\Contoso\ContosoSyncService.exe", "Contoso Ltd");

        private static DiscoveredProcessInfo Proc(int pid, string name, string path, string publisher, int parent = 4,
            ProcessLaunchProvenance provenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH) => new()
        {
            Identity = new ProcessStableIdentity(pid, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(pid), name, path, 1, parent, string.Empty),
            Publisher = publisher,
            InstallDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            IsSignedOrHasPublisher = true,
            IsSignatureValid = true,
            LaunchProvenance = provenance
        };

        private static DiscoveredProcessInfo AfterEffects() => Proc(900001, "AfterFX",
            @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe", "Adobe Inc.", provenance: ProcessLaunchProvenance.USER_INITIATED_LAUNCH);

        private static DiscoveredProcessInfo Premiere() => Proc(900002, "Adobe Premiere Pro",
            @"C:\Program Files\Adobe\Adobe Premiere Pro 2025\Adobe Premiere Pro.exe", "Adobe Inc.", provenance: ProcessLaunchProvenance.USER_INITIATED_LAUNCH);

        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot Snapshot(
            IEnumerable<DiscoveredServiceInfo> services, params DiscoveredProcessInfo[] processes) =>
            new(processes, processes.ToDictionary(p => p.Identity.ProcessId), services.ToList(),
                Array.Empty<StartupSourceCandidate>(), DateTime.UtcNow);

        private ServiceClassificationResult Classify(DiscoveredServiceInfo svc, params DiscoveredProcessInfo[] procs) =>
            _classifier.ClassifyService(svc, Snapshot(new[] { svc }, procs), Config(), Array.Empty<DetectedApplicationSession>());

        private ProcessClassificationResult ClassifyProc(DiscoveredProcessInfo proc, params DiscoveredProcessInfo[] others) =>
            _classifier.ClassifyProcess(proc, Snapshot(Array.Empty<DiscoveredServiceInfo>(), others.Append(proc).ToArray()),
                Config(), Array.Empty<DetectedApplicationSession>());

        // 1
        [Fact]
        public void AfterEffectsRunning_RedGiantAndMaxonServicesProtected()
        {
            foreach (var svc in new[] { RedGiant(), MaxonHelper() })
            {
                var result = Classify(svc, AfterEffects());
                Assert.Equal(CandidateLifecycleClass.Active, result.LifecycleClass);
                Assert.False(result.IsEligibleToManage);
                Assert.False(result.SafeToStopRuntime);
                Assert.False(result.SafeToModifyStartup);
            }
        }

        // 2
        [Theory]
        [InlineData("SapphireBackgroundService", @"C:\Program Files\GenArts\rlm\SapphireBackgroundService.exe", "Boris FX, Inc.")]
        [InlineData("NeatBackgroundService", @"C:\Program Files\Neat Video v6\NeatBackgroundService.exe", "ABSoft")]
        [InlineData("VCBackgroundService", @"C:\Program Files\VideoCopilot\VCBackgroundService.exe", "Video Copilot")]
        [InlineData("AcmeBackgroundService", @"C:\Program Files\Acme Optics\AcmeBackgroundService.exe", "Acme Optics")]
        public void AfterEffectsRunning_PluginHelperProcessNotTerminationCandidate(string name, string path, string publisher)
        {
            var helper = Proc(900010, name, path, publisher);

            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, ClassifyProc(helper).LifecycleClass);

            var withHost = ClassifyProc(helper, AfterEffects());
            Assert.Equal(CandidateLifecycleClass.Active, withHost.LifecycleClass);
            Assert.NotNull(_classifier.FindActiveHostDependency(HostDependencySubject.From(helper), new[] { AfterEffects(), helper }));
        }

        // 3
        [Fact]
        public void AfterEffectsRunning_UnrelatedThirdPartyKeepsExistingBehaviour()
        {
            var alone = Classify(Unrelated());
            var withHost = Classify(Unrelated(), AfterEffects());
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, alone.LifecycleClass);
            Assert.Equal(alone.AiServiceState, withHost.AiServiceState);
            Assert.True(withHost.SafeToModifyStartup);

            var helper = Proc(900011, "ContosoBackgroundService", @"C:\Program Files\Contoso\ContosoBackgroundService.exe", "Contoso Ltd");
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, ClassifyProc(helper, AfterEffects()).LifecycleClass);

            // A plugin vendor's updater is not a dependency
            var updater = Proc(900012, "MaxonUpdater", @"C:\Program Files\Maxon\Tools\MaxonUpdater.exe", "Maxon Computer GmbH");
            Assert.Null(_classifier.FindActiveHostDependency(HostDependencySubject.From(updater), new[] { AfterEffects(), updater }));
        }

        // 4 + 5 + 7
        [Fact]
        public void SharedDependency_ProtectedUntilLastHostCloses_ThenStartupStillPreserved()
        {
            foreach (var hosts in new[] { new[] { AfterEffects(), Premiere() }, new[] { AfterEffects() }, new[] { Premiere() } })
                Assert.Equal(CandidateLifecycleClass.Active, Classify(RedGiant(), hosts).LifecycleClass);

            var closed = Classify(RedGiant());
            Assert.Equal(ServiceAiLifecycleState.SAFE_TO_STOP_ONLY, closed.AiServiceState);
            Assert.False(closed.SafeToModifyStartup);
            Assert.Equal(ProcStartup.Automatic, closed.TargetStartupType);

            var stoppedAlready = Classify(RedGiant(ProcRunning.Stopped));
            Assert.False(stoppedAlready.IsEligibleToManage);
        }

        // 6
        [Fact]
        public void DependencyStartingAfterHost_IsProtectedOnNextEvaluation()
        {
            var host = AfterEffects();
            // Helper that starts after the host and serves a plugin directory named on its command line
            var late = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(900020, DateTime.UtcNow, "LateBackgroundService", @"C:\Tools\Late\LateBackgroundService.exe", 1, 4, string.Empty),
                Publisher = "Late Vendor",
                IsSignedOrHasPublisher = true,
                IsSignatureValid = true,
                CommandLine = @"LateBackgroundService.exe --serve ""C:\Program Files\Common Files\OFX\Plugins\Late""",
                LaunchProvenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH
            };
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, ClassifyProc(late).LifecycleClass);
            Assert.Equal(CandidateLifecycleClass.Active, ClassifyProc(late, host).LifecycleClass);

            // Grandchild of the host with no path or vendor evidence at all
            var broker = Proc(900021, "broker", @"C:\Tools\Broker\broker.exe", "Unknown Vendor", parent: host.Identity.ProcessId);
            var child = Proc(900022, "ChildBackgroundService", @"C:\Tools\Child\ChildBackgroundService.exe", "Unknown Vendor", parent: 900021);
            Assert.Equal(CandidateLifecycleClass.Active, ClassifyProc(child, host, broker).LifecycleClass);
        }

        // 8
        [Fact]
        public void UncertainComponentAssociatedWithActiveHost_FailsSafe()
        {
            var svc = Service("FooBridge", @"C:\Program Files\Foo\FooBridge.exe", "Foo Labs");
            var named = new DiscoveredServiceInfo
            {
                ServiceName = svc.ServiceName,
                DisplayName = "Foo Bridge for After Effects",
                BinaryPath = svc.BinaryPath,
                Publisher = svc.Publisher,
                IsSignatureValid = true,
                RunningState = ProcRunning.Running,
                StartupType = ProcStartup.Automatic,
                ServiceType = 0x10,
                ControlsAccepted = 0x1
            };
            Assert.Equal(CandidateLifecycleClass.Active, Classify(named, AfterEffects()).LifecycleClass);
        }

        // 9 + race: host appears between classification and execution
        [Fact]
        public async Task HostStartingBeforeExecution_BlocksStopAndStartupChange()
        {
            _services.Add("Red Giant Service", IfaceStartup.Automatic, running: true);
            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { RedGiant() });
            _executor.LiveHostProbeOverrideForTests = () => new[] { AfterEffects() };

            var summary = await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(0, summary.StoppedServicesCount);
            Assert.Equal(0, _services.Mutations);
            Assert.Equal(IfaceStartup.Automatic, _services.GetStartupType("Red Giant Service"));
        }

        // 7 + 9 + 10
        [Fact]
        public async Task NoHost_RuntimeStopOnly_ThenHostLaunchRestoresThroughRollback()
        {
            _services.Add("Red Giant Service", IfaceStartup.Automatic, running: true);
            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { RedGiant() });

            await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(IfaceStartup.Automatic, _services.GetStartupType("Red Giant Service"));
            Assert.Equal(IfaceRunning.Stopped, _services.GetRunningState("Red Giant Service"));

            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { RedGiant(ProcRunning.Stopped) }, AfterEffects());
            await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(IfaceRunning.Running, _services.GetRunningState("Red Giant Service"));
            Assert.Equal(IfaceStartup.Automatic, _services.GetStartupType("Red Giant Service"));
            Assert.Null(_journal.GetActiveEntryForComponent("Red Giant Service"));
        }

        [Theory]
        [InlineData(IfaceStartup.Disabled, true)]  // left as this engine set it: restored
        [InlineData(IfaceStartup.Manual, false)]   // changed by someone else since: untouched
        public async Task PreviouslyDisabledDependency_RestoredOnlyWhenStateIsStillOurs(IfaceStartup current, bool restored)
        {
            _services.Add("Red Giant Service", current, running: false);
            var entry = _journal.RecordPreModification("svc:Red Giant Service", "Red Giant Service", AppComponentType.WindowsService,
                "Red Giant Service", ProcStartup.Automatic, ProcRunning.Running, ProcStartup.Disabled, ProcRunning.Stopped,
                "StopAndSetDisabled", "earlier pass", OwnershipConfidence.High);
            _journal.RecordPostModification(entry.Id, true);
            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { RedGiant(ProcRunning.Stopped, ProcStartup.Disabled) }, AfterEffects());

            await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(restored ? IfaceStartup.Automatic : current, _services.GetStartupType("Red Giant Service"));
            Assert.Equal(restored ? IfaceRunning.Running : IfaceRunning.Stopped, _services.GetRunningState("Red Giant Service"));
        }

        private sealed class FakeServices : IServiceManager
        {
            private readonly Dictionary<string, (IfaceStartup Startup, bool Running)> _map = new(StringComparer.OrdinalIgnoreCase);
            public int Mutations { get; private set; }

            public void Add(string name, IfaceStartup startup, bool running) => _map[name] = (startup, running);

            public ServiceState? GetService(string serviceName) => null;
            public List<ServiceState> GetAllServices() => new();
            public IfaceStartup GetStartupType(string n) => _map.TryGetValue(n, out var e) ? e.Startup : IfaceStartup.Unknown;
            public IfaceRunning GetRunningState(string n) => !_map.TryGetValue(n, out var e) ? IfaceRunning.Unknown
                : e.Running ? IfaceRunning.Running : IfaceRunning.Stopped;
            public bool SetStartupType(string n, IfaceStartup t) { Mutations++; _map[n] = (t, _map[n].Running); return true; }
            public bool Start(string n) { Mutations++; _map[n] = (_map[n].Startup, true); return true; }
            public bool Stop(string n) { Mutations++; _map[n] = (_map[n].Startup, false); return true; }
            public bool Restart(string n) => Stop(n) && Start(n);

            public (bool, uint, uint, uint, bool, bool, int, ProcRunning, List<string>) Query(string n)
            {
                if (!_map.TryGetValue(n, out var e))
                    return (false, 0, 0, 0, false, false, 0, ProcRunning.Unknown, new List<string>());
                uint start = e.Startup switch { IfaceStartup.Manual => 3u, IfaceStartup.Disabled => 4u, _ => 2u };
                return (true, 0x10, 0x1, start, false, false, 0, e.Running ? ProcRunning.Running : ProcRunning.Stopped, new List<string>());
            }
        }
    }
}
