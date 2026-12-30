#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.IPC.Contracts;
using PWFAuth;

namespace BiosOptimizer.Core.Implementations.Updates.Notifications;

public sealed class ChannelDiscoveryProbeResult
{
    public bool RequestSucceeded { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool UpdateAvailable { get; init; }
    public PwfUpdatePayload? Update { get; init; }
}

public interface IUpdateNotificationDiscoverySource
{
    Task<ChannelDiscoveryProbeResult> ProbeChannelAsync(string installedVersion, string channel, CancellationToken ct);
}

/// <summary>
/// Authoritative PWF Auth release discovery source using the official <see cref="PwfClient"/>
/// SDK and shared <see cref="PwfUpdateResponseParser"/>.
/// </summary>
public sealed class PwfAuthNotificationDiscoverySource : IUpdateNotificationDiscoverySource
{
    private readonly TimeSpan _timeout;

    public PwfAuthNotificationDiscoverySource(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? UpdateNotificationEngine.DefaultNetworkTimeout;
    }

    public async Task<ChannelDiscoveryProbeResult> ProbeChannelAsync(string installedVersion, string channel, CancellationToken ct)
    {
        string? secret = PwfAppSecretResolver.Resolve();
        if (string.IsNullOrWhiteSpace(secret))
        {
            return new ChannelDiscoveryProbeResult
            {
                RequestSucceeded = false,
                ErrorCode = "APP_SECRET_UNAVAILABLE",
                ErrorMessage = "PWF Auth App Secret is not configured."
            };
        }

        using var httpClient = new HttpClient { Timeout = _timeout };
        var options = new PwfClientOptions
        {
            AppSecret = secret,
            RaiseEventsOnCapturedContext = false
        };
        options.Validate();
        Uri baseUri = Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var parsed)
            ? parsed
            : new Uri("https://pwfauth.com", UriKind.Absolute);

        var client = new PwfClient(options, httpClient);
        try
        {
            PwfResponse resp = await client.CheckUpdateAsync(installedVersion, channel, ct).ConfigureAwait(false);
            PwfUpdateCheckOutcome parsedOutcome = PwfUpdateResponseParser.ParseUpdateResponse(resp, channel, baseUri);
            return new ChannelDiscoveryProbeResult
            {
                RequestSucceeded = parsedOutcome.Success,
                ErrorCode = parsedOutcome.ErrorCode,
                ErrorMessage = parsedOutcome.Message,
                UpdateAvailable = parsedOutcome.UpdateAvailable,
                Update = parsedOutcome.Update
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ChannelDiscoveryProbeResult
            {
                RequestSucceeded = false,
                ErrorCode = "NETWORK_EXCEPTION",
                ErrorMessage = ex.Message
            };
        }
    }
}

/// <summary>
/// Authoritative, single-source-of-truth background update notification engine used identically
/// by <c>ErrorOptimizerUpdateNotifier.exe</c> and unit tests.
/// Handles locking, interval + exponential retry backoff, licensing/channel/rollout/compatibility/skip/settings
/// gates, confirmed toast delivery, registration recovery, and bounded rotating diagnostics.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UpdateNotificationEngine
{
    internal const string WorkerMutexName = @"Local\ErrorOptimizerV4_UpdateCheckWorker_v2";
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(4);
    public static readonly TimeSpan DefaultNetworkTimeout = TimeSpan.FromSeconds(25);
    private const int MaxLogFileBytes = 256 * 1024;

    private static readonly TimeSpan[] FailureBackoffSchedule =
    {
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IUpdateToastDispatcher _dispatcher;
    private readonly IUpdateNotificationDiscoverySource _discovery;
    private readonly string _stateFilePath;
    private readonly string? _contextPathOverride;
    private readonly string? _logFilePath;
    private readonly string? _installedVersionOverride;
    private readonly string? _preferredExePath;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _allowNonHttpsInTests;

    public string StateFilePath => _stateFilePath;

    public UpdateNotificationEngine(
        IUpdateToastDispatcher dispatcher,
        IUpdateNotificationDiscoverySource? discovery = null,
        string? stateFilePathOverride = null,
        string? contextPathOverride = null,
        string? logFilePathOverride = null,
        string? installedVersionOverride = null,
        string? preferredExePath = null,
        Func<DateTimeOffset>? utcNowProvider = null,
        bool allowNonHttpsInTests = false)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _discovery = discovery ?? new PwfAuthNotificationDiscoverySource(DefaultNetworkTimeout);
        _stateFilePath = !string.IsNullOrWhiteSpace(stateFilePathOverride)
            ? stateFilePathOverride!
            : ResolveDefaultUserStatePath();
        _contextPathOverride = contextPathOverride;
        _logFilePath = logFilePathOverride ?? ResolveDefaultLogPath();
        _installedVersionOverride = installedVersionOverride;
        _preferredExePath = preferredExePath ?? Environment.ProcessPath;
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _allowNonHttpsInTests = allowNonHttpsInTests;
    }

    public static string ResolveDefaultUserStatePath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "ErrorOptimizer", "update_notification_state.json");
    }

    public static string ResolveDefaultLogPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "ErrorOptimizer", "logs", "update_notifier.log");
    }

    public async Task<UpdateNotificationCheckResult> CheckAndNotifyAsync(
        bool forceCheck = false,
        bool acquireCrossProcessMutex = true,
        bool ensureRegistration = true,
        CancellationToken ct = default)
    {
        Mutex? mutex = null;
        bool ownsMutex = false;

        try
        {
            if (acquireCrossProcessMutex)
            {
                mutex = new Mutex(false, WorkerMutexName);
                try { ownsMutex = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { ownsMutex = true; }

                if (!ownsMutex)
                {
                    return new UpdateNotificationCheckResult
                    {
                        Status = "AlreadyRunning",
                        Message = "Another update notification check is already running."
                    };
                }
            }

            if (ensureRegistration)
            {
                EnsureRegistrationAndScheduleRecovered();
            }

            DateTimeOffset now = _utcNow();
            UpdateNotificationUserState state = LoadState();

            if (!forceCheck && ShouldThrottle(state, now, out string throttleReason))
            {
                return new UpdateNotificationCheckResult
                {
                    Status = "Throttled",
                    Version = state.LastNotifiedVersion,
                    Channel = state.LastNotifiedChannel,
                    Message = throttleReason
                };
            }

            if (!UpdateNotificationContextStore.TryLoad(out var ctx, _contextPathOverride) || ctx == null)
            {
                return FinishWithoutFailureIncrement(state, now, "ContextUnavailable",
                    "Update notification context is not initialized yet. Open ERROR OPTIMIZER V4 once to sync license status.");
            }

            if (!ctx.IsLicensedActive)
            {
                ClearNotifiedState(state);
                return FinishWithoutFailureIncrement(state, now, "Unlicensed",
                    "Update notifications require an active license.");
            }

            bool notificationsEnabled = ResolveNotificationsEnabled(ctx);
            if (!notificationsEnabled)
            {
                return FinishWithoutFailureIncrement(state, now, "NotificationsDisabled",
                    "Update notifications are disabled in application settings.");
            }

            string installedVersion = ResolveEffectiveInstalledVersion(ctx);
            ClearNotifiedIfCaughtUp(state, installedVersion);

            string preferredChannel = UpdateVersionHelper.NormalizeChannel(ctx.SelectedChannel);
            var channelsToProbe = new List<string>(3) { preferredChannel };
            foreach (string ch in PwfUpdateDiscoveryClient.SupportedChannels)
            {
                if (!channelsToProbe.Contains(ch, StringComparer.OrdinalIgnoreCase))
                    channelsToProbe.Add(ch);
            }

            using var opCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            opCts.CancelAfter(DefaultNetworkTimeout);

            bool anySucceeded = false;
            bool sessionEndedByServer = false;
            string? lastError = null;
            PwfUpdatePayload? bestCandidate = null;
            string bestChannel = preferredChannel;
            string? deferralReason = null;

            foreach (string probeChannel in channelsToProbe)
            {
                ChannelDiscoveryProbeResult probe;
                try
                {
                    probe = await _discovery.ProbeChannelAsync(installedVersion, probeChannel, opCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lastError = "PWF Auth update check timed out.";
                    continue;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    continue;
                }

                if (!probe.RequestSucceeded)
                {
                    lastError = probe.ErrorMessage ?? $"PWF Auth returned error '{probe.ErrorCode}'.";
                    if (string.Equals(probe.ErrorCode, PwfErrorCodes.SessionExpired, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(probe.ErrorCode, "LICENSE_REVOKED", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(probe.ErrorCode, "LICENSE_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(probe.ErrorCode, "INVALID_LICENSE", StringComparison.OrdinalIgnoreCase))
                    {
                        sessionEndedByServer = true;
                        break;
                    }
                    continue;
                }

                anySucceeded = true;
                if (!probe.UpdateAvailable || probe.Update == null)
                    continue;

                PwfUpdatePayload candidate = probe.Update;
                if (!PwfUpdateDiscoveryClient.TryValidatePwfUpdatePayload(candidate, installedVersion, _allowNonHttpsInTests, out string valErr))
                {
                    deferralReason ??= valErr;
                    continue;
                }
                if (!PwfUpdateDiscoveryClient.IsMatchingChannel(candidate.Channel, probeChannel))
                {
                    deferralReason ??= $"Cross-channel mismatch ('{candidate.Channel}' on '{probeChannel}').";
                    continue;
                }

                string deviceSeed = string.IsNullOrWhiteSpace(ctx.DeviceId) ? Environment.MachineName : ctx.DeviceId!;
                if (!PwfUpdateDiscoveryClient.CheckCompatibilityAndRollout(
                        candidate,
                        installedVersion,
                        deviceSeed,
                        out bool compatible,
                        out string? compatReason,
                        out bool rolloutDeferred,
                        out _))
                {
                    deferralReason ??= compatReason ?? (rolloutDeferred ? "Deferred by staged rollout." : "Incompatible with this system.");
                    continue;
                }

                string candVer = candidate.Version.Trim();
                if (UpdateVersionHelper.CompareVersions(installedVersion, candVer) >= 0)
                    continue;

                bool candMandatory = candidate.IsMandatory || UpdateVersionHelper.IsScheduledMandatoryReached(candidate.ScheduledMandatoryAtUtc);
                if (!string.IsNullOrWhiteSpace(ctx.SkippedVersion) &&
                    string.Equals(ctx.SkippedVersion, candVer, StringComparison.OrdinalIgnoreCase) &&
                    !candMandatory)
                {
                    deferralReason ??= $"Version {candVer} was skipped by user preference.";
                    continue;
                }

                if (bestCandidate == null)
                {
                    bestCandidate = candidate;
                    bestChannel = probeChannel;
                }
                else
                {
                    bool bestMandatory = bestCandidate.IsMandatory || UpdateVersionHelper.IsScheduledMandatoryReached(bestCandidate.ScheduledMandatoryAtUtc);
                    int cmp = UpdateVersionHelper.CompareVersions(candVer, bestCandidate.Version.Trim());
                    if ((candMandatory && !bestMandatory) || (candMandatory == bestMandatory && cmp > 0))
                    {
                        bestCandidate = candidate;
                        bestChannel = probeChannel;
                    }
                }
            }

            if (sessionEndedByServer)
            {
                ClearNotifiedState(state);
                return FinishWithoutFailureIncrement(state, now, "UnlicensedOrSessionEnded",
                    lastError ?? "License validation required.");
            }

            if (!anySucceeded)
            {
                state.LastCheckAttemptUtc = now;
                state.ConsecutiveFailures++;
                TimeSpan backoff = ComputeBackoffDelay(state.ConsecutiveFailures);
                state.NextRetryAfterUtc = now + backoff;
                state.LastCheckStatus = "OfflineOrFailed";
                state.LastError = lastError ?? "Failed to reach PWF Auth update API.";
                state.LastDiagnostic = $"Attempt #{state.ConsecutiveFailures} failed; next retry after {backoff.TotalMinutes:F0}m: {state.LastError}";
                SaveState(state);
                WriteDiagnosticLog($"[WARN] {state.LastCheckStatus}: {state.LastDiagnostic}");
                return new UpdateNotificationCheckResult
                {
                    Status = "OfflineOrFailed",
                    Message = state.LastError
                };
            }

            // Successful PWF Auth check.
            state.LastCheckAttemptUtc = now;
            state.LastSuccessfulCheckUtc = now;
            state.NextRetryAfterUtc = null;
            state.ConsecutiveFailures = 0;
            state.LastError = null;

            if (bestCandidate == null)
            {
                if (deferralReason == null)
                    ClearNotifiedState(state);

                string status = deferralReason != null && deferralReason.Contains("skipped", StringComparison.OrdinalIgnoreCase)
                    ? "SkippedByUser"
                    : (deferralReason != null ? "IneligibleOrDeferred" : "UpToDate");
                string msg = deferralReason ?? $"Installed v{installedVersion} is up to date.";
                state.LastCheckStatus = status;
                state.LastDiagnostic = msg;
                SaveState(state);
                WriteDiagnosticLog($"[INFO] {status}: {msg}");
                return new UpdateNotificationCheckResult
                {
                    Status = status,
                    Channel = preferredChannel,
                    Message = msg
                };
            }

            string targetVersion = bestCandidate.Version.Trim();
            if (string.Equals(state.LastNotifiedVersion, targetVersion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state.LastNotifiedChannel, bestChannel, StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"Update v{targetVersion} ({bestChannel}) already delivered to this user.";
                state.LastCheckStatus = "DuplicateSuppressed";
                state.LastDiagnostic = msg;
                SaveState(state);
                WriteDiagnosticLog($"[INFO] DuplicateSuppressed: {msg}");
                return new UpdateNotificationCheckResult
                {
                    Status = "DuplicateSuppressed",
                    Version = targetVersion,
                    Channel = bestChannel,
                    Message = msg
                };
            }

            UpdateToastMessage toastMsg = BuildToastMessage(bestCandidate, targetVersion, bestChannel);
            ToastDeliveryResult delivery = _dispatcher.Deliver(toastMsg);

            if (delivery.Succeeded)
            {
                state.LastNotifiedVersion = targetVersion;
                state.LastNotifiedChannel = bestChannel;
                state.LastNotifiedUtc = now;
                state.LastDeliveryMethod = delivery.Method;
                state.LastDeliveryHistoryVerified = delivery.HistoryConfirmed;
                state.LastNotifiedTitle = toastMsg.Title;
                state.LastCheckStatus = "Notified";
                state.LastError = null;
                state.LastDiagnostic = delivery.Diagnostic;
                SaveState(state);
                WriteDiagnosticLog($"[OK] Notified v{targetVersion} ({bestChannel}) via {delivery.Method} (history={delivery.HistoryConfirmed}, recovered={delivery.RegistrationRecovered}): {delivery.Diagnostic}");

                return new UpdateNotificationCheckResult
                {
                    Status = "Notified",
                    Notified = true,
                    HistoryConfirmed = delivery.HistoryConfirmed,
                    Version = targetVersion,
                    Channel = bestChannel,
                    DeliveryMethod = delivery.Method,
                    Message = delivery.Diagnostic
                };
            }

            // Delivery failed or suppressed: NEVER mark LastNotifiedVersion so future retries can succeed!
            bool isOsSuppressed = delivery.Method.StartsWith("SuppressedByOs", StringComparison.Ordinal);
            string failStatus = isOsSuppressed ? "SuppressedByOsSettings" : "DeliveryFailed";
            if (!isOsSuppressed)
            {
                state.ConsecutiveFailures++;
                state.NextRetryAfterUtc = now + ComputeBackoffDelay(state.ConsecutiveFailures);
            }
            state.LastCheckStatus = failStatus;
            state.LastDeliveryMethod = delivery.Method;
            state.LastDeliveryHistoryVerified = false;
            state.LastError = delivery.Diagnostic;
            state.LastDiagnostic = delivery.Diagnostic;
            SaveState(state);
            WriteDiagnosticLog($"[WARN] {failStatus} ({delivery.Method}): {delivery.Diagnostic}");

            return new UpdateNotificationCheckResult
            {
                Status = failStatus,
                Notified = false,
                Version = targetVersion,
                Channel = bestChannel,
                DeliveryMethod = delivery.Method,
                Message = delivery.Diagnostic
            };
        }
        finally
        {
            if (mutex != null)
            {
                if (ownsMutex)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex.Dispose();
            }
        }
    }

    public static TimeSpan ComputeBackoffDelay(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0)
            return DefaultCheckInterval;
        int idx = Math.Min(consecutiveFailures - 1, FailureBackoffSchedule.Length - 1);
        return FailureBackoffSchedule[idx];
    }

    internal static UpdateToastMessage BuildToastMessage(PwfUpdatePayload upd, string targetVersion, string channel)
    {
        bool isMandatory = upd.IsMandatory || UpdateVersionHelper.IsScheduledMandatoryReached(upd.ScheduledMandatoryAtUtc);
        string title = !string.IsNullOrWhiteSpace(upd.NotificationTitle)
            ? upd.NotificationTitle!.Trim()
            : (isMandatory
                ? $"Critical Update v{targetVersion} Available"
                : $"ERROR OPTIMIZER V4 v{targetVersion} Available");

        string chanNorm = UpdateVersionHelper.NormalizeChannel(channel);
        string chanDisplay = chanNorm switch
        {
            "beta" => "Beta",
            "alpha" => "Alpha",
            _ => "Stable"
        };

        string body = !string.IsNullOrWhiteSpace(upd.NotificationMessage)
            ? upd.NotificationMessage!.Trim()
            : (!string.IsNullOrWhiteSpace(upd.Changelog)
                ? $"New {chanDisplay} release (v{targetVersion}). {TruncateOneLine(upd.Changelog)}"
                : $"A new {chanDisplay} release (v{targetVersion}) is ready to install.");

        return new UpdateToastMessage
        {
            Version = targetVersion,
            Channel = chanNorm,
            Title = title,
            Body = body,
            Changelog = upd.Changelog ?? string.Empty,
            IsMandatory = isMandatory,
            Classification = isMandatory ? UpdateClassification.CriticalSecurity : UpdateClassification.Optional,
            LaunchUri = UpdateNotificationProtocol.BuildOpenUpdatesUri(targetVersion, chanNorm)
        };
    }

    private UpdateNotificationCheckResult FinishWithoutFailureIncrement(
        UpdateNotificationUserState state,
        DateTimeOffset now,
        string status,
        string message)
    {
        state.LastCheckAttemptUtc = now;
        state.LastCheckStatus = status;
        state.LastDiagnostic = message;
        SaveState(state);
        WriteDiagnosticLog($"[INFO] {status}: {message}");
        return new UpdateNotificationCheckResult
        {
            Status = status,
            Message = message
        };
    }

    private string ResolveEffectiveInstalledVersion(UpdateNotificationContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(_installedVersionOverride))
            return _installedVersionOverride!.Trim();

        var (hostExe, _) = UpdateNotificationRegistrar.ResolveExecutablePair(_preferredExePath);
        if (!string.IsNullOrWhiteSpace(hostExe) && File.Exists(hostExe))
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(hostExe);
                string? raw = fvi.ProductVersion ?? fvi.FileVersion;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    int plus = raw.IndexOf('+');
                    string clean = plus > 0 ? raw[..plus].Trim() : raw.Trim();
                    if (UpdateVersionHelper.TryParseVersion(clean, out _))
                        return clean;
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(ctx.InstalledVersion) && UpdateVersionHelper.TryParseVersion(ctx.InstalledVersion, out _))
            return ctx.InstalledVersion.Trim();

        return UpdateVersionHelper.ResolveCurrentAppVersion();
    }

    private bool ResolveNotificationsEnabled(UpdateNotificationContext ctx)
    {
        if (!ctx.NotificationsEnabled)
            return false;

        // Also check per-user settings.json when testing production path without context override.
        if (string.IsNullOrWhiteSpace(_contextPathOverride))
        {
            try
            {
                string settingsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ErrorOptimizer",
                    "settings.json");
                if (File.Exists(settingsPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    if (doc.RootElement.TryGetProperty("updateNotificationsEnabled", out var el) &&
                        el.ValueKind == JsonValueKind.False)
                    {
                        return false;
                    }
                }
            }
            catch { }
        }

        return true;
    }

    private void EnsureRegistrationAndScheduleRecovered()
    {
        try
        {
            if (!UpdateNotificationRegistrar.IsRegisteredForCurrentUser())
                UpdateNotificationRegistrar.EnsureRegistered(_preferredExePath, forceRefresh: true);

            string? expectedNotifier = UpdateCheckScheduler.ResolveNotifierExePath(_preferredExePath);
            if (!string.IsNullOrWhiteSpace(expectedNotifier))
            {
                var currentTask = UpdateCheckScheduler.Query();
                if (!UpdateCheckScheduler.IsHealthyTask(currentTask, expectedNotifier))
                    UpdateCheckScheduler.EnsureRegistered(_preferredExePath);
            }
        }
        catch (Exception ex)
        {
            WriteDiagnosticLog($"[WARN] Registration recovery notice: {ex.Message}");
        }
    }

    private static bool ShouldThrottle(UpdateNotificationUserState state, DateTimeOffset now, out string reason)
    {
        if (state.ConsecutiveFailures > 0 && state.NextRetryAfterUtc.HasValue)
        {
            if (now < state.NextRetryAfterUtc.Value)
            {
                TimeSpan rem = state.NextRetryAfterUtc.Value - now;
                reason = $"Retry backoff active ({Math.Ceiling(rem.TotalMinutes)}m remaining).";
                return true;
            }
        }
        else if (state.LastSuccessfulCheckUtc.HasValue)
        {
            TimeSpan elapsed = now - state.LastSuccessfulCheckUtc.Value;
            if (elapsed >= TimeSpan.Zero && elapsed < DefaultCheckInterval)
            {
                reason = $"Checked {(int)elapsed.TotalMinutes}m ago; next scheduled check in {(DefaultCheckInterval - elapsed).TotalMinutes:F0}m.";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    private static void ClearNotifiedIfCaughtUp(UpdateNotificationUserState state, string installedVersion)
    {
        if (!string.IsNullOrWhiteSpace(state.LastNotifiedVersion) &&
            !string.IsNullOrWhiteSpace(installedVersion) &&
            UpdateVersionHelper.CompareVersions(installedVersion, state.LastNotifiedVersion) >= 0)
        {
            ClearNotifiedState(state);
        }
    }

    private static void ClearNotifiedState(UpdateNotificationUserState state)
    {
        state.LastNotifiedVersion = null;
        state.LastNotifiedChannel = null;
        state.LastNotifiedUtc = null;
        state.LastDeliveryMethod = null;
        state.LastDeliveryHistoryVerified = false;
        state.LastNotifiedTitle = null;
    }

    private static string TruncateOneLine(string raw)
    {
        string single = string.Join(" ", raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return single.Length <= 140 ? single : single[..137] + "...";
    }

    public UpdateNotificationUserState LoadState()
    {
        try
        {
            if (!File.Exists(_stateFilePath))
                return new UpdateNotificationUserState();
            return JsonSerializer.Deserialize<UpdateNotificationUserState>(File.ReadAllText(_stateFilePath), JsonOptions)
                   ?? new UpdateNotificationUserState();
        }
        catch
        {
            return new UpdateNotificationUserState();
        }
    }

    public void SaveState(UpdateNotificationUserState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = _stateFilePath + $".{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            if (File.Exists(_stateFilePath))
                File.Replace(tmp, _stateFilePath, null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch { }
    }

    private void WriteDiagnosticLog(string message)
    {
        if (string.IsNullOrWhiteSpace(_logFilePath))
            return;

        try
        {
            string? dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > MaxLogFileBytes)
            {
                string rotated = _logFilePath + ".prev";
                File.Move(_logFilePath, rotated, overwrite: true);
            }

            File.AppendAllText(_logFilePath, $"[{_utcNow():yyyy-MM-dd HH:mm:ss.fffZ}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
