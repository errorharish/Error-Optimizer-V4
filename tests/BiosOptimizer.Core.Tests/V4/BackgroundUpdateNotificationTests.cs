#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Implementations.Updates.Notifications;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4;

public sealed class BackgroundUpdateNotificationTests : IDisposable
{
    private readonly string _tempRoot;

    public BackgroundUpdateNotificationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"eo_upd_notif_v2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private sealed class FakeToastDispatcher : IUpdateToastDispatcher
    {
        public bool ShouldSucceed { get; set; } = true;
        public string Method { get; set; } = "WinRTToast";
        public bool HistoryConfirmed { get; set; } = true;
        public string Diagnostic { get; set; } = "Simulated WinRT toast delivered and verified.";
        public List<UpdateToastMessage> Delivered { get; } = new();

        public ToastDeliveryResult Deliver(UpdateToastMessage message)
        {
            if (!ShouldSucceed)
            {
                return new ToastDeliveryResult
                {
                    Succeeded = false,
                    Method = Method,
                    HistoryConfirmed = false,
                    Diagnostic = Diagnostic
                };
            }

            Delivered.Add(message);
            return new ToastDeliveryResult
            {
                Succeeded = true,
                Method = Method,
                HistoryConfirmed = HistoryConfirmed,
                Diagnostic = Diagnostic
            };
        }
    }

    private sealed class FakeDiscoverySource : IUpdateNotificationDiscoverySource
    {
        public Dictionary<string, Func<string, ChannelDiscoveryProbeResult>> Handlers { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Func<string, ChannelDiscoveryProbeResult>? DefaultHandler { get; set; }
        public int ProbeCount { get; private set; }

        public Task<ChannelDiscoveryProbeResult> ProbeChannelAsync(string installedVersion, string channel, CancellationToken ct)
        {
            ProbeCount++;
            if (Handlers.TryGetValue(channel, out var fn))
                return Task.FromResult(fn(installedVersion));

            if (DefaultHandler != null)
                return Task.FromResult(DefaultHandler(installedVersion));

            return Task.FromResult(new ChannelDiscoveryProbeResult
            {
                RequestSucceeded = true,
                UpdateAvailable = false
            });
        }
    }

    private static PwfUpdatePayload MakePayload(
        string version,
        string channel = "stable",
        bool mandatory = false,
        int? rollout = null,
        string? minCompat = null) => new()
        {
            Version = version,
            Channel = channel,
            IsMandatory = mandatory,
            NotificationTitle = $"ERROR OPTIMIZER V4 v{version}",
            NotificationMessage = $"Official {channel} release v{version} is ready.",
            Changelog = "- Performance improvements",
            DownloadUrl = $"https://pwfauth.com/releases/eo-{version}.zip",
            Sha256 = new string('a', 64),
            PackageSizeBytes = 1024 * 1024,
            MinimumCompatibleVersion = minCompat,
            RolloutPercentage = rollout
        };

    private string WriteContext(
        string subdir,
        bool licensed = true,
        string channel = "stable",
        string installedVersion = "4.2.0",
        string? skippedVersion = null,
        bool notificationsEnabled = true)
    {
        string path = Path.Combine(_tempRoot, subdir, "notification_context.json");
        UpdateNotificationContextStore.TrySave(new UpdateNotificationContext
        {
            IsLicensedActive = licensed,
            SelectedChannel = channel,
            InstalledVersion = installedVersion,
            SkippedVersion = skippedVersion,
            NotificationsEnabled = notificationsEnabled,
            DeviceId = "TEST-DEVICE-01",
            UpdatedUtc = DateTimeOffset.UtcNow
        }, path);
        return path;
    }

    [Fact]
    public async Task Discovery_Deduplication_IntervalThrottle_AndCaughtUpReset_WorkAccurately()
    {
        DateTimeOffset clock = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        string ctxPath = WriteContext("user1", licensed: true, channel: "stable", installedVersion: "4.2.0");
        string statePath = Path.Combine(_tempRoot, "user1", "state.json");
        string logPath = Path.Combine(_tempRoot, "user1", "notifier.log");

        var dispatcher = new FakeToastDispatcher();
        var discovery = new FakeDiscoverySource();
        discovery.Handlers["stable"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.1", "stable")
        };

        var engine = new UpdateNotificationEngine(
            dispatcher,
            discovery,
            statePath,
            ctxPath,
            logPath,
            installedVersionOverride: "4.2.0",
            utcNowProvider: () => clock);

        // 1. Discovers v4.2.1 and notifies once
        var first = await engine.CheckAndNotifyAsync(forceCheck: false, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Notified", first.Status);
        Assert.True(first.Notified);
        Assert.True(first.HistoryConfirmed);
        Assert.Equal("4.2.1", first.Version);
        Assert.Equal("stable", first.Channel);
        Assert.Single(dispatcher.Delivered);
        Assert.Equal("eo-update://open?version=4.2.1&channel=stable", dispatcher.Delivered[0].LaunchUri);

        // 2. Within 4h interval -> Throttled without querying PWF Auth
        int probesAfterFirst = discovery.ProbeCount;
        clock = clock.AddHours(1);
        var throttled = await engine.CheckAndNotifyAsync(forceCheck: false, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Throttled", throttled.Status);
        Assert.Equal(probesAfterFirst, discovery.ProbeCount);

        // 3. After 4h interval expires -> queries PWF Auth, suppresses duplicate toast for v4.2.1 (stable)
        clock = clock.AddHours(5);
        var dup = await engine.CheckAndNotifyAsync(forceCheck: false, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("DuplicateSuppressed", dup.Status);
        Assert.False(dup.Notified);
        Assert.Single(dispatcher.Delivered);

        // 4. Newer release 4.2.2 publishes on Beta -> notifies cleanly
        discovery.Handlers["beta"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.2", "beta")
        };
        clock = clock.AddHours(5);
        var nextRelease = await engine.CheckAndNotifyAsync(forceCheck: false, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Notified", nextRelease.Status);
        Assert.Equal("4.2.2", nextRelease.Version);
        Assert.Equal("beta", nextRelease.Channel);
        Assert.Equal(2, dispatcher.Delivered.Count);

        // 5. After upgrading to 4.2.2, server says UpToDate -> LastNotified* is cleared cleanly
        discovery.Handlers.Clear();
        var upgradedEngine = new UpdateNotificationEngine(
            dispatcher,
            discovery,
            statePath,
            ctxPath,
            logPath,
            installedVersionOverride: "4.2.2",
            utcNowProvider: () => clock);
        var upToDate = await upgradedEngine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("UpToDate", upToDate.Status);
        Assert.Null(upgradedEngine.LoadState().LastNotifiedVersion);
    }

    [Fact]
    public async Task ExponentialBackoff_AndRecoveryAfterOfflineFailure_WorkWithoutLosingUpdates()
    {
        DateTimeOffset clock = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        string ctxPath = WriteContext("retry", licensed: true, installedVersion: "4.2.0");
        string statePath = Path.Combine(_tempRoot, "retry", "state.json");
        string logPath = Path.Combine(_tempRoot, "retry", "notifier.log");

        var dispatcher = new FakeToastDispatcher();
        bool simulateOffline = true;
        var discovery = new FakeDiscoverySource
        {
            DefaultHandler = _ => new ChannelDiscoveryProbeResult
            {
                RequestSucceeded = !simulateOffline,
                ErrorCode = simulateOffline ? "NETWORK_EXCEPTION" : null,
                ErrorMessage = simulateOffline ? "DNS offline" : null,
                UpdateAvailable = false
            }
        };
        discovery.Handlers["stable"] = _ => simulateOffline
            ? new ChannelDiscoveryProbeResult { RequestSucceeded = false, ErrorCode = "NETWORK_EXCEPTION", ErrorMessage = "DNS offline" }
            : new ChannelDiscoveryProbeResult { RequestSucceeded = true, UpdateAvailable = true, Update = MakePayload("4.2.1", "stable") };

        var engine = new UpdateNotificationEngine(
            dispatcher,
            discovery,
            statePath,
            ctxPath,
            logPath,
            installedVersionOverride: "4.2.0",
            utcNowProvider: () => clock);

        // Failure #1 -> 5m backoff
        var f1 = await engine.CheckAndNotifyAsync(false, false, false);
        Assert.Equal("OfflineOrFailed", f1.Status);
        Assert.Equal(1, engine.LoadState().ConsecutiveFailures);

        clock = clock.AddMinutes(3);
        Assert.Equal("Throttled", (await engine.CheckAndNotifyAsync(false, false, false)).Status);

        // Failure #2 after 5m -> 15m backoff
        clock = clock.AddMinutes(3);
        var f2 = await engine.CheckAndNotifyAsync(false, false, false);
        Assert.Equal("OfflineOrFailed", f2.Status);
        Assert.Equal(2, engine.LoadState().ConsecutiveFailures);

        clock = clock.AddMinutes(10);
        Assert.Equal("Throttled", (await engine.CheckAndNotifyAsync(false, false, false)).Status);

        // Network returns after 15m -> succeeds and resets ConsecutiveFailures
        clock = clock.AddMinutes(6);
        simulateOffline = false;
        var recovered = await engine.CheckAndNotifyAsync(false, false, false);
        Assert.Equal("Notified", recovered.Status);
        Assert.Equal(0, engine.LoadState().ConsecutiveFailures);
        Assert.Single(dispatcher.Delivered);
        Assert.True(File.Exists(logPath));
    }

    [Fact]
    public async Task DeliveryConfirmation_NeverMarksDeliveredOnFailure_AndRespectsLicenseSettingsSkipRollout()
    {
        DateTimeOffset clock = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        string ctxPath = WriteContext("gates", licensed: true, installedVersion: "4.2.0");
        string statePath = Path.Combine(_tempRoot, "gates", "state.json");
        string logPath = Path.Combine(_tempRoot, "gates", "notifier.log");

        // 1. OS suppression prevents marking as delivered
        var dispatcher = new FakeToastDispatcher
        {
            ShouldSucceed = false,
            Method = "SuppressedByOsUserSettings",
            Diagnostic = "Disabled for user."
        };
        var discovery = new FakeDiscoverySource();
        discovery.Handlers["stable"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.1", "stable", mandatory: false)
        };

        var engine = new UpdateNotificationEngine(dispatcher, discovery, statePath, ctxPath, logPath, "4.2.0", utcNowProvider: () => clock);
        var suppressed = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("SuppressedByOsSettings", suppressed.Status);
        Assert.False(suppressed.Notified);
        Assert.Null(engine.LoadState().LastNotifiedVersion);

        // 2. Transient WinRT delivery failure -> records failure, never marks delivered, retries later and succeeds!
        dispatcher.Method = "WinRTToastFailed";
        dispatcher.Diagnostic = "Simulated WPN 0x803E0105 failure";
        var failed = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("DeliveryFailed", failed.Status);
        Assert.Null(engine.LoadState().LastNotifiedVersion);

        // Re-enable delivery -> succeeds immediately because failure didn't suppress future delivery!
        dispatcher.ShouldSucceed = true;
        dispatcher.Method = "WinRTToast";
        var ok = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Notified", ok.Status);
        Assert.Equal("4.2.1", engine.LoadState().LastNotifiedVersion);

        // 3. Respects notification setting toggle OFF
        WriteContext("gates", licensed: true, installedVersion: "4.2.0", notificationsEnabled: false);
        var disabledRes = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("NotificationsDisabled", disabledRes.Status);

        // 4. Respects skipped optional version, while mandatory overrides skip
        WriteContext("gates", licensed: true, installedVersion: "4.2.0", skippedVersion: "4.2.2", notificationsEnabled: true);
        discovery.Handlers["stable"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.2", "stable", mandatory: false)
        };
        var skippedRes = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("SkippedByUser", skippedRes.Status);

        discovery.Handlers["stable"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.2", "stable", mandatory: true)
        };
        var mandRes = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Notified", mandRes.Status);
        Assert.Equal("4.2.2", mandRes.Version);

        // 5. Respects 0% rollout deferral + incompatible minimum version
        discovery.Handlers["stable"] = _ => new ChannelDiscoveryProbeResult
        {
            RequestSucceeded = true,
            UpdateAvailable = true,
            Update = MakePayload("4.2.3", "stable", mandatory: false, rollout: 0)
        };
        var rolloutHeld = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("IneligibleOrDeferred", rolloutHeld.Status);

        // 6. Respects unlicensed state
        WriteContext("gates", licensed: false, installedVersion: "4.2.0");
        var unlicRes = await engine.CheckAndNotifyAsync(forceCheck: true, acquireCrossProcessMutex: false, ensureRegistration: false);
        Assert.Equal("Unlicensed", unlicRes.Status);
        Assert.Null(engine.LoadState().LastNotifiedVersion);
    }

    [Fact]
    public void Scheduler_Recovery_SetupIss_AndRegistrar_EnforceCleanTasksAndNoDuplicateShortcuts()
    {
        string xml = UpdateCheckScheduler.BuildTaskXml(@"C:\Program Files\Error Optimizer V4\ErrorOptimizerUpdateNotifier.exe");
        var doc = XDocument.Parse(xml);
        string Val(string name) => doc.Descendants().First(e => e.Name.LocalName == name).Value;

        Assert.Equal(@"C:\Program Files\Error Optimizer V4\ErrorOptimizerUpdateNotifier.exe", Val("Command"));
        Assert.Equal("--check", Val("Arguments"));
        Assert.Equal("InteractiveToken", Val("LogonType"));
        Assert.Equal("LeastPrivilege", Val("RunLevel"));
        Assert.Equal("S-1-5-32-545", Val("GroupId"));
        Assert.Equal("false", Val("RunOnlyIfNetworkAvailable")); // Never block offline/VPN tasks at NLA gate!
        Assert.Contains("LogonTrigger", doc.Descendants().Select(e => e.Name.LocalName));
        Assert.Contains("TimeTrigger", doc.Descendants().Select(e => e.Name.LocalName));

        var prevRunner = UpdateCheckScheduler.RunnerOverride;
        var registeredTasks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            UpdateCheckScheduler.RunnerOverride = args =>
            {
                if (args.StartsWith("/query ", StringComparison.OrdinalIgnoreCase))
                {
                    string tn = args.Split('"')[1];
                    return registeredTasks.TryGetValue(tn, out string? existingXml)
                        ? (0, existingXml)
                        : (1, string.Empty);
                }
                if (args.StartsWith("/create ", StringComparison.OrdinalIgnoreCase))
                {
                    string[] quoted = args.Split('"');
                    string tn = quoted[1];
                    string xmlFile = quoted[3];
                    registeredTasks[tn] = File.ReadAllText(xmlFile);
                    return (0, "SUCCESS");
                }
                if (args.StartsWith("/delete ", StringComparison.OrdinalIgnoreCase))
                {
                    string tn = args.Split('"')[1];
                    registeredTasks.Remove(tn);
                    return (0, "SUCCESS");
                }
                return (0, string.Empty);
            };

            string tempHostExe = Path.Combine(_tempRoot, "ERROR OPTIMIZER V4 Standalone.exe");
            string tempNotifierExe = Path.Combine(_tempRoot, "ErrorOptimizerUpdateNotifier.exe");
            File.WriteAllText(tempHostExe, "STUB-HOST");
            File.WriteAllText(tempNotifierExe, "STUB-NOTIFIER");

            // Seed obsolete task name + stale NLA-gated task pointing to non-existent folder -> verifies recovery & cleanup!
            registeredTasks["ErrorOptimizerUpdateCheck"] = "<Task />";
            registeredTasks[UpdateCheckScheduler.TaskName] = $@"<Task xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task""><Principals><Principal><RunLevel>HighestAvailable</RunLevel></Principal></Principals><Settings><Enabled>true</Enabled><RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable></Settings><Actions><Exec><Command>C:\OldMovedFolder\ErrorOptimizerUpdateNotifier.exe</Command><Arguments>--eo-check-updates</Arguments></Exec></Actions></Task>";

            Assert.True(UpdateCheckScheduler.EnsureRegistered(tempHostExe));
            Assert.False(registeredTasks.ContainsKey("ErrorOptimizerUpdateCheck"));

            var queried = UpdateCheckScheduler.Query();
            Assert.True(UpdateCheckScheduler.IsHealthyTask(queried, tempNotifierExe));

            // Windows schtasks /query /xml omits <RunLevel> when it is LeastPrivilege (default) -> must remain healthy without recreating!
            registeredTasks[UpdateCheckScheduler.TaskName] = $@"<Task xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task""><Triggers><LogonTrigger /><TimeTrigger /></Triggers><Principals><Principal><UserId>S-1-5-21-1001</UserId><LogonType>InteractiveToken</LogonType></Principal></Principals><Settings><Enabled>true</Enabled></Settings><Actions><Exec><Command>{tempNotifierExe}</Command><Arguments>--check</Arguments></Exec></Actions></Task>";
            var omittedRunLevelQuery = UpdateCheckScheduler.Query();
            Assert.Equal("", omittedRunLevelQuery.RunLevel);
            Assert.True(UpdateCheckScheduler.IsHealthyTask(omittedRunLevelQuery, tempNotifierExe));

            Assert.True(UpdateCheckScheduler.Unregister());
            Assert.False(UpdateCheckScheduler.Query().Exists);
        }
        finally
        {
            UpdateCheckScheduler.RunnerOverride = prevRunner;
        }

        // Verify Start Menu non-duplication + icon materialization + installer contract
        string standaloneDir = Path.Combine(_tempRoot, "StandaloneDrop");
        string iconDir = Path.Combine(_tempRoot, "Icons");
        string userStartMenu = Path.Combine(_tempRoot, "UserPrograms");
        string commonStartMenu = Path.Combine(_tempRoot, "CommonPrograms");
        Directory.CreateDirectory(standaloneDir);

        string stubHost = Path.Combine(standaloneDir, "ERROR OPTIMIZER V4 Standalone.exe");
        string stubNotifier = Path.Combine(standaloneDir, "ErrorOptimizerUpdateNotifier.exe");
        File.WriteAllText(stubHost, "STUB");
        File.WriteAllText(stubNotifier, "STUB");

        string ico = UpdateNotificationRegistrar.ResolveOrMaterializeIconPath(stubHost, stubNotifier, iconDir);
        Assert.True(File.Exists(ico));

        Assert.True(UpdateNotificationRegistrar.EnsureStartMenuIdentityWithoutDuplicates(
            stubHost, ico, userProgramsDirOverride: userStartMenu, commonProgramsDirOverride: commonStartMenu));
        string userLnk = Path.Combine(userStartMenu, UpdateNotificationRegistrar.ShortcutFileName);
        Assert.True(File.Exists(userLnk));

        // When a common Start Menu shortcut exists targeting the same host EXE, redundant per-user shortcut is cleaned up
        string commonGroupDir = Path.Combine(commonStartMenu, UpdateNotificationRegistrar.DisplayName);
        Directory.CreateDirectory(commonGroupDir);
        string commonLnk = Path.Combine(commonGroupDir, UpdateNotificationRegistrar.ShortcutFileName);
        Assert.True(UpdateNotificationRegistrar.WriteShortcutWithAumid(commonLnk, stubHost, ico));
        Assert.True(UpdateNotificationRegistrar.EnsureStartMenuIdentityWithoutDuplicates(
            stubHost, ico, userProgramsDirOverride: userStartMenu, commonProgramsDirOverride: commonStartMenu));
        Assert.False(File.Exists(userLnk));

        // Verify protocol parsing rejects untrusted URIs
        string uri = UpdateNotificationProtocol.BuildOpenUpdatesUri("4.2.1", "alpha");
        Assert.Equal("eo-update://open?version=4.2.1&channel=alpha", uri);
        Assert.True(UpdateNotificationProtocol.TryParseOpenUpdatesUri(uri, out string pv, out string pc));
        Assert.Equal("4.2.1", pv);
        Assert.Equal("alpha", pc);
        Assert.False(UpdateNotificationProtocol.TryParseOpenUpdatesUri("https://evil.example/open", out _, out _));
        Assert.False(UpdateNotificationProtocol.TryParseOpenUpdatesUri("eo-update://open?version=../../x", out _, out _));

        // Verify Setup.iss & manifest contracts
        var repoDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (repoDir != null && !File.Exists(Path.Combine(repoDir.FullName, "ErrorOptimizerSetup.iss")))
            repoDir = repoDir.Parent;
        Assert.NotNull(repoDir);
        string setup = File.ReadAllText(Path.Combine(repoDir!.FullName, "ErrorOptimizerSetup.iss"));
        Assert.Contains("--register-update-notifications", setup);
        Assert.Contains("--unregister-update-notifications", setup);
        Assert.Contains("ErrorOptimizerUpdateNotifier.exe", setup);
        Assert.Contains("ErrorOptimizerUpdateCheck", setup);
    }
}
