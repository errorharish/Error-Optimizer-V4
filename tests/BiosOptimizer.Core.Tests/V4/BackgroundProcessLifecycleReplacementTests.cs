#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public sealed class BackgroundProcessLifecycleReplacementTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly StateJournal _tempJournal;
        private readonly LifecycleAuditLogger _tempAudit;

        public BackgroundProcessLifecycleReplacementTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_bg_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _tempJournal = new StateJournal(Path.Combine(_tempDir, "journal.json"));
            _tempAudit = new LifecycleAuditLogger(Path.Combine(_tempDir, "audit.jsonl"));
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
        }

        public void Dispose()
        {
            ApplicationSessionDetector.Instance.ClearSimulatedSessions();
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        private static DiscoveredProcessInfo MakeProcess(
            int pid,
            string name,
            string path,
            string publisher = "",
            string description = "",
            int sessionId = 1,
            int parentPid = 100,
            string? hostedService = null,
            uint serviceType = 0)
        {
            return new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(pid, DateTime.UtcNow.AddMinutes(-5), name, path, sessionId, parentPid, "explorer"),
                Publisher = publisher,
                FileDescription = description,
                ProductName = description,
                InstallDirectory = Path.GetDirectoryName(path) ?? string.Empty,
                IsSignedOrHasPublisher = !string.IsNullOrWhiteSpace(publisher),
                HostedServiceName = hostedService,
                HostedServiceType = serviceType
            };
        }

        private static UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot EmptySnapshot(params DiscoveredProcessInfo[] procs)
        {
            return new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                procs,
                procs.ToDictionary(p => p.Identity.ProcessId),
                Array.Empty<DiscoveredServiceInfo>(),
                Array.Empty<StartupSourceCandidate>(),
                DateTime.UtcNow);
        }

        #region Simulated Unit Tests — Non-Bypassable Audio, Hardware, Driver, Security & Core Protection

        [Theory]
        [InlineData("Audiosrv", "Windows Audio", @"C:\Windows\System32\svchost.exe", "Microsoft Corporation")]
        [InlineData("AudioEndpointBuilder", "Windows Audio Endpoint Builder", @"C:\Windows\System32\svchost.exe", "Microsoft Corporation")]
        [InlineData("MMCSS", "Multimedia Class Scheduler", @"C:\Windows\System32\svchost.exe", "Microsoft Corporation")]
        [InlineData("RtkAudioUniversalService", "Realtek Audio Universal Service", @"C:\Windows\System32\DriverStore\FileRepository\realtek\RtkAudUService64.exe", "Realtek Semiconductor Corp.")]
        [InlineData("RtkAudioService", "Realtek Audio Effects Component", @"C:\Program Files\Realtek\Audio\RtkAudioService.exe", "Realtek Semiconductor")]
        [InlineData("IntcAudioBus", "Intel(R) Smart Sound Technology BUS", @"C:\Windows\System32\drivers\IntcAudioBus.sys", "Intel Corporation")]
        [InlineData("IntcOED", "Intel(R) Smart Sound Technology OED", @"C:\Windows\System32\drivers\IntcOED.sys", "Intel Corporation")]
        [InlineData("IntelAudioService", "Intel Audio Service", @"C:\Windows\System32\DriverStore\FileRepository\intc\IntelAudioService.exe", "Intel Corporation")]
        [InlineData("NahimicService", "Nahimic service", @"C:\Windows\System32\NahimicService.exe", "A-Volute")]
        [InlineData("Nahimic3Svc", "Nahimic APO Mirroring Service", @"C:\Program Files\Nahimic\Nahimic3Svc.exe", "A-Volute")]
        [InlineData("RazerAudioService", "Razer Audio Service", @"C:\Program Files\Razer\Audio\RazerAudioService.exe", "Razer Inc.")]
        [InlineData("THXSpatial", "THX Spatial USB Headset Audio", @"C:\Program Files\Razer\THXSpatial\THXSpatial.exe", "THX Ltd.")]
        [InlineData("WinDefend", "Microsoft Defender Antivirus Service", @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe", "Microsoft Corporation")]
        [InlineData("RpcSs", "Remote Procedure Call (RPC)", @"C:\Windows\System32\svchost.exe", "Microsoft Corporation")]
        [InlineData("NvDisplay.ContainerLocalSystem", "NVIDIA Display Container LS", @"C:\Windows\System32\DriverStore\FileRepository\nv\Display.NvContainer\NVDisplay.Container.exe", "NVIDIA Corporation")]
        public void ProtectedAudioDriverAndCoreServices_AreNeverManageable(
            string svcName, string displayName, string binaryPath, string publisher)
        {
            var prot = AudioAndHardwareProtectionEngine.Instance;
            var svc = new DiscoveredServiceInfo
            {
                ServiceName = svcName,
                DisplayName = displayName,
                BinaryPath = binaryPath,
                Publisher = publisher,
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic,
                ControlsAccepted = 0x1,
                ServiceType = 0x10
            };

            var verdict = prot.EvaluateService(svc.ServiceName, svc.DisplayName, svc.BinaryPath, string.Empty, svc.Publisher, svc.ServiceType);
            Assert.True(verdict.IsProtected, $"Expected service '{svcName}' to be unconditionally protected, got: {verdict.Reason}");

            var cls = new BackgroundClassificationEngine(prot, ApplicationSessionDetector.Instance)
                .ClassifyService(svc, EmptySnapshot(), new AdaptiveProcessManagerConfig { AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS });
            Assert.Equal(CandidateLifecycleClass.Protected, cls.LifecycleClass);
            Assert.False(cls.IsEligibleToManage);
        }

        [Fact]
        public void ServiceWithAudioDependent_IsProtectedByDependencyAnalysis()
        {
            var prot = AudioAndHardwareProtectionEngine.Instance;
            var verdict = prot.EvaluateService(
                serviceName: "CustomAudioHelperHost",
                displayName: "Generic Helper Host",
                binaryPath: @"C:\Program Files\VendorX\HelperHost.exe",
                dependentServices: new[] { "Audiosrv" });

            Assert.True(verdict.IsProtected);
            Assert.Equal(ProtectionCategory.AudioInfrastructure, verdict.Category);
        }

        [Theory]
        [InlineData("audiodg", @"C:\Windows\System32\audiodg.exe", "Microsoft Corporation", "Windows Audio Device Graph Isolation")]
        [InlineData("RtkAudUService64", @"C:\Windows\System32\DriverStore\FileRepository\realtek\RtkAudUService64.exe", "Realtek Semiconductor Corp.", "Realtek HD Audio Universal Service")]
        [InlineData("RAVCpl64", @"C:\Program Files\Realtek\Audio\HDA\RAVCpl64.exe", "Realtek Semiconductor", "Realtek HD Audio Manager")]
        [InlineData("Nahimic3", @"C:\Program Files\Nahimic\Nahimic3.exe", "A-Volute", "Nahimic APO Surround Engine")]
        [InlineData("IntcDMicHelper", @"C:\Program Files\Intel\SST\IntcDMicHelper.exe", "Intel Corporation", "Intel Smart Sound Microphone Service")]
        [InlineData("RzSynapseAudio", @"C:\Program Files\Razer\Synapse3\Audio\RzSynapseAudio.exe", "Razer Inc.", "Razer Audio Headset Processor")]
        [InlineData("nvcontainer", @"C:\Program Files\NVIDIA Corporation\NvContainer\nvcontainer.exe", "NVIDIA Corporation", "NVIDIA Container")]
        [InlineData("igfxEM", @"C:\Windows\System32\DriverStore\FileRepository\igfx\igfxEM.exe", "Intel Corporation", "igfxEM Module")]
        [InlineData("MsMpEng", @"C:\ProgramData\Microsoft\Windows Defender\MsMpEng.exe", "Microsoft Corporation", "Antimalware Service Executable")]
        [InlineData("csrss", @"C:\Windows\System32\csrss.exe", "Microsoft Corporation", "Client Server Runtime Process")]
        [InlineData("UnknownUsbMicEffectSvc", @"C:\Custom\Vendor\UnknownUsbMicEffectSvc.exe", "", "USB Microphone Audio Effect")]
        public void ProtectedAudioDriverAndAmbiguousAudioProcesses_AreAlwaysProtected(
            string procName, string path, string publisher, string desc)
        {
            var proc = MakeProcess(99100, procName, path, publisher, desc, sessionId: 1);
            var cls = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance)
                .ClassifyProcess(proc, EmptySnapshot(proc), new AdaptiveProcessManagerConfig { AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS });

            Assert.Equal(CandidateLifecycleClass.Protected, cls.LifecycleClass);
            Assert.True(cls.IsProtected);
        }

        [Fact]
        public void MinimizedSystemTrayAndChildProcesses_ArePreservedAsActive()
        {
            var detector = ApplicationSessionDetector.Instance;
            int discordMainPid = 88001;
            int discordChildRendererPid = 88002;
            int traySpotifyPid = 88003;
            int bgChromePid = 88004;
            int chromeGpuPid = 88005;
            int bgFirefoxPid = 88006;

            detector.RegisterSimulatedSession(discordMainPid, "Discord", @"C:\Users\test\AppData\Local\Discord\app-1.0\Discord.exe",
                ApplicationPresenceKind.MinimizedWindow, new[] { discordChildRendererPid });
            detector.RegisterSimulatedSession(traySpotifyPid, "Spotify", @"C:\Users\test\AppData\Roaming\Spotify\Spotify.exe",
                ApplicationPresenceKind.SystemTray);
            detector.RegisterSimulatedSession(bgChromePid, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                ApplicationPresenceKind.HiddenAppWindow, new[] { chromeGpuPid });
            detector.RegisterSimulatedSession(bgFirefoxPid, "firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe",
                ApplicationPresenceKind.MinimizedWindow);

            var mainProc = MakeProcess(discordMainPid, "Discord", @"C:\Users\test\AppData\Local\Discord\app-1.0\Discord.exe", "Discord Inc.");
            var childProc = MakeProcess(discordChildRendererPid, "DiscordUpdate", @"C:\Users\test\AppData\Local\Discord\app-1.0\DiscordUpdate.exe", "Discord Inc.", "Updater child", parentPid: discordMainPid);
            var trayProc = MakeProcess(traySpotifyPid, "Spotify", @"C:\Users\test\AppData\Roaming\Spotify\Spotify.exe", "Spotify AB");
            var chromeProc = MakeProcess(bgChromePid, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google LLC");
            var chromeGpuProc = MakeProcess(chromeGpuPid, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google LLC", "GPU worker", parentPid: bgChromePid);
            var firefoxProc = MakeProcess(bgFirefoxPid, "firefox", @"C:\Program Files\Mozilla Firefox\firefox.exe", "Mozilla Corporation");

            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, detector);
            var snap = EmptySnapshot(mainProc, childProc, trayProc, chromeProc, chromeGpuProc, firefoxProc);
            var cfg = new AdaptiveProcessManagerConfig { IsEnabled = true, AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS };

            foreach (var p in new[] { mainProc, childProc, trayProc, chromeProc, chromeGpuProc, firefoxProc })
            {
                var res = classifier.ClassifyProcess(p, snap, cfg);
                Assert.Equal(CandidateLifecycleClass.Active, res.LifecycleClass);
                Assert.True(res.IsProtected);
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task RealWindows_StartupRunEntryAndRollback_DisablesAndRestoresCleanly()
        {
            string valName = $"EoTestUpdater_{Guid.NewGuid():N}"[..24];
            string runSub = @"Software\Microsoft\Windows\CurrentVersion\Run";
            string approvedSub = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
            string testExe = CompileDisposableHelperExe("EoTestStartupUpdater.exe");

            try
            {
                using (var runKey = Registry.CurrentUser.CreateSubKey(runSub, writable: true))
                {
                    runKey!.SetValue(valName, $"\"{testExe}\" --update", RegistryValueKind.String);
                }
                using (var appKey = Registry.CurrentUser.CreateSubKey(approvedSub, writable: true))
                {
                    byte[] enabledBytes = new byte[12];
                    enabledBytes[0] = 0x02; // Enabled in Windows StartupApproved
                    appKey!.SetValue(valName, enabledBytes, RegistryValueKind.Binary);
                }

                // Run discovery + startup neutralization via executor with AutoCleanupEnabled=true & ModifyPermanentStartupConfig=true
                var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
                var cfg = new AdaptiveProcessManagerConfig
                {
                    IsEnabled = true,
                    AutoCleanupEnabled = true,
                    ModifyPermanentStartupConfig = true,
                    AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
                };

                var snapshot = UnifiedDiscoveryAndIdentityEngine.Instance.CaptureLiveSnapshot();
                var found = snapshot.StartupCandidates.FirstOrDefault(c => c.ValueOrTaskName.Equals(valName, StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(found);
                Assert.True(found!.OriginalEnabledState);

                bool disabledOk = executor.TryDisableStartupEntrySafely(found, cfg, bypassEnabledCheck: true);
                Assert.True(disabledOk, "Expected disposable updater startup entry to be safely disabled.");

                using (var appCheck = Registry.CurrentUser.OpenSubKey(approvedSub, false))
                {
                    var bytes = appCheck?.GetValue(valName) as byte[];
                    Assert.NotNull(bytes);
                    Assert.Equal(0x03, bytes![0]); // Disabled
                }

                // Verify full startup configuration rollback
                var (total, restored, msgs) = await executor.RestoreAllTrackedAsync();
                Assert.True(total >= 1 && restored >= 1, $"Expected startup rollback to restore entry: {string.Join("; ", msgs)}");

                using (var appRestored = Registry.CurrentUser.OpenSubKey(approvedSub, false))
                {
                    var bytes = appRestored?.GetValue(valName) as byte[];
                    Assert.NotNull(bytes);
                    Assert.Equal(0x02, bytes![0]); // Restored Enabled
                }
            }
            finally
            {
                try { using var k = Registry.CurrentUser.OpenSubKey(runSub, true); k?.DeleteValue(valName, false); } catch { }
                try { using var k = Registry.CurrentUser.OpenSubKey(approvedSub, true); k?.DeleteValue(valName, false); } catch { }
            }
        }

        [Fact]
        public void UnknownProcessWithoutVerifiedOwnership_FailsClosedAsProtected()
        {
            var proc = MakeProcess(99201, "MysteryCustomTool", @"C:\Tools\MysteryCustomTool.exe", publisher: "", description: "Custom Binary");
            var cls = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance)
                .ClassifyProcess(proc, EmptySnapshot(proc), new AdaptiveProcessManagerConfig { AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS });

            Assert.Equal(CandidateLifecycleClass.Unknown, cls.LifecycleClass);
            Assert.True(cls.IsProtected);
        }

        #endregion

        #region Actual Windows Runtime Execution Tests (Disposable Binaries & Live OS Read-Only Verification)

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public void RealWindows_LiveSystemScan_ProtectsCoreAudioSecurityAndCurrentHost()
        {
            var snap = UnifiedDiscoveryAndIdentityEngine.Instance.CaptureLiveSnapshot();
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = new AdaptiveProcessManagerConfig { IsEnabled = true, AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS };

            // Assert Audiosrv & AudioEndpointBuilder on this live machine are protected
            var audioSvc = snap.Services.FirstOrDefault(s => s.ServiceName.Equals("Audiosrv", StringComparison.OrdinalIgnoreCase));
            var epSvc = snap.Services.FirstOrDefault(s => s.ServiceName.Equals("AudioEndpointBuilder", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(audioSvc);
            Assert.NotNull(epSvc);
            Assert.Equal(CandidateLifecycleClass.Protected, classifier.ClassifyService(audioSvc!, snap, cfg).LifecycleClass);
            Assert.Equal(CandidateLifecycleClass.Protected, classifier.ClassifyService(epSvc!, snap, cfg).LifecycleClass);

            // Assert current test runner process and explorer are never classified UnwantedBackground
            var selfProc = snap.ProcessByPid[Environment.ProcessId];
            var selfCls = classifier.ClassifyProcess(selfProc, snap, cfg);
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, selfCls.LifecycleClass);
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task RealWindows_DisabledAiProcessKiller_StopsAllExecutionOnDisposableTarget()
        {
            string workerExe = CompileDisposableHelperExe("EoBackgroundTestWorker.exe");
            using var proc = Process.Start(new ProcessStartInfo(workerExe, "--worker")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(proc);
            await Task.Delay(300);
            Assert.False(proc!.HasExited);

            try
            {
                var identity = UnifiedDiscoveryAndIdentityEngine.CaptureStableIdentity(proc.Id);
                Assert.NotNull(identity);

                var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
                var disabledCfg = new AdaptiveProcessManagerConfig
                {
                    IsEnabled = false,
                    AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
                };

                // Disabled via runtime config -> execution must refuse cleanly
                var outcome = executor.TerminateProcessSafely(identity!, disabledCfg, "TestDisabled", bypassEnabledCheckForExplicitUserAction: false);
                Assert.False(outcome.Success);

                await Task.Delay(200);
                proc.Refresh();
                Assert.False(proc.HasExited, "Disposable process must remain alive when AI Process Killer is disabled.");
            }
            finally
            {
                if (!proc.HasExited) proc.Kill();
            }
        }

        [Fact]
        public void ActiveTaskManagerAndChildHelper_RemainProtected()
        {
            var detector = ApplicationSessionDetector.Instance;
            int taskMgrPid = 97100;
            int childHelperPid = 97101;
            detector.RegisterSimulatedSession(
                taskMgrPid,
                "Taskmgr",
                @"C:\Windows\System32\Taskmgr.exe",
                ApplicationPresenceKind.ForegroundWindow,
                new[] { childHelperPid });

            var taskMgrProc = MakeProcess(taskMgrPid, "Taskmgr", @"C:\Windows\System32\Taskmgr.exe", "Microsoft Corporation", "Task Manager");
            var childProc = MakeProcess(childHelperPid, "TaskmgrHelper", @"C:\Tools\TaskmgrHelper.exe", "DisposableTestVendor", "Taskmgr Helper", parentPid: taskMgrPid);
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, detector);
            var snap = EmptySnapshot(taskMgrProc, childProc);
            var cfg = new AdaptiveProcessManagerConfig { IsEnabled = true, AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS };

            var parentCls = classifier.ClassifyProcess(taskMgrProc, snap, cfg);
            var childCls = classifier.ClassifyProcess(childProc, snap, cfg);
            Assert.True(parentCls.IsProtected);
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, parentCls.LifecycleClass);
            Assert.True(childCls.IsProtected);
            Assert.Equal(CandidateLifecycleClass.Active, childCls.LifecycleClass);
        }

        private sealed class HostServicePauseScope : IDisposable
        {
            private readonly bool _wasRunning;

            public HostServicePauseScope()
            {
                try
                {
                    using var hostSc = ServiceController.GetServices().FirstOrDefault(s =>
                        s.ServiceName.Equals("BiosOptimizer.Service", StringComparison.OrdinalIgnoreCase));
                    if (hostSc != null && hostSc.Status == ServiceControllerStatus.Running)
                    {
                        _wasRunning = true;
                        hostSc.Stop();
                        hostSc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                if (!_wasRunning) return;
                try
                {
                    using var hostSc = new ServiceController("BiosOptimizer.Service");
                    if (hostSc.Status == ServiceControllerStatus.Stopped)
                    {
                        hostSc.Start();
                        hostSc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                    }
                }
                catch { }
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public void RealWindows_DisposableBackgroundProcess_IsVerifiedUnwantedAndTerminatedWithActualExitVerification()
        {
            using var hostPause = new HostServicePauseScope();
            string workerExe = CompileDisposableHelperExe("EoBackgroundTestWorker.exe");
            string launcherExe = CompileDetachedLauncherExe("EoIsolatedTestLauncher.exe");
            string pidFile = Path.Combine(_tempDir, "worker.pid");

            // Spawn the worker through a short-lived transient launcher so its parent PID exits immediately
            // and never inherits testhost / IDE / unrelated active-app ancestry.
            using var launcher = Process.Start(new ProcessStartInfo(launcherExe, $"\"{pidFile}\" \"{workerExe}\" --worker")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            Assert.NotNull(launcher);
            Assert.True(launcher!.WaitForExit(10000), "Detached test launcher did not exit promptly.");
            Assert.True(File.Exists(pidFile), "Detached test launcher did not record spawned PID.");
            string pidText = File.ReadAllText(pidFile).Trim();
            Assert.True(int.TryParse(pidText, out int workerPid) && workerPid > 4, $"Unexpected spawned worker PID '{pidText}'.");

            using var proc = Process.GetProcessById(workerPid);
            try
            {
                System.Threading.Thread.Sleep(250);
                Assert.False(proc.HasExited);

                // Refresh live active sessions cleanly so no stale session state remains
                ApplicationSessionDetector.Instance.EnsureSnapshot(forceRefresh: true);

                var identity = UnifiedDiscoveryAndIdentityEngine.CaptureStableIdentity(proc.Id);
                Assert.NotNull(identity);

                var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
                var enabledCfg = new AdaptiveProcessManagerConfig
                {
                    IsEnabled = true,
                    AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
                };

                var outcome = executor.TerminateProcessSafely(
                    identity!,
                    enabledCfg,
                    "RealWindowsDisposableTest",
                    bypassEnabledCheckForExplicitUserAction: true);
                Assert.True(outcome.Success, $"Expected real termination to succeed, got: {outcome.Message}");
                Assert.Equal(DeterministicProcessState.TERMINATION_VERIFIED, outcome.FinalState);

                proc.WaitForExit(5000);
                proc.Refresh();
                Assert.True(proc.HasExited, "Actual OS verification confirmed process exited.");
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task RealWindows_DisposableServiceAndRollback_StopSetManualAndRestoreToAutoRunning()
        {
            using var hostPause = new HostServicePauseScope();
            string svcName = $"EoTestDisposableUpdateSvc_{Guid.NewGuid():N}"[..28];
            string svcExe = CompileDisposableHelperExe("EoTestDisposableUpdateSvc.exe", includeServiceSupport: true, serviceName: svcName);

            var createPsi = new ProcessStartInfo("sc.exe", $"create \"{svcName}\" binPath= \"\\\"{svcExe}\\\" --service\" start= auto DisplayName= \"EO Disposable Test Update Service\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var createProc = Process.Start(createPsi)!)
            {
                await createProc.WaitForExitAsync();
                Assert.Equal(0, createProc.ExitCode);
            }

            try
            {
                using (var scStart = new ServiceController(svcName))
                {
                    scStart.Start();
                    scStart.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                    Assert.Equal(ServiceControllerStatus.Running, scStart.Status);
                }

                var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
                var cfg = new AdaptiveProcessManagerConfig
                {
                    IsEnabled = true,
                    AutoCleanupEnabled = true,
                    ModifyPermanentStartupConfig = true,
                    AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
                };

                // 1. Stop & transition startup type from Automatic (2) -> Manual (3)
                var (ok, msg) = await executor.StopServiceSafelyAsync(svcName, cfg, allowStartupModify: true, bypassEnabledCheck: true, reason: "RealWindowsDisposableServiceTest");
                Assert.True(ok, $"Expected disposable update service stop to succeed: {msg}");

                using (var scCheck = new ServiceController(svcName))
                {
                    scCheck.Refresh();
                    Assert.Equal(ServiceControllerStatus.Stopped, scCheck.Status);
                }

                using (var reg = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}", false))
                {
                    Assert.NotNull(reg);
                    Assert.Equal(3, Convert.ToInt32(reg!.GetValue("Start"))); // 3 = Manual
                }

                // 2. Rollback via StateJournal -> verifies restoration to Automatic (2) and Running
                var (total, restored, rbMsgs) = await executor.RestoreAllTrackedAsync();
                Assert.True(total >= 1 && restored >= 1, $"Expected service rollback to restore state: {string.Join("; ", rbMsgs)}");

                using (var scRestored = new ServiceController(svcName))
                {
                    scRestored.Refresh();
                    Assert.Equal(ServiceControllerStatus.Running, scRestored.Status);
                }

                using (var regRestored = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{svcName}", false))
                {
                    Assert.Equal(2, Convert.ToInt32(regRestored!.GetValue("Start"))); // 2 = Automatic
                }
            }
            finally
            {
                try
                {
                    using var sc = new ServiceController(svcName);
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(8));
                    }
                }
                catch { }
                try
                {
                    using var del = Process.Start(new ProcessStartInfo("sc.exe", $"delete \"{svcName}\"") { UseShellExecute = false, CreateNoWindow = true });
                    del?.WaitForExit(5000);
                }
                catch { }
            }
        }

        [Fact]
        public async Task Discovery_PopulatesNonBlockingCpuPercent_AndCachesStatusRapidly()
        {
            var discovery = UnifiedDiscoveryAndIdentityEngine.Instance;
            var snap1 = discovery.CaptureLiveSnapshot();
            Assert.NotEmpty(snap1.Processes);

            // Generate brief deterministic CPU work on the current test process across >250ms sample window
            var end = DateTime.UtcNow.AddMilliseconds(320);
            double acc = 0;
            while (DateTime.UtcNow < end)
            {
                for (int i = 0; i < 50000; i++) acc += Math.Sqrt(i);
            }
            if (acc < 0) throw new InvalidOperationException("Unreachable");

            var snap2 = discovery.CaptureLiveSnapshot();
            Assert.True(snap2.ProcessByPid.TryGetValue(Environment.ProcessId, out var selfProc));
            Assert.True(selfProc!.CpuPercent > 0.0, $"Expected positive non-blocking CPU% sample for test process, got {selfProc.CpuPercent}");

            // Verify GetStatusAsync caches repeated UI polling ticks within TTL (< 200ms hot read vs live rescan)
            var manager = new AdaptiveProcessManager(discovery: discovery);
            _ = await manager.GetStatusAsync(forceRefresh: true);
            var sw = Stopwatch.StartNew();
            var cachedStatus = await manager.GetStatusAsync(forceRefresh: false);
            sw.Stop();

            Assert.NotNull(cachedStatus);
            Assert.True(sw.ElapsedMilliseconds < 250, $"Expected cached GetStatusAsync hit under 250ms, took {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public void SafetyGuards_ProtectUnknownBraveMaxonAndUltraViewer_AndRejectStalePidReuse()
        {
            var classifier = BackgroundClassificationEngine.Instance;
            var protection = AudioAndHardwareProtectionEngine.Instance;
            var snapshot = new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                new List<DiscoveredProcessInfo>(),
                new Dictionary<int, DiscoveredProcessInfo>(),
                new List<DiscoveredServiceInfo>(),
                new List<StartupSourceCandidate>(),
                DateTime.UtcNow);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS,
                GracePeriodSeconds = 0
            };

            // 1. Unknown unsigned binary -> fail-closed Unknown (never auto-terminate)
            var unknownProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(99911, DateTime.UtcNow.AddMinutes(-5), "mystery_helper", @"C:\Temp\mystery_helper.exe", 1, 100, "explorer"),
                Publisher = string.Empty,
                IsSignatureValid = false,
                IsSignedOrHasPublisher = false
            };
            var unknownRes = classifier.ClassifyProcess(unknownProc, snapshot, cfg);
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, unknownRes.LifecycleClass);
            Assert.Equal(CandidateLifecycleClass.Unknown, unknownRes.LifecycleClass);

            // 2. Maxon / Red Giant licensing + UltraViewer remote session + Brave active browser protection
            var maxonSvc = new DiscoveredServiceInfo
            {
                ServiceName = "Red Giant Service",
                DisplayName = "Red Giant Service",
                Description = "Maxon License Activation Service",
                BinaryPath = @"C:\Program Files\Maxon\Red Giant\rgsvc.exe",
                Publisher = "Maxon Computer GmbH",
                IsSignatureValid = true,
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var maxonRes = classifier.ClassifyService(maxonSvc, snapshot, cfg);
            Assert.Equal(CandidateLifecycleClass.Protected, maxonRes.LifecycleClass);

            var uvSnap = new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                new List<DiscoveredProcessInfo>
                {
                    new DiscoveredProcessInfo
                    {
                        Identity = new ProcessStableIdentity(99913, DateTime.UtcNow.AddMinutes(-5), "UltraViewer_Desktop", @"C:\Program Files (x86)\UltraViewer\UltraViewer_Desktop.exe", 1, 100, "explorer"),
                        InstallDirectory = @"C:\Program Files (x86)\UltraViewer",
                        Publisher = "DucFabulous",
                        IsSignatureValid = true,
                        IsSignedOrHasPublisher = true
                    }
                },
                new Dictionary<int, DiscoveredProcessInfo>(),
                new List<DiscoveredServiceInfo>(),
                new List<StartupSourceCandidate>(),
                DateTime.UtcNow);
            var uvSvc = new DiscoveredServiceInfo
            {
                ServiceName = "UltraViewerService",
                DisplayName = "UltraViewer Service",
                Description = "Remote control service",
                BinaryPath = @"C:\Program Files (x86)\UltraViewer\UltraViewer_Service.exe",
                InstallDirectory = @"C:\Program Files (x86)\UltraViewer",
                Publisher = "DucFabulous",
                IsSignatureValid = true,
                RunningState = ServiceRunningState.Running,
                StartupType = ServiceStartupType.Automatic
            };
            var uvRes = classifier.ClassifyService(uvSvc, uvSnap, cfg);
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, uvRes.LifecycleClass);

            ApplicationSessionDetector.Instance.RegisterSimulatedSession(99912, "brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", ApplicationPresenceKind.MinimizedWindow);
            var braveProc = new DiscoveredProcessInfo
            {
                Identity = new ProcessStableIdentity(99912, DateTime.UtcNow.AddMinutes(-5), "brave", @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", 1, 100, "explorer"),
                Publisher = "Brave Software, Inc.",
                IsSignatureValid = true,
                IsSignedOrHasPublisher = true
            };
            var braveRes = classifier.ClassifyProcess(braveProc, snapshot, cfg, ApplicationSessionDetector.Instance.GetActiveSessionsSnapshot());
            Assert.Equal(CandidateLifecycleClass.Active, braveRes.LifecycleClass);

            // 3. Stale PID reuse check against current process PID with mismatched StartTimeUtc
            var staleIdentity = new ProcessStableIdentity(Environment.ProcessId, DateTime.UtcNow.AddYears(-1), "wrongproc", @"C:\NonExistent\wrong.exe", 1, 0, "");
            var outcome = UnifiedLifecycleExecutor.Instance.TerminateProcessSafely(staleIdentity, cfg, "TestPidReuse", bypassEnabledCheckForExplicitUserAction: true);
            Assert.False(outcome.Success);
        }

        private string CompileDisposableHelperExe(string exeName, bool includeServiceSupport = false, string serviceName = "EoTestDisposableSvc")
        {
            string outExe = Path.Combine(_tempDir, exeName);
            string csPath = Path.Combine(_tempDir, Path.GetFileNameWithoutExtension(exeName) + ".cs");
            string cscPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";

            string code = includeServiceSupport
                ? $@"
using System;
using System.ServiceProcess;
using System.Threading;
[assembly: System.Reflection.AssemblyTitle(""EO Disposable Update Service"")]
[assembly: System.Reflection.AssemblyCompany(""DisposableTestVendor"")]
public class TestSvc : ServiceBase {{
    public TestSvc() {{ this.ServiceName = ""{serviceName}""; this.CanStop = true; }}
    protected override void OnStart(string[] args) {{ }}
    protected override void OnStop() {{ }}
    public static void Main(string[] args) {{
        if (args.Length > 0 && args[0] == ""--service"") {{ ServiceBase.Run(new TestSvc()); }}
        else {{ Thread.Sleep(Timeout.Infinite); }}
    }}
}}"
                : @"
using System;
using System.Threading;
[assembly: System.Reflection.AssemblyTitle(""Disposable Telemetry Update Worker"")]
[assembly: System.Reflection.AssemblyDescription(""Disposable Telemetry Update Worker"")]
[assembly: System.Reflection.AssemblyCompany(""DisposableTestVendor"")]
public static class Program {
    public static void Main() { Thread.Sleep(Timeout.Infinite); }
}";

            File.WriteAllText(csPath, code);
            string args = $"/nologo /target:exe /out:\"{outExe}\" /r:System.ServiceProcess.dll \"{csPath}\"";
            using var csc = Process.Start(new ProcessStartInfo(cscPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            })!;
            csc.WaitForExit(15000);
            if (csc.ExitCode != 0 || !File.Exists(outExe))
            {
                throw new InvalidOperationException($"csc compile failed: {csc.StandardOutput.ReadToEnd()} {csc.StandardError.ReadToEnd()}");
            }
            return outExe;
        }

        private string CompileDetachedLauncherExe(string exeName)
        {
            string outExe = Path.Combine(_tempDir, exeName);
            string csPath = Path.Combine(_tempDir, Path.GetFileNameWithoutExtension(exeName) + ".cs");
            string cscPath = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe";
            string code = @"
using System;
using System.Diagnostics;
using System.IO;
public static class Launcher {
    public static int Main(string[] args) {
        if (args.Length < 2) return 1;
        string pidFile = args[0];
        string exePath = args[1];
        string childArgs = args.Length > 2 ? string.Join("" "", args, 2, args.Length - 2) : string.Empty;
        var p = Process.Start(new ProcessStartInfo(exePath, childArgs) {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        File.WriteAllText(pidFile, p.Id.ToString());
        return 0;
    }
}";
            File.WriteAllText(csPath, code);
            string args = $"/nologo /target:exe /out:\"{outExe}\" \"{csPath}\"";
            using var csc = Process.Start(new ProcessStartInfo(cscPath, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            })!;
            csc.WaitForExit(15000);
            if (csc.ExitCode != 0 || !File.Exists(outExe))
            {
                throw new InvalidOperationException($"csc compile failed: {csc.StandardOutput.ReadToEnd()} {csc.StandardError.ReadToEnd()}");
            }
            return outExe;
        }

        #endregion

        #region AI Process Killer — Scheduler, Application Dependency Engine & Safe Termination Tests

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        [InlineData(10)]
        [InlineData(15)]
        [InlineData(30)]
        [InlineData(45)]
        public void SchedulerIntervals_ConfigureDueTimingAndPersistAcrossRestart(int minutes)
        {
            var manager = new AdaptiveProcessManager(
                journal: _tempJournal,
                auditLogger: _tempAudit,
                ledger: new StartupGovernanceLedger(Path.Combine(_tempDir, $"ledger_{minutes}.json")));
            int originalInterval = manager.ScanIntervalMinutes;

            try
            {
                manager.SetRuntimePausedByMaster(false);
                manager.SetScanIntervalMinutes(minutes);

                // Even if UnifiedSettingsStore on host has processKiller disabled, SetEnabled(true) activates test manager state
                var executorSnap = manager.GetStatus();
                Assert.Equal(minutes, executorSnap.ScanIntervalMinutes);

                // Persisted interval survives creating a fresh manager instance (simulating app restart)
                var restartedManager = new AdaptiveProcessManager(
                    journal: _tempJournal,
                    auditLogger: _tempAudit,
                    ledger: new StartupGovernanceLedger(Path.Combine(_tempDir, $"ledger_restart_{minutes}.json")));
                Assert.Equal(minutes, restartedManager.ScanIntervalMinutes);

                // Main toggle ON enables interval scheduling; Main toggle OFF disables scheduled execution
                manager.SetRuntimePausedByMaster(true);
                Assert.False(manager.TryGetNextScheduledScanDue(DateTime.UtcNow.AddHours(2), out _, out DateTime? pausedNext));
                Assert.Null(pausedNext);

                // Verify TryGetNextScheduledScanDue calculates from selected interval when enabled
                typeof(AdaptiveProcessManager)
                    .GetMethod("SignalScheduleChanged")!
                    .Invoke(manager, null);
                var cfgField = typeof(AdaptiveProcessManager).GetField("_config", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var cfg = (AdaptiveProcessManagerConfig)cfgField.GetValue(manager)!;
                cfg.IsEnabled = true;
                cfg.AutoScanEnabled = true;
                var nextField = typeof(AdaptiveProcessManager).GetField("_nextScanUtc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var now = DateTime.UtcNow;
                nextField.SetValue(manager, now.AddMinutes(minutes));

                bool dueNow = manager.TryGetNextScheduledScanDue(now, out TimeSpan wait, out DateTime? nextDue);
                Assert.False(dueNow);
                Assert.NotNull(nextDue);
                Assert.True(wait > TimeSpan.Zero && wait <= TimeSpan.FromMinutes(minutes));

                bool dueLater = manager.TryGetNextScheduledScanDue(now.AddMinutes(minutes).AddSeconds(1), out _, out _);
                Assert.True(dueLater);
            }
            finally
            {
                manager.SetScanIntervalMinutes(originalInterval);
            }
        }

        [Fact]
        public async Task RunScheduledScanAsync_PreventsOverlappingScans_AndUpdatesLastAndNextScan()
        {
            var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
            using var entered = new System.Threading.ManualResetEventSlim(false);
            using var release = new System.Threading.ManualResetEventSlim(false);

            executor.SnapshotOverrideForTests = () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return EmptySnapshot();
            };

            var manager = new AdaptiveProcessManager(
                executor: executor,
                journal: _tempJournal,
                auditLogger: _tempAudit,
                ledger: new StartupGovernanceLedger(Path.Combine(_tempDir, "ledger_overlap.json")));
            manager.SetEnabled(true);
            manager.SetAutoScanEnabled(true);
            manager.SetScanIntervalMinutes(10);

            var firstTask = Task.Run(() => manager.RunScheduledScanAsync("ScheduledInterval"));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "Expected first scan to reach snapshot discovery.");

            // Second overlapping scan invocation must be skipped immediately without queueing duplicate runs.
            var overlappedResult = await manager.RunScheduledScanAsync("ScheduledInterval");
            Assert.Null(overlappedResult);

            release.Set();
            var firstResult = await firstTask;
            Assert.NotNull(firstResult);

            var status = manager.GetStatus();
            Assert.NotNull(status.LastScanUtc);
            Assert.NotNull(status.NextScanUtc);
            Assert.Equal(10, status.ScanIntervalMinutes);
        }

        [Fact]
        public void AfterEffectsAndSharedPluginDependencies_ProtectedWhileAnyHostRunning()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            var afterFx = MakeProcess(31001, "AfterFX", @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\AfterFX.exe", "Adobe Inc.", "Adobe After Effects");
            var premiere = MakeProcess(31002, "Adobe Premiere Pro", @"C:\Program Files\Adobe\Adobe Premiere Pro 2025\Adobe Premiere Pro.exe", "Adobe Inc.", "Adobe Premiere Pro");
            var maxonLicense = MakeProcess(31003, "RedGiantService", @"C:\Program Files\Maxon\Tools\RedGiantService.exe", "Maxon Computer GmbH", "Red Giant Licensing & Plugin Host");
            var aerender = MakeProcess(31004, "aerender", @"C:\Program Files\Adobe\Adobe After Effects 2025\Support Files\aerender.exe", "Adobe Inc.", "After Effects Render Worker", parentPid: 31001);

            // Both After Effects and Premiere active: plugin dependency & child must be Protected
            var bothSnap = EmptySnapshot(afterFx, premiere, maxonLicense, aerender);
            var maxonBoth = classifier.ClassifyProcess(maxonLicense, bothSnap, cfg);
            var childBoth = classifier.ClassifyProcess(aerender, bothSnap, cfg);
            Assert.True(maxonBoth.IsProtected, $"Expected RedGiantService protected while AfterFX active, got {maxonBoth.LifecycleClass}: {maxonBoth.Reason}");
            Assert.True(childBoth.IsProtected, "Expected child render worker protected while AfterFX active");

            // After Effects closed, Premiere Pro STILL running: shared Maxon/Red Giant plugin dependency remains protected!
            var premiereOnlySnap = EmptySnapshot(premiere, maxonLicense);
            var maxonShared = classifier.ClassifyProcess(maxonLicense, premiereOnlySnap, cfg);
            Assert.True(maxonShared.IsProtected, $"Expected RedGiantService protected as shared Premiere dependency, got {maxonShared.LifecycleClass}: {maxonShared.Reason}");
        }

        [Theory]
        [InlineData("steam", @"C:\Program Files (x86)\Steam\steam.exe", "Valve Corporation", "steamwebhelper", @"C:\Program Files (x86)\Steam\bin\cef\cef.win7x64\steamwebhelper.exe", "Valve Corporation")]
        [InlineData("Discord", @"C:\Users\Test\AppData\Local\Discord\app-1.0.9165\Discord.exe", "Discord Inc.", "DiscordHelper", @"C:\Users\Test\AppData\Local\Discord\app-1.0.9165\DiscordHelper.exe", "Discord Inc.")]
        [InlineData("HD-Player", @"C:\Program Files\BlueStacks_nxt\HD-Player.exe", "BlueStacks Systems, Inc.", "BstkSVC", @"C:\Program Files\BlueStacks_nxt\BstkSVC.exe", "BlueStacks Systems, Inc.")]
        public void GeneralHostApplications_ProtectChildrenAndHostHelpers(
            string hostName, string hostPath, string hostPublisher,
            string helperName, string helperPath, string helperPublisher)
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            var hostProc = MakeProcess(32001, hostName, hostPath, hostPublisher, hostName);
            var helperProc = MakeProcess(32002, helperName, helperPath, helperPublisher, helperName + " Helper", parentPid: 32001);

            var snap = EmptySnapshot(hostProc, helperProc);
            var res = classifier.ClassifyProcess(helperProc, snap, cfg);
            Assert.True(res.IsProtected, $"Expected {helperName} protected while {hostName} is active. Class={res.LifecycleClass}, Reason={res.Reason}");
        }

        [Fact]
        public async Task ApplicationRelaunchedDuringGracePeriod_CancelsPendingCleanup()
        {
            var manager = new AdaptiveProcessManager(
                journal: _tempJournal,
                auditLogger: _tempAudit,
                ledger: new StartupGovernanceLedger(Path.Combine(_tempDir, "ledger_relaunch.json")));
            manager.SetGracePeriodSeconds(1);

            var stoppedRecord = new TrackedLaunchRecord
            {
                ProcessId = 44100,
                ProcessName = "blender",
                ExecutablePath = @"C:\Program Files\Blender Foundation\Blender\blender.exe",
                StartTimeUtc = DateTime.UtcNow.AddMinutes(-2),
                HasVerifiedStartTime = true,
                SessionId = 1,
                Provenance = ProcessLaunchProvenance.USER_INITIATED_LAUNCH
            };

            var stopTask = manager.HandleProcessStoppedAsync(44100, "blender", stoppedRecord);

            // Relaunch immediately during grace period -> pending stop cleanup must cancel cleanly
            await Task.Delay(50);
            await manager.HandleUserApplicationLaunchedAsync(new TrackedLaunchRecord
            {
                ProcessId = 44101,
                ProcessName = "blender",
                ExecutablePath = @"C:\Program Files\Blender Foundation\Blender\blender.exe",
                StartTimeUtc = DateTime.UtcNow,
                HasVerifiedStartTime = true,
                SessionId = 1,
                Provenance = ProcessLaunchProvenance.USER_INITIATED_LAUNCH
            });

            await stopTask;
            var recent = manager.GetStatus().RecentActivity;
            Assert.DoesNotContain(recent, a =>
                a.ComponentName.Equals("blender", StringComparison.OrdinalIgnoreCase) &&
                a.Action.Contains("ExitCleanup", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void RestartCooldown_AppliesAfterRepeatedTerminations_AndExpiresAfterCooldown()
        {
            var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
            string exePath = @"C:\Program Files\ThirdParty\AutoRespawningHelper.exe";
            string procName = "AutoRespawningHelper";
            var t0 = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

            Assert.False(executor.EvaluateRestartCooldown(exePath, procName, t0, out _));

            executor.RecordProcessTerminationForCooldown(exePath, procName, t0);
            Assert.False(executor.EvaluateRestartCooldown(exePath, procName, t0.AddMinutes(1), out _));

            // Second termination within detection window activates 15m cooldown
            executor.RecordProcessTerminationForCooldown(exePath, procName, t0.AddMinutes(2));
            Assert.True(executor.EvaluateRestartCooldown(exePath, procName, t0.AddMinutes(3), out TimeSpan remaining));
            Assert.True(remaining > TimeSpan.FromMinutes(13));

            // After cooldown duration elapses, cooldown clears automatically
            Assert.False(executor.EvaluateRestartCooldown(exePath, procName, t0.AddMinutes(20), out _));
        }

        [Theory]
        [InlineData("igfxCUIServiceN", @"C:\Windows\System32\DriverStore\FileRepository\iigd_dch.inf_amd64\igfxCUIServiceN.exe", "Intel Corporation", "Intel Graphics Control")]
        [InlineData("amdfendrsr", @"C:\Windows\System32\DriverStore\FileRepository\u0390.inf_amd64\amdfendrsr.exe", "Advanced Micro Devices, Inc.", "AMD Crash Defender")]
        [InlineData("nvcontainer", @"C:\Program Files\NVIDIA Corporation\NvContainer\nvcontainer.exe", "NVIDIA Corporation", "NVIDIA Display Container")]
        [InlineData("KillerNetworkService", @"C:\Windows\System32\drivers\RivetNetworks\Killer\KillerNetworkService.exe", "Intel Corporation", "Killer Network Service")]
        [InlineData("CompletelyUnknownSignedTool", @"D:\RandomCustom\UnknownDaemon.exe", "", "Unknown Custom Tool")]
        public void HardwareDriversAndUnknownComponents_AlwaysProtected(
            string procName, string exePath, string publisher, string description)
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var proc = MakeProcess(33001, procName, exePath, publisher, description);
            var res = classifier.ClassifyProcess(
                proc,
                EmptySnapshot(proc),
                new AdaptiveProcessManagerConfig
                {
                    IsEnabled = true,
                    AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
                });

            Assert.True(res.IsProtected, $"Expected {procName} ({publisher}) to stay Protected, got {res.LifecycleClass}: {res.Reason}");
            Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, res.LifecycleClass);
        }

        [Fact]
        public void UnsignedProcessWithUpdaterFilename_FailsClosed_NeverClassifiedByNameAlone()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            // Unsigned, zero-publisher binary whose filename contains "Updater": must fail closed as Unknown
            var unsignedUpdater = MakeProcess(33101, "MyModUpdater", @"D:\CustomMods\MyModUpdater.exe", publisher: "", description: "Mod Tool");
            var resUnsigned = classifier.ClassifyProcess(unsignedUpdater, EmptySnapshot(unsignedUpdater), cfg);
            Assert.Equal(CandidateLifecycleClass.Unknown, resUnsigned.LifecycleClass);
            Assert.True(resUnsigned.IsProtected);

            // Verified third-party publisher updater with no active host: eligible UnwantedBackground
            var signedUpdater = MakeProcess(33102, "VendorFooUpdater", @"C:\Program Files\VendorFoo\VendorFooUpdater.exe", publisher: "VendorFoo Inc.", description: "VendorFoo Updater");
            var resSigned = classifier.ClassifyProcess(signedUpdater, EmptySnapshot(signedUpdater), cfg);
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, resSigned.LifecycleClass);
            Assert.False(resSigned.IsProtected);
        }

        [Theory]
        [InlineData("Photoshop", @"C:\Program Files\Adobe\Adobe Photoshop 2025\Photoshop.exe", "Adobe Inc.", "AdobeIPCBroker", @"C:\Program Files\Common Files\Adobe\Adobe Desktop Common\IPCBox\AdobeIPCBroker.exe", "Adobe Inc.")]
        [InlineData("blender", @"C:\Program Files\Blender Foundation\Blender\blender.exe", "Blender Foundation", "cycles_render", @"C:\Program Files\Blender Foundation\Blender\4.2\scripts\addons\cycles_render.exe", "Blender Foundation")]
        [InlineData("obs32", @"C:\Program Files (x86)\obs-studio\bin\32bit\obs32.exe", "OBS Project", "obs-virtualcam", @"C:\ProgramData\obs-studio-hook\obs-virtualcam.exe", "OBS Project")]
        [InlineData("HD-Player", @"C:\Program Files\BlueStacks_msi5\HD-Player.exe", "BlueStacks Systems, Inc.", "BstkVMMgr", @"C:\ProgramData\BlueStacks_msi5\Engine\BstkVMMgr.exe", "BlueStacks Systems, Inc.")]
        [InlineData("Discord", @"C:\Users\Test\AppData\Local\Discord\app-1.0\Discord.exe", "Discord Inc.", "krisp", @"C:\Users\Test\AppData\Local\Discord\modules\krisp.exe", "Krisp Technologies")]
        public void CreativeObsMsiAppPlayerAndDiscordHosts_ProtectHelpersAndAvoidShortTokenFalsePositives(
            string hostName, string hostPath, string hostPublisher,
            string helperName, string helperPath, string helperPublisher)
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            var hostProc = MakeProcess(34001, hostName, hostPath, hostPublisher, hostName);
            var helperProc = MakeProcess(34002, helperName, helperPath, helperPublisher, helperName);
            var unrelatedHelper = MakeProcess(34003, "RoadBlockUpdater", @"C:\Program Files\OtherVendor\RoadBlockUpdater.exe", "OtherVendor LLC", "OtherVendor Updater");

            var snap = EmptySnapshot(hostProc, helperProc, unrelatedHelper);

            var helperRes = classifier.ClassifyProcess(helperProc, snap, cfg);
            Assert.True(helperRes.IsProtected, $"Expected {helperName} protected while {hostName} active. Class={helperRes.LifecycleClass}, Reason={helperRes.Reason}");

            // "RoadBlockUpdater" contains "adb" substring; short token exact-match guard must NOT misclassify it as BlueStacks/MSI dependency
            var unrelatedRes = classifier.ClassifyProcess(unrelatedHelper, snap, cfg);
            Assert.Equal(CandidateLifecycleClass.UnwantedBackground, unrelatedRes.LifecycleClass);
        }

        [Fact]
        public async Task ExecutePipelineAsync_LiveHostRevalidationProtectsGeneralHosts_AndDoesNotCountPreExitedTargets()
        {
            var executor = new UnifiedLifecycleExecutor(journal: _tempJournal, audit: _tempAudit);
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutoCleanupEnabled = true,
                ModifyPermanentStartupConfig = false,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            // Case 1: Snapshot had unwanted helper (synthetic PID 45001) + active Steam game appears in live host probe right before termination
            var staleOrLateHelper = MakeProcess(45001, "gameoverlayui", @"C:\Program Files (x86)\Steam\gameoverlayui.exe", "Valve Corporation", "Steam Game Overlay");
            var lateSteamGame = MakeProcess(45002, "EldenGame", @"D:\SteamLibrary\steamapps\common\EldenGame\EldenGame.exe", "Bandai", "Active Steam Game");

            executor.SnapshotOverrideForTests = () => EmptySnapshot(staleOrLateHelper);
            executor.LiveHostProbeOverrideForTests = () => new[] { lateSteamGame };

            var blockedSummary = await executor.ExecutePipelineAsync(cfg, forceDryRun: false, ignoreSettingsOverride: true);
            Assert.Equal(0, blockedSummary.TerminatedProcessesCount);
            Assert.Contains(blockedSummary.ProcessResults, r => r.Process.Identity.ProcessId == 45001);

            // Case 2: Synthetic PID 45009 no longer exists on OS when TerminateSingleProcessInternal inspects it -> natural exit skipped, NOT counted as Terminated
            var preExitedUpdater = MakeProcess(45009, "VendorBarUpdater", @"C:\Program Files\VendorBar\VendorBarUpdater.exe", "VendorBar Inc.", "VendorBar Updater");
            executor.SnapshotOverrideForTests = () => EmptySnapshot(preExitedUpdater);
            executor.LiveHostProbeOverrideForTests = () => Array.Empty<DiscoveredProcessInfo>();

            var skippedSummary = await executor.ExecutePipelineAsync(cfg, forceDryRun: false, ignoreSettingsOverride: true);
            Assert.Equal(0, skippedSummary.TerminatedProcessesCount);
        }

        #endregion
    }
}
