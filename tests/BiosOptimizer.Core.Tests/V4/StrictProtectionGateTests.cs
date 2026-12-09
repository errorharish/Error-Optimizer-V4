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
    /// Strict application and system protection for the AI Process Killer. Every process (fake PIDs),
    /// service (fake service manager) and startup entry here is mocked; nothing on this machine is touched.
    /// A fake PID that reaches execution counts as "terminated", so a zero count proves it was blocked.
    /// </summary>
    [Collection("UnifiedSettingsSerial")]
    public sealed class StrictProtectionGateTests : IDisposable
    {
        private readonly string _dir;
        private readonly StateJournal _journal;
        private readonly FakeServices _services = new();
        private readonly BackgroundClassificationEngine _classifier;
        private readonly UnifiedLifecycleExecutor _executor;

        public StrictProtectionGateTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"eo_strict_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();

            _journal = new StateJournal(Path.Combine(_dir, "journal.json"));
            var applied = new GlobalAppliedStateManager(Path.Combine(_dir, "applied"));
            _classifier = new BackgroundClassificationEngine(
                AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance, new ServiceDependencyEngine(), applied)
            {
                PluginVendorInventoryOverrideForTests = _ => Array.Empty<string>()
            };
            _executor = new UnifiedLifecycleExecutor(
                UnifiedDiscoveryAndIdentityEngine.Instance, _classifier, AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance, SafetyKernelAdapter.Instance, _journal,
                new LifecycleAuditLogger(Path.Combine(_dir, "audit.jsonl")),
                new StartupGovernanceLedger(Path.Combine(_dir, "ledger.json")),
                new V4RollbackEngine(Path.Combine(_dir, "tx")), _services, applied)
            {
                LiveScmQueryOverrideForTests = _services.Query
            };
        }

        public void Dispose()
        {
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ---- fixtures -------------------------------------------------------------------------

        private static AdaptiveProcessManagerConfig Config() => new()
        {
            IsEnabled = true,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            GracePeriodSeconds = 0
        };

        private static DiscoveredProcessInfo Proc(int pid, string name, string path, string publisher, int parent = 4,
            ProcessLaunchProvenance provenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH, bool signed = true) => new()
        {
            Identity = new ProcessStableIdentity(pid, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(pid % 100000), name, path, 1, parent, string.Empty),
            Publisher = publisher,
            InstallDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            IsSignedOrHasPublisher = signed,
            IsSignatureValid = signed,
            LaunchProvenance = provenance
        };

        private static DiscoveredProcessInfo UserApp(int pid, string name, string path, string publisher) =>
            Proc(pid, name, path, publisher, provenance: ProcessLaunchProvenance.USER_INITIATED_LAUNCH);

        private static DiscoveredServiceInfo Service(string name, string path, string publisher, uint type = 0x10,
            string signer = "") => new()
        {
            ServiceName = name,
            DisplayName = name,
            BinaryPath = path,
            InstallDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            Publisher = publisher,
            IsSignatureValid = publisher.Length > 0 || signer.Length > 0,
            SignerSubject = signer.Length > 0 ? signer : publisher,
            RunningState = ProcRunning.Running,
            StartupType = ProcStartup.Automatic,
            ServiceType = type,
            ControlsAccepted = 0x1
        };

        // A component that is eligible for cleanup when nothing owns it.
        private static DiscoveredProcessInfo Helper(int pid = 910100, int parent = 4) => Proc(pid, "ContosoBackgroundService",
            @"C:\Program Files\Contoso\ContosoBackgroundService.exe", "Contoso Ltd", parent);

        private static DiscoveredServiceInfo ContosoService() =>
            Service("ContosoCloudSync", @"C:\Program Files\Contoso\ContosoSyncService.exe", "Contoso Ltd");

        private static StartupSourceCandidate Startup(string name, string exe, string publisher, bool enabled = true,
            StartupSourceType type = StartupSourceType.RegistryRun, string arguments = "") => new()
        {
            SourceType = type,
            LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
            ValueOrTaskName = name,
            ExecutablePath = exe,
            Publisher = publisher,
            Arguments = arguments,
            OriginalConfiguration = $"\"{exe}\" {arguments}",
            OriginalEnabledState = enabled,
            UserScope = "CurrentUser",
            IsSignatureValid = true
        };

        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot Snapshot(
            IEnumerable<DiscoveredProcessInfo>? processes = null,
            IEnumerable<DiscoveredServiceInfo>? services = null,
            IEnumerable<StartupSourceCandidate>? startup = null)
        {
            var list = (processes ?? Array.Empty<DiscoveredProcessInfo>()).ToList();
            return new(list, list.ToDictionary(p => p.Identity.ProcessId),
                (services ?? Array.Empty<DiscoveredServiceInfo>()).ToList(),
                (startup ?? Array.Empty<StartupSourceCandidate>()).ToList(), DateTime.UtcNow);
        }

        private ProcessClassificationResult ClassifyProc(DiscoveredProcessInfo proc,
            IEnumerable<DiscoveredProcessInfo>? others = null, params StartupSourceCandidate[] startup) =>
            _classifier.ClassifyProcess(proc,
                Snapshot((others ?? Array.Empty<DiscoveredProcessInfo>()).Append(proc), startup: startup),
                Config(), Array.Empty<DetectedApplicationSession>());

        private ServiceClassificationResult ClassifySvc(DiscoveredServiceInfo svc,
            IEnumerable<DiscoveredProcessInfo>? processes = null, params StartupSourceCandidate[] startup) =>
            _classifier.ClassifyService(svc, Snapshot(processes, new[] { svc }, startup),
                Config(), Array.Empty<DetectedApplicationSession>());

        private static void AssertKept(ServiceClassificationResult r)
        {
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, r.LifecycleClass);
            Assert.False(r.IsEligibleToManage);
            Assert.False(r.SafeToStopRuntime);
            Assert.False(r.SafeToModifyStartup);
        }

        // ---- 1-4, 10: running applications and their dependencies ------------------------------

        [Fact]
        public void ManuallyOpenedAfterEffects_AndItsChildrenAndSuite_AreProtected()
        {
            var ae = UserApp(910001, "AfterFX", @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe", "Adobe Inc.");
            Assert.True(ClassifyProc(ae).IsProtected);

            var updater = Proc(910002, "AdobeUpdateService", @"C:\Program Files (x86)\Common Files\Adobe\Adobe Desktop Common\ElevationManager\AdobeUpdateService.exe", "Adobe Inc.");
            Assert.True(ClassifyProc(updater, new[] { ae }).IsProtected);
            AssertKept(ClassifySvc(Service("AdobeUpdateService", updater.Identity.ExecutablePath, "Adobe Inc."), new[] { ae }));
        }

        [Fact]
        public void UserApp_GrandchildAndOwnUpdaterAndOwnService_AreProtected()
        {
            var app = UserApp(910010, "Studio", @"C:\Program Files\Fabrikam\Studio\Studio.exe", "Fabrikam Inc.");
            var broker = Proc(910011, "broker", @"C:\Tools\Broker\broker.exe", "Other Vendor", parent: 910010);
            var grandchild = Helper(910012, parent: 910011);
            var updater = Proc(910013, "FabrikamUpdater", @"C:\Program Files\Fabrikam\Updater\FabrikamUpdater.exe", "Fabrikam Inc.");

            Assert.False(ClassifyProc(grandchild).IsProtected);
            Assert.True(ClassifyProc(grandchild, new[] { app, broker }).IsProtected);
            Assert.False(ClassifyProc(updater).IsProtected);
            Assert.True(ClassifyProc(updater, new[] { app }).IsProtected);
            AssertKept(ClassifySvc(Service("FabrikamBackgroundService", @"C:\ProgramData\Fabrikam\svc\FabrikamBackgroundService.exe", "Fabrikam Inc."), new[] { app }));
        }

        [Fact]
        public void SharedDependency_StaysProtectedWhileAnyConsumerRuns()
        {
            var one = UserApp(910020, "Studio", @"C:\Program Files\Fabrikam\Studio\Studio.exe", "Fabrikam Inc.");
            var two = UserApp(910021, "Designer", @"C:\Program Files\Fabrikam\Designer\Designer.exe", "Fabrikam Inc.");
            var shared = Service("FabrikamShared", @"C:\Program Files\Common Files\Fabrikam\FabrikamShared.exe", "Fabrikam Inc.");

            foreach (var running in new[] { new[] { one, two }, new[] { one }, new[] { two } })
                AssertKept(ClassifySvc(shared, running));
        }

        // ---- 5, 6: Windows Startup --------------------------------------------------------------

        [Fact]
        public void StartupEnabledApplication_ProcessesAndServicesProtected_DisabledEntryDoesNotProtect()
        {
            var helper = Helper();
            var entry = Startup("Contoso", @"C:\Program Files\Contoso\Contoso.exe", "Contoso Ltd");

            Assert.False(ClassifyProc(helper).IsProtected);
            Assert.True(ClassifyProc(helper, null, entry).IsProtected);
            AssertKept(ClassifySvc(ContosoService(), null, entry));

            var disabled = Startup("Contoso", @"C:\Program Files\Contoso\Contoso.exe", "Contoso Ltd", enabled: false);
            Assert.False(ClassifyProc(helper, null, disabled).IsProtected);
        }

        [Theory]
        [InlineData(StartupSourceType.ScheduledTask, @"C:\Program Files\Contoso\ContosoBackgroundService.exe", "")]
        [InlineData(StartupSourceType.RegistryRun, @"C:\Windows\System32\cmd.exe", "/c start ContosoBackgroundService.exe")]
        public void StartupOwnership_RecognisedForTasksAndLaunchers(StartupSourceType type, string exe, string args)
        {
            var entry = Startup("LogonJob", exe, "", type: type, arguments: args);
            Assert.True(ClassifyProc(Helper(), null, entry).IsProtected);
        }

        [Fact]
        public async Task AutomaticPass_NeverModifiesStartupEntries()
        {
            var entry = Startup("GoogleUpdate_eo_test", @"C:\Program Files (x86)\Google\Update\GoogleUpdate.exe", "Google LLC");
            _executor.SnapshotOverrideForTests = () => Snapshot(startup: new[] { entry });

            var summary = await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(0, summary.StartupModifiedCount);
            Assert.True(entry.OriginalEnabledState);
            Assert.DoesNotContain(summary.Messages, m => m.Contains("startup entry", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task StartupOwnershipAppearingBeforeExecution_BlocksKillAndServiceStop()
        {
            _services.Add("ContosoCloudSync", IfaceStartup.Automatic, running: true);
            var entry = Startup("Contoso", @"C:\Program Files\Contoso\Contoso.exe", "Contoso Ltd");
            int captures = 0;
            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { Helper() }, new[] { ContosoService() },
                captures++ == 0 ? null : new[] { entry });
            _executor.LiveHostProbeOverrideForTests = () => Array.Empty<DiscoveredProcessInfo>();

            var summary = await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.True(captures > 1);
            Assert.Equal(0, summary.TerminatedProcessesCount);
            Assert.Equal(0, summary.StoppedServicesCount);
            Assert.Equal(0, _services.Mutations);
        }

        // ---- 7, 8, 9: Windows, hardware vendors, drivers ---------------------------------------

        [Theory]
        [InlineData("DiagTrack", @"C:\Windows\System32\svchost.exe -k utcsvc")]
        [InlineData("SysMain", @"C:\Windows\System32\svchost.exe -k LocalSystemNetworkRestricted")]
        [InlineData("WSearch", @"C:\Windows\System32\SearchIndexer.exe")]
        [InlineData("WpcMonSvc", @"C:\Windows\system32\svchost.exe -k LocalService")]
        [InlineData("MapsBroker", @"C:\Windows\System32\svchost.exe -k NetworkService")]
        public void WindowsServices_AreNeverEligible(string name, string path)
        {
            AssertKept(ClassifySvc(Service(name, path, "Microsoft Corporation", type: 0x20)));
        }

        [Theory]
        [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe")]
        [InlineData(@"C:\Program Files\Windows Media Player\wmpnetwk.exe")]
        public void WindowsFeaturesOutsideWindowsDirectory_ArePartOfWindows(string path)
        {
            var subject = HostDependencySubject.From(Service("AnyName", path, "Microsoft Corporation"));
            var owned = _classifier.FindOwnershipProtection(subject, Snapshot(), Array.Empty<DetectedApplicationSession>());
            Assert.Equal(DeterministicProcessState.WINDOWS_SYSTEM_PROTECTED, owned?.State);
        }

        [Fact]
        public void WindowsProcess_IsProtected() => Assert.True(ClassifyProc(
            Proc(910030, "WindowsBackgroundService", @"C:\Windows\ImmersiveControlPanel\WindowsBackgroundService.exe", "Microsoft Corporation")).IsProtected);

        [Theory]
        [InlineData("Intel Corporation", "")]
        [InlineData("NVIDIA Corporation", "")]
        [InlineData("Advanced Micro Devices, Inc.", "")]
        [InlineData("AMD Inc.", "")]
        [InlineData("Realtek Semiconductor Corp.", "")]
        [InlineData("Logitech, Inc.", "")]
        [InlineData("Component Vendor", "Microsoft Windows Hardware Compatibility Publisher")]
        public void HardwareAndDriverVendors_ProtectedByPublisherOrSigner(string publisher, string signer)
        {
            const string path = @"C:\Program Files\Devices\DeviceBackgroundService.exe";
            AssertKept(ClassifySvc(Service("DeviceBackgroundService", path, publisher, signer: signer)));

            var proc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(910040, DateTime.UtcNow, "DeviceBackgroundService", path, 1, 4, string.Empty),
                Publisher = publisher,
                SignerSubject = signer,
                IsSignedOrHasPublisher = true,
                IsSignatureValid = true,
                LaunchProvenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH
            };
            Assert.True(ClassifyProc(proc).IsProtected);
        }

        [Fact]
        public void DriverServiceTypes_AndVendorFolders_AreProtected()
        {
            AssertKept(ClassifySvc(Service("ContosoFilter", @"C:\Program Files\Contoso\filter.sys", "Contoso Ltd", type: 0x1)));
            AssertKept(ClassifySvc(Service("ToolBackgroundService", @"C:\Program Files\NVIDIA Corporation\Tool\ToolBackgroundService.exe", "Contoso Ltd")));
        }

        // ---- 11: unknown means protected -------------------------------------------------------

        [Fact]
        public void UnverifiableIdentity_IsProtected()
        {
            var unsigned = Proc(910050, "SomeUpdater", @"C:\Tools\Some\SomeUpdater.exe", "", signed: false);
            Assert.True(ClassifyProc(unsigned).IsProtected);
            Assert.True(ClassifyProc(Proc(910051, "SomeUpdater", "", "Some Vendor")).IsProtected);
            AssertKept(ClassifySvc(Service("gupdate", @"C:\Tools\Some\gupdate.exe", "")));
        }

        [Fact]
        public async Task OwnershipProbeFailureAtExecution_BlocksEverything()
        {
            _services.Add("ContosoCloudSync", IfaceStartup.Automatic, running: true);
            int captures = 0;
            _executor.SnapshotOverrideForTests = () => captures++ == 0
                ? Snapshot(new[] { Helper() }, new[] { ContosoService() })
                : throw new InvalidOperationException("probe failed");
            _executor.LiveHostProbeOverrideForTests = () => Array.Empty<DiscoveredProcessInfo>();

            var summary = await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            Assert.Equal(0, summary.TerminatedProcessesCount);
            Assert.Equal(0, _services.Mutations);
        }

        // ---- 12, 13: unrelated background items keep the existing behaviour --------------------

        [Fact]
        public async Task UnrelatedBackgroundItems_StillOptimisedThroughExistingPipeline()
        {
            _services.Add("NorthwindCloudSync", IfaceStartup.Automatic, running: true);
            var app = UserApp(910060, "Studio", @"C:\Program Files\Fabrikam\Studio\Studio.exe", "Fabrikam Inc.");
            var unrelatedStartup = Startup("Tailspin", @"C:\Program Files\Tailspin\Tailspin.exe", "Tailspin Toys");
            var service = Service("NorthwindCloudSync", @"C:\Program Files\Northwind\NorthwindSyncService.exe", "Northwind Traders");
            _executor.SnapshotOverrideForTests = () => Snapshot(new[] { app, Helper() }, new[] { service }, new[] { unrelatedStartup });
            _executor.LiveHostProbeOverrideForTests = () => Array.Empty<DiscoveredProcessInfo>();

            var summary = await _executor.ExecutePipelineAsync(Config(), ignoreSettingsOverride: true);

            // The helper process has a synthetic PID, so the live kill step cannot (and must not) succeed hermetically.
            // The behaviour under test is classification: the unrelated helper is still an eligible unwanted background item.
            Assert.Contains(summary.ProcessResults, r =>
                r.Process.Identity.ProcessName == "ContosoBackgroundService" &&
                r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground && !r.IsProtected);
            Assert.Equal(1, summary.StoppedServicesCount);
            Assert.Equal(IfaceRunning.Stopped, _services.GetRunningState("NorthwindCloudSync"));
            Assert.NotNull(_journal.GetActiveEntryForComponent("NorthwindCloudSync")); // restorable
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
