#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Config;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using Microsoft.Win32;
using Xunit;
using ServiceRunningState = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;
using ServiceStartupType = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;

namespace BiosOptimizer.Core.Tests
{
    [Collection("UnifiedSettingsSerial")]
    public class GlobalStartupGovernanceTests
    {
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

        private static AdaptiveProcessManagerConfig EnabledConfig() => new()
        {
            IsEnabled = true,
            AutoCleanupEnabled = true,
            ModifyPermanentStartupConfig = true,
            AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
        };

        [Fact]
        public void UniversalClassifierGovernsDiverseThirdPartyAppsAndNewlyInstalledAutoStartServicesWithoutHardcodedList()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            string tempDir = Path.Combine(Path.GetTempPath(), $"EO_MultiApp_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string discordExe = Path.Combine(tempDir, "AcmeChatClient.exe");
                string mediaExe = Path.Combine(tempDir, "NovaPlayerHelper.exe");
                string cloudExe = Path.Combine(tempDir, "CloudBoxSync.exe");
                string unknownExe = Path.Combine(tempDir, "unsigned_mystery_bin.exe");
                File.WriteAllBytes(discordExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(mediaExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(cloudExe, new byte[] { 0x4D, 0x5A });
                File.WriteAllBytes(unknownExe, new byte[] { 0x4D, 0x5A });

                var apps = new[]
                {
                    new StartupSourceCandidate
                    {
                        SourceType = StartupSourceType.RegistryRun,
                        LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                        ValueOrTaskName = "AcmeChatAutoStart",
                        ExecutablePath = discordExe,
                        Publisher = "Acme Communications Inc.",
                        IsSignatureValid = true,
                        SignerSubject = "Acme Communications Inc.",
                        OriginalEnabledState = true,
                        UserScope = "CurrentUser",
                        OwningAppId = "AcmeChat"
                    },
                    new StartupSourceCandidate
                    {
                        SourceType = StartupSourceType.MsixStartupTask,
                        LocationPath = @"AppModel\NovaMedia.Player_8wekyb3d8bbwe",
                        ValueOrTaskName = "NovaStartupTask",
                        ExecutablePath = mediaExe,
                        Publisher = "Nova Media Labs",
                        PackageFamilyName = "NovaMedia.Player_8wekyb3d8bbwe",
                        IsSignatureValid = true,
                        SignerSubject = "Nova Media Labs",
                        OriginalEnabledState = true,
                        UserScope = "CurrentUser",
                        OwningAppId = "Nova Media Player"
                    },
                    new StartupSourceCandidate
                    {
                        SourceType = StartupSourceType.ScheduledTask,
                        LocationPath = "TaskScheduler",
                        ValueOrTaskName = @"\CloudBox\CloudBoxLogonSync",
                        ExecutablePath = cloudExe,
                        Publisher = "CloudBox Storage Ltd.",
                        IsSignatureValid = true,
                        SignerSubject = "CloudBox Storage Ltd.",
                        OriginalEnabledState = true,
                        UserScope = "SystemTasks",
                        OwningAppId = "CloudBox"
                    }
                };

                foreach (var c in apps)
                {
                    var res = classifier.ClassifyStartupCandidate(c, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
                    Assert.True(res.IsEligibleToManage, $"Expected '{c.ValueOrTaskName}' to be eligible: {res.Reason}");
                    Assert.Equal(CandidateLifecycleClass.UnwantedBackground, res.LifecycleClass);
                    Assert.Equal(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, res.CanonicalCategory);
                }

                // Newly created automatic third-party desktop service under Program Files with inactive app -> governable to Manual
                var newAppService = new DiscoveredServiceInfo
                {
                    ServiceName = "AcmeMediaBackgroundService",
                    DisplayName = "Acme Media Background Service",
                    Description = "Preloads Acme Media components at Windows startup",
                    BinaryPath = @"C:\Program Files\Acme Media\AcmeMediaBackgroundService.exe",
                    InstallDirectory = @"C:\Program Files\Acme Media",
                    Publisher = "Acme Media Corp",
                    IsSignatureValid = true,
                    SignerSubject = "Acme Media Corp",
                    ServiceType = 0x10u, // WIN32_OWN_PROCESS
                    ControlsAccepted = 0x01u,
                    StartupType = ServiceStartupType.Automatic,
                    RunningState = ServiceRunningState.Running
                };
                var svcRes = classifier.ClassifyService(newAppService, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
                Assert.True(svcRes.IsEligibleToManage, svcRes.Reason);
                Assert.Equal(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, svcRes.CanonicalCategory);

                // Unknown unverified binary with no publisher & no signature MUST remain UNKNOWN_NEEDS_REVIEW
                var unknownStartup = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRun,
                    LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                    ValueOrTaskName = "MysteriousTool",
                    ExecutablePath = unknownExe,
                    Publisher = string.Empty,
                    IsSignatureValid = false,
                    OriginalEnabledState = true,
                    UserScope = "CurrentUser"
                };
                var unkRes = classifier.ClassifyStartupCandidate(unknownStartup, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
                Assert.False(unkRes.IsEligibleToManage);
                Assert.Equal(CandidateLifecycleClass.Unknown, unkRes.LifecycleClass);
                Assert.Equal(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW, unkRes.CanonicalCategory);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void StrictProtectionGuardsSecurityAntiCheatVpnConnectivityHardwareAndUnknownServices()
        {
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            var protectedServices = new[]
            {
                new DiscoveredServiceInfo { ServiceName = "WinDefend", DisplayName = "Microsoft Defender Antivirus Service", BinaryPath = @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe", Publisher = "Microsoft Corporation", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "vgc", DisplayName = "Riot Vanguard Service", BinaryPath = @"C:\Program Files\Riot Vanguard\vgc.exe", Publisher = "Riot Games, Inc.", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "EasyAntiCheat_EOS", DisplayName = "Easy Anti-Cheat", BinaryPath = @"C:\Program Files (x86)\EasyAntiCheat_EOS\EasyAntiCheat_EOS.exe", Publisher = "Epic Games, Inc.", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "WireGuardTunnel$wg0", DisplayName = "WireGuard Tunnel", BinaryPath = @"C:\Program Files\WireGuard\wireguard.exe", Publisher = "WireGuard Development Team", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "Tailscale", DisplayName = "Tailscale Service", BinaryPath = @"C:\Program Files\Tailscale\tailscaled.exe", Publisher = "Tailscale Inc.", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "RtkAudioUniversalService", DisplayName = "Realtek Audio Universal Service", BinaryPath = @"C:\Windows\System32\DriverStore\FileRepository\realtek.inf\RtkAudUService64.exe", Publisher = "Realtek Semiconductor Corp.", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "MSSQLSERVER", DisplayName = "SQL Server", BinaryPath = @"C:\Program Files\Microsoft SQL Server\MSSQL16\sqlservr.exe", Publisher = "Microsoft / SQL Server", StartupType = ServiceStartupType.Automatic },
                new DiscoveredServiceInfo { ServiceName = "CustomDbDockerDaemon", DisplayName = "Docker Engine", BinaryPath = @"C:\Program Files\Docker\Docker\dockerd.exe", Publisher = "Docker Inc.", StartupType = ServiceStartupType.Automatic }
            };

            foreach (var svc in protectedServices)
            {
                var res = classifier.ClassifyService(svc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
                Assert.False(res.IsEligibleToManage, $"Protected service '{svc.ServiceName}' was wrongly marked eligible: {res.Reason}");
                Assert.NotEqual(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, res.CanonicalCategory);
            }

            // Unknown service with empty BinaryPath and no publisher/signature fails closed to UNKNOWN_NEEDS_REVIEW
            var unverifiedSvc = new DiscoveredServiceInfo
            {
                ServiceName = "OpaqueUnknownSvc",
                DisplayName = "Opaque Unknown Svc",
                BinaryPath = string.Empty,
                Publisher = string.Empty,
                IsSignatureValid = false,
                StartupType = ServiceStartupType.Automatic
            };
            var unverifiedRes = classifier.ClassifyService(unverifiedSvc, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
            Assert.False(unverifiedRes.IsEligibleToManage);
            Assert.Equal(CanonicalLifecycleCategory.UNKNOWN_NEEDS_REVIEW, unverifiedRes.CanonicalCategory);
        }

        [Fact]
        public void ActiveMinimizedTrayAndInstallingApplicationsDeferGovernanceUntilInactive()
        {
            var detector = new ApplicationSessionDetector();
            var classifier = new BackgroundClassificationEngine(AudioAndHardwareProtectionEngine.Instance, detector);
            var cfg = EnabledConfig();

            string tempDir = Path.Combine(Path.GetTempPath(), $"EO_ActiveDefer_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string trayAppExe = Path.Combine(tempDir, "StudioSync.exe");
                File.WriteAllBytes(trayAppExe, new byte[] { 0x4D, 0x5A });

                var cand = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRun,
                    LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                    ValueOrTaskName = "StudioSyncAutoStart",
                    ExecutablePath = trayAppExe,
                    Publisher = "StudioSync Labs",
                    IsSignatureValid = true,
                    OriginalEnabledState = true,
                    OwningAppId = "StudioSync"
                };

                // Simulate open/minimized/tray session
                detector.RegisterSimulatedSession(99421, "StudioSync", trayAppExe, ApplicationPresenceKind.SystemTray | ApplicationPresenceKind.MinimizedWindow);
                var activeSessions = detector.GetActiveSessionsSnapshot();

                var whileActive = classifier.ClassifyStartupCandidate(cand, Snapshot(), cfg, activeSessions);
                Assert.False(whileActive.IsEligibleToManage);
                Assert.Equal(CandidateLifecycleClass.Active, whileActive.LifecycleClass);
                Assert.Equal(CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION, whileActive.CanonicalCategory);

                // Clear active session (user exited app) -> automatically becomes eligible
                detector.ClearSimulatedSessions();
                var afterExit = classifier.ClassifyStartupCandidate(cand, Snapshot(), cfg, Array.Empty<DetectedApplicationSession>());
                Assert.True(afterExit.IsEligibleToManage);
                Assert.Equal(CandidateLifecycleClass.UnwantedBackground, afterExit.LifecycleClass);
                Assert.Equal(CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, afterExit.CanonicalCategory);
            }
            finally
            {
                detector.ClearSimulatedSessions();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void LedgerTracksNewDiscoveryUserRestorePinsAndSurvivesRestart()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"EO_Ledger_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string ledgerPath = Path.Combine(tempDir, "startup_governance_state.json");
            try
            {
                var ledger1 = new StartupGovernanceLedger(ledgerPath);
                var existing = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRun,
                    LocationPath = @"HKCU\Run",
                    ValueOrTaskName = "AppOne",
                    ExecutablePath = @"C:\Apps\AppOne.exe",
                    OriginalEnabledState = true
                };

                // First pass establishes baseline
                var pass1 = ledger1.RecordEvaluation(
                    new[] { new StartupClassificationResult(existing, CandidateLifecycleClass.UnwantedBackground, CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, "AppOne", @"HKCU\Run", "Eligible", true) },
                    Array.Empty<ServiceClassificationResult>(),
                    isDryRun: false,
                    0, 0, DateTime.UtcNow.AddSeconds(30), "Event-driven");
                Assert.Equal(1, pass1.TotalStartupEntriesDiscovered);
                Assert.Equal(0, pass1.NewlyDiscoveredStartupCount);

                // Simulate service restart by loading a fresh StartupGovernanceLedger from disk
                var ledger2 = new StartupGovernanceLedger(ledgerPath);
                var newlyAdded = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRun,
                    LocationPath = @"HKCU\Run",
                    ValueOrTaskName = "NewlyInstalledApp",
                    ExecutablePath = @"C:\Apps\NewlyInstalledApp.exe",
                    OriginalEnabledState = true
                };

                var pass2 = ledger2.RecordEvaluation(
                    new[]
                    {
                        new StartupClassificationResult(existing, CandidateLifecycleClass.UnwantedBackground, CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, "AppOne", @"HKCU\Run", "Eligible", true),
                        new StartupClassificationResult(newlyAdded, CandidateLifecycleClass.UnwantedBackground, CanonicalLifecycleCategory.UNWANTED_AUTO_START_CANDIDATE, "NewlyInstalledApp", @"HKCU\Run", "Eligible", true)
                    },
                    Array.Empty<ServiceClassificationResult>(),
                    isDryRun: false,
                    1, 0, DateTime.UtcNow.AddSeconds(30), "Event-driven");

                Assert.Equal(2, pass2.TotalStartupEntriesDiscovered);
                Assert.Equal(1, pass2.NewlyDiscoveredStartupCount);
                Assert.Single(pass2.NewlyDetectedThisPass);
                Assert.Equal("NewlyInstalledApp", pass2.NewlyDetectedThisPass[0].DisplayName);

                // Pinning a restored target prevents auto-governance from fighting the user's explicit restore
                string existingId = StartupGovernanceLedger.BuildStartupTargetId(existing);
                ledger2.MarkTargetOutcome(existingId, true, "RestoredByUser", "Restored by user", userRestoredPin: true);
                var ledger3 = new StartupGovernanceLedger(ledgerPath);
                Assert.True(ledger3.IsUserRestoredPinned(existingId));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [BiosOptimizer.Tests.Isolation.LiveFact]
        public async Task EventDrivenWatcherDetectsNewlyCreatedStartupEntryAndReconcilesEndToEnd()
        {
            const string runSub = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string approvedSub = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
            string valName = $"EoEventGovTest_{Guid.NewGuid():N}"[..24];
            string tempDir = Path.Combine(Path.GetTempPath(), $"EO_E2E_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string exePath = Path.Combine(tempDir, "EoNewThirdPartyHelper.exe");
            File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });

            var journal = new StateJournal(Path.Combine(tempDir, "journal.json"));
            var audit = new LifecycleAuditLogger(Path.Combine(tempDir, "audit.jsonl"));
            var ledger = new StartupGovernanceLedger(Path.Combine(tempDir, "ledger.json"));
            var executor = new UnifiedLifecycleExecutor(journal: journal, audit: audit, ledger: ledger);

            using var watcher = new StartupChangeWatcher();
            using var detectedEvent = new ManualResetEventSlim(false);
            string detectedReason = string.Empty;
            watcher.StartupChangeDetected += r =>
            {
                detectedReason = r;
                detectedEvent.Set();
            };

            try
            {
                // Clean only our isolated test key prior to baseline so no prior residue interferes
                using (var preRun = Registry.CurrentUser.OpenSubKey(runSub, writable: true))
                    preRun?.DeleteValue(valName, throwOnMissingValue: false);
                using (var preApp = Registry.CurrentUser.OpenSubKey(approvedSub, writable: true))
                    preApp?.DeleteValue(valName, throwOnMissingValue: false);

                watcher.Start();
                Assert.True(watcher.IsActive);

                // The pipeline sees ONLY this test's own entry: a live snapshot here would run the real
                // AI Process Killer against this machine's processes, services and startup items.
                executor.SnapshotOverrideForTests = () => new UnifiedDiscoveryAndIdentityEngine.DiscoverySnapshot(
                    Array.Empty<DiscoveredProcessInfo>(), new Dictionary<int, DiscoveredProcessInfo>(), Array.Empty<DiscoveredServiceInfo>(),
                    UnifiedDiscoveryAndIdentityEngine.DiscoverStartupEntries().Where(c => c.ValueOrTaskName == valName).ToList(),
                    DateTime.UtcNow);

                // Baseline pass before new entry is created
                var cfg = EnabledConfig();
                await executor.ExecutePipelineAsync(cfg, forceDryRun: true, ignoreSettingsOverride: true);

                // Create disposable third-party startup entry
                using (var runKey = Registry.CurrentUser.CreateSubKey(runSub, writable: true))
                    runKey!.SetValue(valName, $"\"{exePath}\" --tray-helper", RegistryValueKind.String);
                using (var appKey = Registry.CurrentUser.CreateSubKey(approvedSub, writable: true))
                {
                    var orig = new byte[12];
                    orig[0] = 0x02;
                    appKey!.SetValue(valName, orig, RegistryValueKind.Binary);
                }

                // Verify real OS event notification fires WITHOUT manual Scan click
                bool fired = detectedEvent.Wait(TimeSpan.FromSeconds(5));
                Assert.True(fired, "StartupChangeWatcher did not fire on newly created HKCU Run key.");

                // Reconcile automatically & verify Windows readback + New entry detection
                var execSummary = await executor.ExecutePipelineAsync(cfg, forceDryRun: false, ignoreSettingsOverride: true);
                var testRes = execSummary.StartupResults.FirstOrDefault(x => x.Candidate.ValueOrTaskName == valName);
                Assert.NotNull(testRes);
                Assert.True(execSummary.StartupLedgerSummary?.NewlyDiscoveredStartupCount >= 1);

                // An automatic pass reports the entry but preserves the user's enabled preference
                Assert.Equal(0, execSummary.StartupModifiedCount);
                Assert.Equal(0x02, WaitForApprovedByte(approvedSub, valName, expectedFirstByte: 0x02, timeoutMs: 1000)![0]);

                // Only an explicit user request for this one entry disables it
                await executor.SetStartupGovernanceAsync(StartupGovernanceLedger.BuildStartupTargetId(testRes!.Candidate), disable: true, cfg, "UnitTestDisable");
                byte[]? disabledBytes = WaitForApprovedByte(approvedSub, valName, expectedFirstByte: 0x03, timeoutMs: 3000);
                Assert.NotNull(disabledBytes);
                Assert.Equal(0x03, disabledBytes![0]);

                // Stop watcher before rollback verification so test listener does not observe rollback writes
                watcher.Dispose();

                // Verify exact rollback via StateJournal survives fresh executor instance
                var restartedExecutor = new UnifiedLifecycleExecutor(
                    journal: new StateJournal(Path.Combine(tempDir, "journal.json")),
                    audit: audit,
                    ledger: new StartupGovernanceLedger(Path.Combine(tempDir, "ledger.json")));

                var (total, restored, msgs) = await restartedExecutor.RestoreAllTrackedAsync();
                Assert.True(total >= 1 && restored >= 1, string.Join("; ", msgs));

                byte[]? restoredBytes = WaitForApprovedByte(approvedSub, valName, expectedFirstByte: 0x02, timeoutMs: 3000);
                Assert.NotNull(restoredBytes);
                Assert.Equal(0x02, restoredBytes![0]);
            }
            finally
            {
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(runSub, writable: true);
                    runKey?.DeleteValue(valName, throwOnMissingValue: false);
                    using var appKey = Registry.CurrentUser.OpenSubKey(approvedSub, writable: true);
                    appKey?.DeleteValue(valName, throwOnMissingValue: false);
                }
                catch { }
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static byte[]? WaitForApprovedByte(string approvedSub, string valName, byte expectedFirstByte, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            byte[]? last = null;
            while (true)
            {
                using (var key = Registry.CurrentUser.OpenSubKey(approvedSub, false))
                {
                    last = key?.GetValue(valName) as byte[];
                    if (last != null && last.Length > 0 && last[0] == expectedFirstByte)
                        return last;
                }
                if (Environment.TickCount64 >= deadline)
                    return last;
                Thread.Sleep(50);
            }
        }

        [Fact]
        public void RunningInteractiveSyncAppIsNotKilledAndDefersStartupGovernance()
        {
            var classifier = new BackgroundClassificationEngine(
                AudioAndHardwareProtectionEngine.Instance,
                ApplicationSessionDetector.Instance);
            var cfg = EnabledConfig();

            string tempFile = Path.GetTempFileName();
            try
            {
                var proc = new DiscoveredProcessInfo
                {
                    Identity = new ProcessStableIdentity(
                        44210,
                        DateTime.UtcNow,
                        "AcmeSyncDesktop",
                        tempFile,
                        1,
                        4,
                        "explorer"),
                    Publisher = "Acme ThirdParty Software Inc",
                    InstallDirectory = Path.GetDirectoryName(tempFile)!,
                    FileDescription = "AcmeSyncDesktop",
                    CommandLine = $"\"{tempFile}\" --minimized",
                    IsSignedOrHasPublisher = true
                };

                var cand = new StartupSourceCandidate
                {
                    SourceType = StartupSourceType.RegistryRun,
                    LocationPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                    ValueOrTaskName = "AcmeSyncDesktop",
                    ExecutablePath = tempFile,
                    Publisher = "Acme ThirdParty Software Inc",
                    OwningAppId = "Acme Sync Suite",
                    OriginalConfiguration = $"\"{tempFile}\" --minimized",
                    OriginalEnabledState = true
                };

                var snap = Snapshot(procs: new[] { proc }, startups: new[] { cand });

                var procRes = classifier.ClassifyProcess(proc, snap, cfg);
                Assert.NotEqual(CandidateLifecycleClass.UnwantedBackground, procRes.LifecycleClass);

                var startupRes = classifier.ClassifyStartupCandidate(cand, snap, cfg);
                Assert.Equal(CandidateLifecycleClass.Active, startupRes.LifecycleClass);
                Assert.Equal(CanonicalLifecycleCategory.USER_ACTIVE_APPLICATION, startupRes.CanonicalCategory);
                Assert.False(startupRes.IsEligibleToManage);
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }
}
