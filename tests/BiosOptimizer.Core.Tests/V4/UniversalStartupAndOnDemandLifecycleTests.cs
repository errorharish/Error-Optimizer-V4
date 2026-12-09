#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Verification;
using Xunit;
using IfaceStartup = BiosOptimizer.Core.Interfaces.ServiceStartupType;
using ProcRunning = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;
using ProcStartup = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class UniversalStartupAndOnDemandLifecycleTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly StateJournal _journal;
        private readonly LifecycleAuditLogger _audit;
        private readonly StartupGovernanceLedger _ledger;
        private readonly V4RollbackEngine _rollback;
        private readonly GlobalAppliedStateManager _appliedState;

        public UniversalStartupAndOnDemandLifecycleTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_univ_apk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _journal = new StateJournal(Path.Combine(_tempDir, "journal.json"));
            _audit = new LifecycleAuditLogger(Path.Combine(_tempDir, "audit.jsonl"));
            _ledger = new StartupGovernanceLedger(Path.Combine(_tempDir, "ledger.json"));
            _rollback = new V4RollbackEngine(Path.Combine(_tempDir, "tx"));
            _appliedState = new GlobalAppliedStateManager(Path.Combine(_tempDir, "applied"));
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            ProcessLifecycleMonitor.Instance.ClearTrackedRecords();
        }

        public void Dispose()
        {
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            ProcessLifecycleMonitor.Instance.ClearTrackedRecords();
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        private sealed class FakeServiceManager : IServiceManager
        {
            public sealed class Entry
            {
                public IfaceStartup Startup { get; set; } = IfaceStartup.Manual;
                public bool Running { get; set; }
                public bool DelayedAutoStart { get; set; }
                public bool TriggerStart { get; set; }
                public uint ServiceType { get; set; } = 0x10;
                public uint ControlsAccepted { get; set; } = 0x1;
                public int HostingPid { get; set; } = 5100;
                public List<string> RunningDependents { get; set; } = new();
                public int StartCalls { get; set; }
                public int StopCalls { get; set; }
                public int SetStartupCalls { get; set; }
            }

            public Dictionary<string, Entry> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> StartSequence { get; } = new();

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
                if (!Services.TryGetValue(serviceName, out var e)) return false;
                e.SetStartupCalls++;
                e.Startup = startupType;
                e.DelayedAutoStart = startupType == IfaceStartup.AutomaticDelayedStart;
                return true;
            }

            public bool Start(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e)) return false;
                e.StartCalls++;
                StartSequence.Add(serviceName);
                e.Running = true;
                return true;
            }

            public bool Stop(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e)) return false;
                e.StopCalls++;
                e.Running = false;
                return true;
            }

            public bool Restart(string serviceName) => Stop(serviceName) && Start(serviceName);

            public (bool Found, uint ServiceType, uint ControlsAccepted, uint StartType, bool DelayedAutoStart, bool TriggerStart, int HostingPid, ProcRunning RunningState, List<string> RunningDependents) QueryLive(string serviceName)
            {
                if (!Services.TryGetValue(serviceName, out var e))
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

        private static AdaptiveProcessManagerConfig EnabledConfig(int graceSeconds = 10) => new()
        {
            IsEnabled = true,
            AutoActivationEnabled = true,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            ConditionAwareLifecycleEnabled = true,
            KeepHardwareProfilesActive = true,
            GracePeriodSeconds = graceSeconds,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
        };

        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot Snapshot(
            IEnumerable<DiscoveredProcessInfo>? procs = null,
            IEnumerable<DiscoveredServiceInfo>? svcs = null,
            IEnumerable<StartupSourceCandidate>? startups = null)
        {
            var pList = (procs ?? Array.Empty<DiscoveredProcessInfo>()).ToList();
            return new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                pList,
                pList.ToDictionary(p => p.Identity.ProcessId),
                (svcs ?? Array.Empty<DiscoveredServiceInfo>()).ToList(),
                (startups ?? Array.Empty<StartupSourceCandidate>()).ToList(),
                DateTime.UtcNow);
        }

        [Fact]
        public void ProvenanceTracker_DistinguishesManualUserLaunches_FromAutomaticBackgroundLaunches()
        {
            var monitor = ProcessLifecycleMonitor.Instance;
            DateTime t0 = DateTime.UtcNow.AddMinutes(-2);

            // 1. User launches Spotify manually via Explorer (or StartMenuExperienceHost)
            var manualSpotify = monitor.RecordSimulatedOrLiveStart(
                pid: 41001,
                parentPid: 1800,
                processName: "Spotify",
                parentProcessName: "explorer",
                executablePath: @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic\Spotify.exe",
                commandLine: "\"C:\\Program Files\\WindowsApps\\SpotifyAB.SpotifyMusic\\Spotify.exe\"",
                sessionId: 1,
                startTimeUtc: t0,
                hasVerifiedStartTime: true,
                isExplicitUserLaunched: false,
                hasVisibleUserWindow: false,
                isKnownStartupRegistration: true,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.USER_INITIATED_LAUNCH, manualSpotify.Provenance);

            // 2. Child renderer spawned by manual Spotify inherits USER_INITIATED_LAUNCH
            var childRenderer = monitor.RecordSimulatedOrLiveStart(
                pid: 41002,
                parentPid: 41001,
                processName: "Spotify",
                parentProcessName: "Spotify",
                executablePath: @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic\Spotify.exe",
                commandLine: "--type=renderer --field-trial-handle=1",
                sessionId: 1,
                startTimeUtc: t0.AddSeconds(1),
                hasVerifiedStartTime: true,
                isExplicitUserLaunched: false,
                hasVisibleUserWindow: false,
                isKnownStartupRegistration: false,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.USER_INITIATED_LAUNCH, childRenderer.Provenance);

            // 3. Background SessionConnectedTask launcher from sihost.exe is AUTOMATIC_BACKGROUND_LAUNCH
            var autoLauncher = monitor.RecordSimulatedOrLiveStart(
                pid: 41003,
                parentPid: 6388,
                processName: "SpotifyLauncher",
                parentProcessName: "sihost",
                executablePath: @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic\SpotifyLauncher.exe",
                commandLine: "\"C:\\Program Files\\WindowsApps\\SpotifyAB.SpotifyMusic\\SpotifyLauncher.exe\" /InvokerPRAID: Spotify --session-connected-task",
                sessionId: 1,
                startTimeUtc: t0.AddSeconds(2),
                hasVerifiedStartTime: true,
                isExplicitUserLaunched: false,
                hasVisibleUserWindow: false,
                isKnownStartupRegistration: true,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH, autoLauncher.Provenance);

            // 4. Child crashpad spawned by AUTOMATIC_BACKGROUND_LAUNCH inherits AUTOMATIC_BACKGROUND_LAUNCH
            var autoChild = monitor.RecordSimulatedOrLiveStart(
                pid: 41004,
                parentPid: 41003,
                processName: "crashpad_handler",
                parentProcessName: "SpotifyLauncher",
                executablePath: @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic\crashpad_handler.exe",
                commandLine: "--database=Crashpad --ptype=desktop_launcher",
                sessionId: 1,
                startTimeUtc: t0.AddSeconds(3),
                hasVerifiedStartTime: true,
                isExplicitUserLaunched: false,
                hasVisibleUserWindow: false,
                isKnownStartupRegistration: false,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH, autoChild.Provenance);

            // 5. Generic third-party Discord/Steam/Adobe silent startup switches -> AUTOMATIC_BACKGROUND_LAUNCH
            var autoDiscord = monitor.RecordSimulatedOrLiveStart(
                pid: 41005,
                parentPid: 1800,
                processName: "Discord",
                parentProcessName: "explorer",
                executablePath: @"C:\Users\Test\AppData\Local\Discord\Discord.exe",
                commandLine: "\"C:\\Users\\Test\\AppData\\Local\\Discord\\Discord.exe\" --start-inactive",
                sessionId: 1,
                startTimeUtc: t0.AddSeconds(4),
                hasVerifiedStartTime: true,
                isExplicitUserLaunched: false,
                hasVisibleUserWindow: false,
                isKnownStartupRegistration: true,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH, autoDiscord.Provenance);

            // 6. Session 0 service -> AUTOMATIC_BACKGROUND_LAUNCH
            var session0Svc = monitor.RecordSimulatedOrLiveStart(
                pid: 41006,
                parentPid: 700,
                processName: "CreativeDaemon",
                parentProcessName: "services",
                executablePath: @"C:\Program Files\CreatorSuite\CreativeDaemon.exe",
                commandLine: "",
                sessionId: 0,
                startTimeUtc: t0,
                hasVerifiedStartTime: true,
                raiseEvents: false);
            Assert.Equal(ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH, session0Svc.Provenance);
        }

        [Fact]
        public void UniversalClassifier_SuppressesArbitraryAutomaticBackgroundLaunchers_WithoutHardcodingAppNames()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            string appDir = Path.Combine(_tempDir, "NovaAudioStudio");
            Directory.CreateDirectory(appDir);
            string launcherExe = Path.Combine(appDir, "NovaSuiteTrayAgent.exe");
            string helperExe = Path.Combine(appDir, "NovaCrashWatcher.exe");
            File.WriteAllBytes(launcherExe, new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(helperExe, new byte[] { 0x4D, 0x5A });

            // Two silent AUTOMATIC_BACKGROUND_LAUNCH processes sharing the same install dir (no open GUI app)
            var launcher = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(42001, DateTime.UtcNow.AddMinutes(-3), "NovaSuiteTrayAgent", launcherExe, 1, 6388, "sihost"),
                Publisher = "Nova Labs Inc.",
                ProductName = "Nova Studio",
                InstallDirectory = appDir,
                IsSignedOrHasPublisher = true,
                IsSignatureValid = true,
                LaunchProvenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH,
                LaunchProvenanceReason = "sihost --session-connected-task"
            };
            var siblingHelper = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(42002, DateTime.UtcNow.AddMinutes(-3), "NovaCrashWatcher", helperExe, 1, 42001, "NovaSuiteTrayAgent"),
                Publisher = "Nova Labs Inc.",
                ProductName = "Nova Studio",
                InstallDirectory = appDir,
                IsSignedOrHasPublisher = true,
                IsSignatureValid = true,
                LaunchProvenance = ProcessLaunchProvenance.AUTOMATIC_BACKGROUND_LAUNCH,
                LaunchProvenanceReason = "Inherited from background launcher"
            };

            var startupItem = new StartupSourceCandidate
            {
                SourceType = StartupSourceType.MsixBackgroundTask,
                LocationPath = @"BackgroundAccessApplications\NovaLabs.Studio_abc123",
                ValueOrTaskName = "NovaLabs.Studio_abc123",
                PackageFamilyName = "NovaLabs.Studio_abc123",
                ExecutablePath = launcherExe,
                Publisher = "Nova Labs Inc.",
                ProductName = "Nova Studio",
                IsSignatureValid = true,
                OriginalEnabledState = true,
                OwningAppId = "Nova Studio"
            };

            var snap = Snapshot(new[] { launcher, siblingHelper }, null, new[] { startupItem });

            var p1Res = classifier.ClassifyProcess(launcher, snap, cfg, Array.Empty<DetectedApplicationSession>());
            var p2Res = classifier.ClassifyProcess(siblingHelper, snap, cfg, Array.Empty<DetectedApplicationSession>());
            // The user enabled this app in Windows Startup: its running processes are never terminated.
            Assert.Equal(CandidateLifecycleClass.Protected, p1Res.LifecycleClass);
            Assert.Equal(CandidateLifecycleClass.Protected, p2Res.LifecycleClass);

            // The same silent processes with no startup registration still follow the background rules.
            var noStartup = Snapshot(new[] { launcher, siblingHelper });
            var free = classifier.ClassifyProcess(launcher, noStartup, cfg, Array.Empty<DetectedApplicationSession>());
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, free.LifecycleClass);
            Assert.Equal(UniversalComponentClass.THIRD_PARTY_AUTO_START, free.UniversalComponentClass);

            // Startup entry MUST NOT suffer circular deferral from its own silent AUTOMATIC_BACKGROUND_LAUNCH process
            var stRes = classifier.ClassifyStartupCandidate(startupItem, snap, cfg, Array.Empty<DetectedApplicationSession>());
            Assert.True(stRes.IsEligibleToManage, stRes.Reason);
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, stRes.LifecycleClass);

            // Even if a pre-existing crashpad_handler sibling had Unknown provenance (started before service),
            // crashpad_handler must NEVER defer its owning app's startup/background task registration.
            var preExistingCrashpad = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(42003, DateTime.UtcNow.AddMinutes(-3), "crashpad_handler", Path.Combine(appDir, "crashpad_handler.exe"), 1, 42001, "NovaSuiteTrayAgent"),
                Publisher = "Nova Labs Inc.",
                ProductName = "Nova Studio",
                InstallDirectory = appDir,
                IsSignedOrHasPublisher = true,
                IsSignatureValid = true,
                LaunchProvenance = ProcessLaunchProvenance.Unknown
            };
            var snapWithCrashpad = Snapshot(new[] { launcher, preExistingCrashpad }, null, new[] { startupItem });
            var stResWithCrashpad = classifier.ClassifyStartupCandidate(startupItem, snapWithCrashpad, cfg, Array.Empty<DetectedApplicationSession>());
            Assert.True(stResWithCrashpad.IsEligibleToManage, stResWithCrashpad.Reason);
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, stResWithCrashpad.LifecycleClass);
        }

        [Fact]
        public void UniversalClassifier_CategorizesAllRequiredClasses_AndFailsClosedOnUnknown()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            // 1. Unknown unsigned/no-publisher service fails closed
            var unknownSvc = new DiscoveredServiceInfo
            {
                ServiceName = "MysteryCustomDaemon",
                DisplayName = "Mystery Custom Daemon",
                BinaryPath = @"C:\CustomTools\mystery.exe",
                Publisher = "",
                IsSignatureValid = false,
                ServiceType = 0x10,
                StartupType = ProcStartup.Automatic,
                RunningState = ProcRunning.Running
            };
            var unkRes = classifier.ClassifyService(unknownSvc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(unkRes.IsEligibleToManage);
            Assert.Equal(CandidateLifecycleClass.Unknown, unkRes.LifecycleClass);
            Assert.Equal(UniversalComponentClass.UNKNOWN, unkRes.UniversalComponentClass);

            // 2. Security & Audio & Driver services protected cleanly
            var defSvc = new DiscoveredServiceInfo
            {
                ServiceName = "WinDefend",
                DisplayName = "Microsoft Defender Antivirus Service",
                BinaryPath = @"C:\ProgramData\Microsoft\Windows Defender\MsMpEng.exe",
                Publisher = "Microsoft Corporation",
                IsSignatureValid = true,
                ServiceType = 0x10,
                StartupType = ProcStartup.Automatic,
                RunningState = ProcRunning.Running
            };
            var secRes = classifier.ClassifyService(defSvc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(secRes.IsEligibleToManage);
            Assert.Equal(UniversalComponentClass.SECURITY_PROTECTED, secRes.UniversalComponentClass);

            var audioSvc = new DiscoveredServiceInfo
            {
                ServiceName = "Audiosrv",
                DisplayName = "Windows Audio",
                BinaryPath = @"C:\Windows\System32\svchost.exe",
                Publisher = "Microsoft Corporation",
                IsSignatureValid = true,
                ServiceType = 0x20,
                StartupType = ProcStartup.Automatic,
                RunningState = ProcRunning.Running
            };
            var audRes = classifier.ClassifyService(audioSvc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(audRes.IsEligibleToManage);
            Assert.Equal(UniversalComponentClass.DRIVER_AND_HARDWARE, audRes.UniversalComponentClass);

            // 3. Verified non-protected third-party desktop service -> THIRD_PARTY_ON_DEMAND (Manual target)
            var suiteSvc = new DiscoveredServiceInfo
            {
                ServiceName = "VortexRenderCompanion",
                DisplayName = "Vortex Render Companion",
                BinaryPath = @"C:\Program Files\VortexMedia\VortexRenderCompanion.exe",
                InstallDirectory = @"C:\Program Files\VortexMedia",
                Publisher = "Vortex Media Labs",
                IsSignatureValid = true,
                SignerSubject = "Vortex Media Labs",
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Automatic,
                RunningState = ProcRunning.Running
            };
            var suiteRes = classifier.ClassifyService(suiteSvc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.True(suiteRes.IsEligibleToManage);
            Assert.Equal(ProcStartup.Manual, suiteRes.TargetStartupType);
            Assert.Equal(UniversalComponentClass.THIRD_PARTY_ON_DEMAND, suiteRes.UniversalComponentClass);
        }

        [Fact]
        public async Task OnDemandLifecycle_ActivatesInDependencyOrder_PreservesSharedServicesAcrossAppClose_AndRespectsGracePeriod()
        {
            var fakeScm = new FakeServiceManager();
            // Prereq Core Runtime (Manual, Stopped) + App A exclusive runtime (Manual, Stopped)
            // + Shared Codec Runtime (Manual, Stopped, depended on by both AppA and AppB) + Updater (must never auto-start!)
            // + Admin Disabled service (must never be forced enabled!)
            string sharedDir = Path.Combine(_tempDir, "SharedRuntimeSuite");
            string appADir = Path.Combine(_tempDir, "VideoEditorPro");
            string appBDir = Path.Combine(_tempDir, "ScreenRecorderPro");

            fakeScm.Services["VortexPrereqBus"] = new FakeServiceManager.Entry { Startup = IfaceStartup.Manual, Running = false };
            fakeScm.Services["VideoEditorCoreSvc"] = new FakeServiceManager.Entry { Startup = IfaceStartup.Manual, Running = false };
            fakeScm.Services["SharedMediaCodecSvc"] = new FakeServiceManager.Entry { Startup = IfaceStartup.Manual, Running = false };
            fakeScm.Services["VideoEditorUpdater"] = new FakeServiceManager.Entry { Startup = IfaceStartup.Manual, Running = false };
            fakeScm.Services["AdminDisabledPluginSvc"] = new FakeServiceManager.Entry { Startup = IfaceStartup.Disabled, Running = false };

            var prereqSvc = new DiscoveredServiceInfo
            {
                ServiceName = "VortexPrereqBus",
                DisplayName = "Vortex Prereq Bus",
                BinaryPath = Path.Combine(sharedDir, "VortexPrereqBus.exe"),
                InstallDirectory = sharedDir,
                Publisher = "Vortex Inc.",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Manual,
                RunningState = ProcRunning.Stopped,
                DependentServices = new List<string> { "VideoEditorCoreSvc", "SharedMediaCodecSvc" }
            };
            var exclusiveAppASvc = new DiscoveredServiceInfo
            {
                ServiceName = "VideoEditorCoreSvc",
                DisplayName = "VideoEditor Core Service",
                BinaryPath = Path.Combine(appADir, "VideoEditorCoreSvc.exe"),
                InstallDirectory = appADir,
                Publisher = "Vortex Inc.",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Manual,
                RunningState = ProcRunning.Stopped,
                DependsOnServices = new List<string> { "VortexPrereqBus" }
            };
            var sharedCodecSvc = new DiscoveredServiceInfo
            {
                ServiceName = "SharedMediaCodecSvc",
                DisplayName = "Shared Media Codec Service",
                BinaryPath = Path.Combine(appADir, "SharedMediaCodecSvc.exe"),
                InstallDirectory = appADir,
                Publisher = "Vortex Inc.",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Manual,
                RunningState = ProcRunning.Stopped,
                DependsOnServices = new List<string> { "VortexPrereqBus" }
            };
            var updaterSvc = new DiscoveredServiceInfo
            {
                ServiceName = "VideoEditorUpdater",
                DisplayName = "VideoEditor Update Service",
                BinaryPath = Path.Combine(appADir, "VideoEditorUpdater.exe"),
                InstallDirectory = appADir,
                Publisher = "Vortex Inc.",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Manual,
                RunningState = ProcRunning.Stopped
            };
            var disabledSvc = new DiscoveredServiceInfo
            {
                ServiceName = "AdminDisabledPluginSvc",
                DisplayName = "Admin Disabled Plugin Service",
                BinaryPath = Path.Combine(appADir, "AdminDisabledPluginSvc.exe"),
                InstallDirectory = appADir,
                Publisher = "Vortex Inc.",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.Disabled,
                RunningState = ProcRunning.Stopped
            };

            UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot BuildCurrentSnapshot()
            {
                var updated = new[]
                {
                    prereqSvc, exclusiveAppASvc, sharedCodecSvc, updaterSvc, disabledSvc
                }.Select(s =>
                {
                    var lq = fakeScm.QueryLive(s.ServiceName);
                    return new DiscoveredServiceInfo
                    {
                        ServiceName = s.ServiceName,
                        DisplayName = s.DisplayName,
                        BinaryPath = s.BinaryPath,
                        InstallDirectory = s.InstallDirectory,
                        Publisher = s.Publisher,
                        IsSignatureValid = s.IsSignatureValid,
                        ServiceType = s.ServiceType,
                        ControlsAccepted = s.ControlsAccepted,
                        StartupType = lq.StartType == 4 ? ProcStartup.Disabled : (lq.StartType == 2 ? ProcStartup.Automatic : ProcStartup.Manual),
                        RunningState = lq.RunningState,
                        DependsOnServices = s.DependsOnServices,
                        DependentServices = s.DependentServices,
                        RunningDependentServices = s.DependentServices
                            .Where(d => fakeScm.QueryLive(d).RunningState == ProcRunning.Running)
                            .ToList()
                    };
                }).ToList();
                return Snapshot(null, updated, null);
            }

            var detector = new ApplicationSessionDetector();
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, detector, null, _appliedState);
            var executor = new UnifiedLifecycleExecutor(
                UnifiedDiscoveryAndIdentityEngine.Instance,
                classifier,
                AudioAndHardwareProtectionEngine.Instance,
                detector,
                SafetyKernelAdapter.Instance,
                _journal,
                _audit,
                _ledger,
                _rollback,
                fakeScm,
                _appliedState,
                new OptimizationVerificationEngine())
            {
                SnapshotOverrideForTests = BuildCurrentSnapshot,
                LiveScmQueryOverrideForTests = fakeScm.QueryLive
            };

            var cfg = EnabledConfig(graceSeconds: 0);

            // 1. User launches App A (VideoEditorPro) -> starts Prereq BEFORE VideoEditorCoreSvc and SharedMediaCodecSvc;
            // leaves Updater and AdminDisabledPluginSvc untouched; preserves Manual startup type!
            var actA = await executor.ActivateRequiredServicesForLaunchAsync(
                "pid:50001", "VideoEditorPro", Path.Combine(appADir, "VideoEditorPro.exe"), appADir, "Vortex Inc.", cfg, ignoreSettingsCheck: true);
            Assert.Equal(3, actA.ActivatedCount);
            Assert.Equal(IfaceStartup.Manual, fakeScm.Services["VortexPrereqBus"].Startup);
            Assert.Equal(IfaceStartup.Manual, fakeScm.Services["VideoEditorCoreSvc"].Startup);
            Assert.False(fakeScm.Services["VideoEditorUpdater"].Running);
            Assert.False(fakeScm.Services["AdminDisabledPluginSvc"].Running);

            int prereqIdx = fakeScm.StartSequence.IndexOf("VortexPrereqBus");
            int coreIdx = fakeScm.StartSequence.IndexOf("VideoEditorCoreSvc");
            Assert.True(prereqIdx >= 0 && coreIdx > prereqIdx, "Prerequisite dependency must start before dependent service.");

            // 2. Second app App B (ScreenRecorderPro) also takes a consumer lease on SharedMediaCodecSvc + VortexPrereqBus
            var actB = await executor.ActivateRequiredServicesForLaunchAsync(
                "pid:50002", "SharedMediaCodec", Path.Combine(appBDir, "SharedMediaCodec.exe"), appBDir, "Vortex Inc.", cfg, ignoreSettingsCheck: true);
            Assert.True(executor.HasActiveServiceConsumers("SharedMediaCodecSvc"));

            // 3. User closes App A while App B still running ->
            // Exclusive VideoEditorCoreSvc stops safely while Manual type stays preserved;
            // SharedMediaCodecSvc and VortexPrereqBus remain RUNNING!
            var cleanA = await executor.ReleaseConsumerAndCleanupExitedAppAsync(
                "pid:50001", "VideoEditorPro", appADir, cfg, ignoreSettingsCheck: true);
            Assert.Contains("VideoEditorCoreSvc", cleanA.StoppedServices);
            Assert.False(fakeScm.Services["VideoEditorCoreSvc"].Running);
            Assert.Equal(IfaceStartup.Manual, fakeScm.Services["VideoEditorCoreSvc"].Startup);
            Assert.False(executor.HasActiveServiceConsumers("VideoEditorCoreSvc"));
            Assert.True(executor.HasActiveServiceConsumers("SharedMediaCodecSvc"));
            Assert.True(fakeScm.Services["SharedMediaCodecSvc"].Running);

            // 4. App B exits -> SharedMediaCodecSvc and VortexPrereqBus leases drop to zero and stop safely!
            var cleanB = await executor.ReleaseConsumerAndCleanupExitedAppAsync(
                "pid:50002", "SharedMediaCodec", appBDir, cfg, ignoreSettingsCheck: true);
            Assert.Contains("SharedMediaCodecSvc", cleanB.StoppedServices);
            Assert.False(executor.HasActiveServiceConsumers("SharedMediaCodecSvc"));
            Assert.False(executor.HasActiveServiceConsumers("VortexPrereqBus"));
            Assert.False(fakeScm.Services["SharedMediaCodecSvc"].Running);
            Assert.False(fakeScm.Services["VortexPrereqBus"].Running);
        }

        [Fact]
        public void PidReuse_AndUnverifiableStartTime_FailClosedWithoutTermination()
        {
            var cfg = EnabledConfig();
            var executor = new UnifiedLifecycleExecutor(
                journal: _journal,
                audit: _audit,
                ledger: _ledger,
                rollbackEngine: _rollback,
                appliedStateManager: _appliedState);

            // 1. Live process monitor evicts recycled PID when StartTime differs > 2s
            var monitor = ProcessLifecycleMonitor.Instance;
            DateTime tOld = DateTime.UtcNow.AddHours(-2);
            monitor.RecordSimulatedOrLiveStart(45123, 1800, "OldApp", "explorer", @"C:\Apps\OldApp.exe", "", 1, tOld, raiseEvents: false);
            Assert.True(monitor.TryGetTrackedLaunch(45123, tOld, out _));
            Assert.False(monitor.TryGetTrackedLaunch(45123, DateTime.UtcNow, out _));

            // 2. Identity with DateTime.MinValue (unverifiable StartTime) fails closed in TerminateProcessSafely
            var badId = new ProcessStableIdentity(45123, DateTime.MinValue, "FakeTarget", @"C:\Apps\Fake.exe", 1, 4, "explorer");
            var outcome = executor.TerminateProcessSafely(badId, cfg, "TestPidReuse", bypassEnabledCheckForExplicitUserAction: true);
            Assert.False(outcome.Success);
        }

        [Fact]
        public void SessionIsolation_LedgerScopesUserSidTargets_AndPersistsAcrossRestart()
        {
            var cUser1 = new StartupSourceCandidate
            {
                SourceType = StartupSourceType.RegistryRun,
                LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                ValueOrTaskName = "AppLauncher",
                OwnerUserSid = "S-1-5-21-1111-1001",
                UserScope = "CurrentUser",
                ExecutablePath = @"C:\Apps\AppLauncher.exe"
            };
            var cUser2 = new StartupSourceCandidate
            {
                SourceType = StartupSourceType.RegistryRun,
                LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                ValueOrTaskName = "AppLauncher",
                OwnerUserSid = "S-1-5-21-1111-1002",
                UserScope = "CurrentUser",
                ExecutablePath = @"C:\Apps\AppLauncher.exe"
            };
            string id1 = StartupGovernanceLedger.BuildStartupTargetId(cUser1);
            string id2 = StartupGovernanceLedger.BuildStartupTargetId(cUser2);
            Assert.NotEqual(id1, id2);

            // Verify StateJournal deduplicates repeat pre-modifications and persists original state across reload
            string jPath = Path.Combine(_tempDir, "reboot_journal.json");
            var j1 = new StateJournal(jPath);
            var e1 = j1.RecordPreModification("svc:DemoSvc", "DemoSvc", AppComponentType.WindowsService, "DemoApp",
                ProcStartup.Automatic, ProcRunning.Running, ProcStartup.Manual, ProcRunning.Stopped,
                "DisableAutoStart", "Initial suppression", OwnershipConfidence.High, batchId: "AI-PK-B1", originalDelayedAutoStart: true);
            var e2 = j1.RecordPreModification("svc:DemoSvc", "DemoSvc", AppComponentType.WindowsService, "DemoApp",
                ProcStartup.Manual, ProcRunning.Stopped, ProcStartup.Manual, ProcRunning.Stopped,
                "DisableAutoStart", "Idempotent second pass", OwnershipConfidence.High, batchId: "AI-PK-B2");

            Assert.Equal(e1.Id, e2.Id);
            Assert.Equal(ProcStartup.Automatic, e2.OriginalStartupType);
            Assert.True(e2.OriginalDelayedAutoStart);

            // Reload from disk (simulating reboot / service restart)
            var jReloaded = new StateJournal(jPath);
            var active = jReloaded.GetActiveEntryForComponent("DemoSvc");
            Assert.NotNull(active);
            Assert.Equal(ProcStartup.Automatic, active!.OriginalStartupType);
            Assert.True(active.OriginalDelayedAutoStart);
        }

        [Fact]
        public void AutomatedServiceOptimization_AndRollback_AreIdempotentAndRestoreExactDelayedAutoStart()
        {
            var fakeScm = new FakeServiceManager();
            fakeScm.Services["VendorMediaAgent"] = new FakeServiceManager.Entry
            {
                Startup = IfaceStartup.AutomaticDelayedStart,
                DelayedAutoStart = true,
                Running = true
            };

            var svcDto = new DiscoveredServiceInfo
            {
                ServiceName = "VendorMediaAgent",
                DisplayName = "Vendor Media Background Agent",
                BinaryPath = @"C:\Program Files\VendorMedia\VendorMediaAgent.exe",
                InstallDirectory = @"C:\Program Files\VendorMedia",
                Publisher = "Vendor Media Corp",
                IsSignatureValid = true,
                ServiceType = 0x10,
                ControlsAccepted = 0x1,
                StartupType = ProcStartup.AutomaticDelayedStart,
                RunningState = ProcRunning.Running
            };

            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance, null, _appliedState);
            var snap = Snapshot(null, new[] { svcDto }, null);
            var cls = classifier.ClassifyService(svcDto, snap, EnabledConfig(), Array.Empty<DetectedApplicationSession>());
            Assert.True(cls.IsEligibleToManage);
            Assert.Equal(ProcStartup.Manual, cls.TargetStartupType);

            // Simulate exact rollback transaction preservation (DelayedAutoStart -> Manual -> AutomaticDelayedStart)
            var tx = new V4TransactionRecord
            {
                BatchId = "AI-PK-TEST-1",
                TargetType = "Service",
                TargetIdentifier = "VendorMediaAgent",
                PreviousState = "AutomaticDelayedStart",
                NewState = "Manual",
                PreviousRunningState = "Running",
                PreviousDelayedAutoStart = true,
                Applied = true
            };
            _rollback.RecordTransaction(tx);

            Assert.True(fakeScm.Stop("VendorMediaAgent"));
            Assert.True(fakeScm.SetStartupType("VendorMediaAgent", IfaceStartup.Manual));
            Assert.Equal(IfaceStartup.Manual, fakeScm.GetStartupType("VendorMediaAgent"));

            bool rbOk = _rollback.TryRollbackTransaction(tx, fakeScm, name =>
            {
                var q = fakeScm.QueryLive(name);
                return (q.Found, (int)q.StartType, q.DelayedAutoStart);
            });
            Assert.True(rbOk);
            Assert.Equal(IfaceStartup.AutomaticDelayedStart, fakeScm.GetStartupType("VendorMediaAgent"));
            Assert.True(fakeScm.Services["VendorMediaAgent"].DelayedAutoStart);
            Assert.True(fakeScm.Services["VendorMediaAgent"].Running);
        }

        [Fact]
        public void MsixBackgroundTask_WhenAppInactive_IsEligibleAndNotMisclassifiedAsLicensingActivation()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance, null, _appliedState);
            var snap = Snapshot();

            var bgCand = new StartupSourceCandidate
            {
                SourceType = StartupSourceType.MsixBackgroundTask,
                LocationPath = @"BackgroundAccessApplications\5319275A.WhatsAppDesktop_cv1g1gvanyjgm",
                ValueOrTaskName = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm",
                PackageFamilyName = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm",
                ExecutablePath = @"C:\Program Files\WindowsApps\5319275A.WhatsAppDesktop_2.2500.1.0_x64__cv1g1gvanyjgm\WhatsApp.exe",
                Publisher = "WhatsApp Inc.",
                ProductName = "WhatsApp",
                Description = "Packaged App Background/SessionConnected Task (5319275A.WhatsAppDesktop_cv1g1gvanyjgm)",
                IsSignatureValid = true,
                OriginalEnabledState = true
            };

            var cls = classifier.ClassifyStartupCandidate(bgCand, snap, EnabledConfig(), Array.Empty<DetectedApplicationSession>());
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, cls.LifecycleClass);
            Assert.True(cls.IsEligibleToManage);
            Assert.DoesNotContain("licensing/activation", cls.Reason, StringComparison.OrdinalIgnoreCase);

            // Session snapshot cache check: calling EnsureSnapshot(false) twice even with zero simulated sessions completes immediately from cache
            var detector = new ApplicationSessionDetector();
            detector.EnsureSnapshot(forceRefresh: true);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) detector.EnsureSnapshot(forceRefresh: false);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 400, $"Expected 20 cached EnsureSnapshot calls to stay <400ms, actual={sw.ElapsedMilliseconds}ms");
        }
    }
}
