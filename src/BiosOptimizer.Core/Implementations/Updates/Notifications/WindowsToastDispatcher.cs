#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace BiosOptimizer.Core.Implementations.Updates.Notifications;

/// <summary>
/// Real native Windows 10/11 desktop Toast dispatcher via WinRT <c>ToastNotificationManager</c>.
/// Verifies <c>NotificationSetting</c>, waits asynchronously for <c>ToastNotification.Failed</c>
/// settlement, attempts automatic AUMID/shortcut registration recovery once on failure,
/// and inspects <c>ToastNotificationManager.History</c> before reporting confirmed delivery.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsToastDispatcher : IUpdateToastDispatcher
{
    public const string ToastTag = "eo-update-available";
    public const string ToastGroup = "eo-updates";
    private const int FailureSettleTimeoutMs = 1200;

    private readonly string? _preferredExePath;
    private readonly Action<string>? _diagLog;

    public WindowsToastDispatcher(string? preferredExePath = null, Action<string>? diagLog = null)
    {
        _preferredExePath = preferredExePath ?? Environment.ProcessPath;
        _diagLog = diagLog;
    }

    public ToastDeliveryResult Deliver(UpdateToastMessage message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Version))
        {
            return new ToastDeliveryResult
            {
                Succeeded = false,
                Method = "InvalidPayload",
                Diagnostic = "Update notification payload is empty."
            };
        }

        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
        {
            return new ToastDeliveryResult
            {
                Succeeded = false,
                Method = "Session0Blocked",
                Diagnostic = "Interactive user session is required to deliver Windows Toast notifications."
            };
        }

        UpdateNotificationRegistrar.EnsureRegistered(_preferredExePath);

        var firstAttempt = TryShowAndVerify(message);
        if (firstAttempt.Succeeded)
            return firstAttempt;

        // Do not retry if Windows policy/user settings explicitly disabled notifications.
        if (firstAttempt.Method.StartsWith("SuppressedByOs", StringComparison.Ordinal))
            return firstAttempt;

        // Attempt one automatic registration recovery (AUMID, Start Menu shortcut, icon, protocol).
        _diagLog?.Invoke($"First toast attempt failed ({firstAttempt.Diagnostic}); repairing desktop registration and retrying...");
        bool recovered = UpdateNotificationRegistrar.EnsureRegistered(_preferredExePath, forceRefresh: true);
        if (!recovered)
        {
            return firstAttempt;
        }

        var retryAttempt = TryShowAndVerify(message);
        return new ToastDeliveryResult
        {
            Succeeded = retryAttempt.Succeeded,
            Method = retryAttempt.Method,
            HistoryConfirmed = retryAttempt.HistoryConfirmed,
            RegistrationRecovered = true,
            NativeErrorHResult = retryAttempt.NativeErrorHResult,
            Diagnostic = retryAttempt.Succeeded
                ? $"{retryAttempt.Diagnostic} (after registration recovery)"
                : $"Failed after registration recovery: {retryAttempt.Diagnostic}"
        };
    }

    private ToastDeliveryResult TryShowAndVerify(UpdateToastMessage message)
    {
        try
        {
            if (TryGetRegistrySuppression(out string regMethod, out string regReason))
            {
                return new ToastDeliveryResult
                {
                    Succeeded = false,
                    Method = regMethod,
                    Diagnostic = regReason
                };
            }

            var notifier = ToastNotificationManager.CreateToastNotifier(UpdateNotificationRegistrar.AppUserModelId);

            // On unpackaged Win32/.NET desktop apps, notifier.Setting throws 0x80070490 (ERROR_NOT_FOUND)
            // until the app's first toast registers its AUMID in Windows WpnUserService (wpndatabase.db).
            try
            {
                var setting = notifier.Setting;
                if (setting != NotificationSetting.Enabled)
                {
                    string method = setting switch
                    {
                        NotificationSetting.DisabledByGroupPolicy => "SuppressedByOsPolicy",
                        NotificationSetting.DisabledForUser => "SuppressedByOsUserSettings",
                        NotificationSetting.DisabledForApplication => "SuppressedByOsAppSettings",
                        NotificationSetting.DisabledByManifest => "SuppressedByOsManifest",
                        _ => "SuppressedByOsSettings"
                    };
                    return new ToastDeliveryResult
                    {
                        Succeeded = false,
                        Method = method,
                        Diagnostic = $"Windows notifications are disabled ({setting})."
                    };
                }
            }
            catch (Exception settingEx) when (settingEx.HResult == unchecked((int)0x80070490))
            {
                _diagLog?.Invoke("WPN AUMID not yet cached in wpndatabase.db (Setting=0x80070490); proceeding with Show() to bootstrap native toast registration.");
            }

            string xml = BuildToastXml(message);
            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc)
            {
                Tag = ToastTag,
                Group = ToastGroup
            };

            Exception? failedException = null;
            using var failedSignal = new ManualResetEventSlim(false);

            toast.Failed += (_, args) =>
            {
                failedException = args.ErrorCode;
                failedSignal.Set();
            };

            notifier.Show(toast);

            // Wait up to FailureSettleTimeoutMs for WPN platform to raise Failed if rejected.
            if (failedSignal.Wait(FailureSettleTimeoutMs) || failedException != null)
            {
                int? hr = failedException?.HResult;
                string errText = failedException != null
                    ? $"WinRT toast rejected by Windows (0x{(hr ?? 0):X8}): {failedException.Message}"
                    : "WinRT toast failed without error code.";
                return new ToastDeliveryResult
                {
                    Succeeded = false,
                    Method = "WinRTToastFailed",
                    NativeErrorHResult = hr,
                    Diagnostic = errText
                };
            }

            bool historyConfirmed = CheckToastInHistory();
            string diag = historyConfirmed
                ? $"WinRT Toast delivered and confirmed in Windows Notification History for v{message.Version} ({message.Channel})."
                : $"WinRT Toast accepted by ToastNotificationManager without error for v{message.Version} ({message.Channel}).";

            return new ToastDeliveryResult
            {
                Succeeded = true,
                Method = "WinRTToast",
                HistoryConfirmed = historyConfirmed,
                Diagnostic = diag
            };
        }
        catch (Exception ex)
        {
            return new ToastDeliveryResult
            {
                Succeeded = false,
                Method = "WinRTToastException",
                NativeErrorHResult = ex.HResult,
                Diagnostic = $"WinRT Toast exception (0x{ex.HResult:X8}): {ex.Message}"
            };
        }
    }

    private static bool TryGetRegistrySuppression(out string method, out string reason)
    {
        method = string.Empty;
        reason = string.Empty;

        try
        {
            if (ReadDword(Registry.LocalMachine, @"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotification") == 1 ||
                ReadDword(Registry.CurrentUser, @"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotification") == 1)
            {
                method = "SuppressedByOsPolicy";
                reason = "Windows toast notifications are disabled by Group Policy.";
                return true;
            }

            if (ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled") == 0)
            {
                method = "SuppressedByOsUserSettings";
                reason = "Windows notifications are turned off in user settings (PushNotifications\\ToastEnabled=0).";
                return true;
            }

            if (ReadDword(Registry.CurrentUser, $@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\{UpdateNotificationRegistrar.AppUserModelId}", "Enabled") == 0)
            {
                method = "SuppressedByOsAppSettings";
                reason = "Notifications for ERROR OPTIMIZER V4 are turned off in Windows Notification Settings.";
                return true;
            }
        }
        catch { }

        return false;
    }

    private static int? ReadDword(RegistryKey root, string subKey, string valueName)
    {
        using var key = root.OpenSubKey(subKey, writable: false);
        object? raw = key?.GetValue(valueName);
        return raw is int i ? i : null;
    }

    private bool CheckToastInHistory()
    {
        try
        {
            var history = ToastNotificationManager.History.GetHistory(UpdateNotificationRegistrar.AppUserModelId);
            foreach (var item in history)
            {
                if (string.Equals(item.Tag, ToastTag, StringComparison.Ordinal) &&
                    string.Equals(item.Group, ToastGroup, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            _diagLog?.Invoke($"Notification history query note: {ex.Message}");
        }
        return false;
    }

    public static string BuildToastXml(UpdateToastMessage message)
    {
        string title = SecurityElement.Escape(message.Title) ?? "ERROR OPTIMIZER V4 Update Available";
        string body = SecurityElement.Escape(message.Body) ?? string.Empty;
        string uri = SecurityElement.Escape(message.LaunchUri) ?? "eo-update://open";

        return $@"<toast launch=""{uri}"" activationType=""protocol"">
  <visual>
    <binding template=""ToastGeneric"">
      <text>{title}</text>
      <text>{body}</text>
    </binding>
  </visual>
  <actions>
    <action content=""Open Update Center"" arguments=""{uri}"" activationType=""protocol"" />
  </actions>
</toast>";
    }
}
