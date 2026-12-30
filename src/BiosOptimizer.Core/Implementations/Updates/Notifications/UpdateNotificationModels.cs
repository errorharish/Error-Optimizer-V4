#nullable enable
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates.Notifications;

public sealed class UpdateNotificationContext
{
    [JsonPropertyName("isLicensedActive")]
    public bool IsLicensedActive { get; set; }

    [JsonPropertyName("selectedChannel")]
    public string SelectedChannel { get; set; } = "stable";

    [JsonPropertyName("installedVersion")]
    public string InstalledVersion { get; set; } = string.Empty;

    [JsonPropertyName("skippedVersion")]
    public string? SkippedVersion { get; set; }

    [JsonPropertyName("notificationsEnabled")]
    public bool NotificationsEnabled { get; set; } = true;

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("hostExePath")]
    public string? HostExePath { get; set; }

    [JsonPropertyName("updatedUtc")]
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class UpdateNotificationUserState
{
    [JsonPropertyName("lastCheckAttemptUtc")]
    public DateTimeOffset? LastCheckAttemptUtc { get; set; }

    [JsonPropertyName("lastSuccessfulCheckUtc")]
    public DateTimeOffset? LastSuccessfulCheckUtc { get; set; }

    [JsonPropertyName("nextRetryAfterUtc")]
    public DateTimeOffset? NextRetryAfterUtc { get; set; }

    [JsonPropertyName("consecutiveFailures")]
    public int ConsecutiveFailures { get; set; }

    [JsonPropertyName("lastCheckStatus")]
    public string LastCheckStatus { get; set; } = "NeverRun";

    [JsonPropertyName("lastDiagnostic")]
    public string? LastDiagnostic { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("lastNotifiedVersion")]
    public string? LastNotifiedVersion { get; set; }

    [JsonPropertyName("lastNotifiedChannel")]
    public string? LastNotifiedChannel { get; set; }

    [JsonPropertyName("lastNotifiedUtc")]
    public DateTimeOffset? LastNotifiedUtc { get; set; }

    [JsonPropertyName("lastDeliveryMethod")]
    public string? LastDeliveryMethod { get; set; }

    [JsonPropertyName("lastDeliveryHistoryVerified")]
    public bool LastDeliveryHistoryVerified { get; set; }

    [JsonPropertyName("lastNotifiedTitle")]
    public string? LastNotifiedTitle { get; set; }
}

public sealed class UpdateToastMessage
{
    public string Version { get; init; } = string.Empty;
    public string Channel { get; init; } = "stable";
    public string Title { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string Changelog { get; init; } = string.Empty;
    public bool IsMandatory { get; init; }
    public UpdateClassification Classification { get; init; } = UpdateClassification.Optional;
    public string LaunchUri { get; init; } = string.Empty;
}

public sealed class ToastDeliveryResult
{
    public bool Succeeded { get; init; }
    public string Method { get; init; } = "Unavailable";
    public bool HistoryConfirmed { get; init; }
    public bool RegistrationRecovered { get; init; }
    public int? NativeErrorHResult { get; init; }
    public string Diagnostic { get; init; } = string.Empty;
}

public sealed class UpdateNotificationCheckResult
{
    public string Status { get; init; } = "Unknown";
    public bool Notified { get; init; }
    public bool HistoryConfirmed { get; init; }
    public string? Version { get; init; }
    public string? Channel { get; init; }
    public string? DeliveryMethod { get; init; }
    public string Message { get; init; } = string.Empty;
}

public interface IUpdateToastDispatcher
{
    ToastDeliveryResult Deliver(UpdateToastMessage message);
}

public static class UpdateNotificationProtocol
{
    public const string Scheme = "eo-update";
    public const string OpenHost = "open";

    private static readonly Regex StrictSemVerRegex = new(
        @"^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        string trimmed = version.Trim();
        return trimmed.Length <= 48 && StrictSemVerRegex.IsMatch(trimmed);
    }

    public static string BuildOpenUpdatesUri(string version, string channel)
    {
        string cleanVer = IsValidVersion(version) ? version.Trim() : string.Empty;
        string cleanChannel = UpdateVersionHelper.IsValidChannel(channel)
            ? UpdateVersionHelper.NormalizeChannel(channel)
            : "stable";
        return $"{Scheme}://{OpenHost}?version={Uri.EscapeDataString(cleanVer)}&channel={Uri.EscapeDataString(cleanChannel)}";
    }

    public static bool TryParseOpenUpdatesUri(string? rawUri, out string version, out string channel)
    {
        version = string.Empty;
        channel = "stable";
        if (string.IsNullOrWhiteSpace(rawUri) || rawUri.Length > 512)
            return false;

        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, OpenHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string query = uri.Query.TrimStart('?');
        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string k = Uri.UnescapeDataString(pair[..eq]).Trim();
                string v = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();

                if (k.Equals("version", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(v) && !IsValidVersion(v))
                        return false;
                    version = v;
                }
                else if (k.Equals("channel", StringComparison.OrdinalIgnoreCase))
                {
                    if (!UpdateVersionHelper.IsValidChannel(v))
                        return false;
                    channel = UpdateVersionHelper.NormalizeChannel(v);
                }
            }
        }

        return true;
    }
}

/// <summary>
/// Stores non-sensitive update notification routing context across both per-machine
/// (<c>%ProgramData%</c>, for elevated Setup installs) and per-user (<c>%LocalAppData%</c>,
/// for Standalone / standard-user execution), reading whichever valid context is freshest.
/// </summary>
public static class UpdateNotificationContextStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object SyncLock = new();

    public static string ResolveMachineContextPath()
    {
#if !EO_NOTIFIER_STANDALONE
        string common = BiosOptimizer.Core.Common.HostIsolation.CommonAppData;
#else
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
#endif
        return Path.Combine(common, "ErrorOptimizer", "updates", "notification_context.json");
    }

    public static string ResolveUserContextPath()
    {
#if !EO_NOTIFIER_STANDALONE
        string local = BiosOptimizer.Core.Common.HostIsolation.LocalAppData;
#else
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
#endif
        return Path.Combine(local, "ErrorOptimizer", "notification_context.json");
    }

    public static void TrySyncLicenseStatus(
        bool isLicensedActive,
        string? deviceId = null,
        string? pathOverride = null)
    {
        lock (SyncLock)
        {
            TryLoad(out var existing, pathOverride);
            existing ??= new UpdateNotificationContext();
            existing.IsLicensedActive = isLicensedActive;
            if (!string.IsNullOrWhiteSpace(deviceId))
                existing.DeviceId = deviceId.Trim();
            existing.UpdatedUtc = DateTimeOffset.UtcNow;
            TrySave(existing, pathOverride);
        }
    }

    public static void TrySyncUpdateMetadata(
        string selectedChannel,
        string installedVersion,
        string? skippedVersion,
        bool? notificationsEnabled = null,
        string? hostExePath = null,
        string? pathOverride = null)
    {
        lock (SyncLock)
        {
            TryLoad(out var existing, pathOverride);
            existing ??= new UpdateNotificationContext();
            existing.SelectedChannel = UpdateVersionHelper.IsValidChannel(selectedChannel)
                ? UpdateVersionHelper.NormalizeChannel(selectedChannel)
                : "stable";
            if (UpdateNotificationProtocol.IsValidVersion(installedVersion))
                existing.InstalledVersion = installedVersion.Trim();

            string? cleanSkipped = UpdateNotificationProtocol.IsValidVersion(skippedVersion)
                ? skippedVersion!.Trim()
                : null;
            if (!string.IsNullOrWhiteSpace(cleanSkipped) &&
                !string.IsNullOrWhiteSpace(existing.InstalledVersion) &&
                UpdateVersionHelper.CompareVersions(existing.InstalledVersion, cleanSkipped) >= 0)
            {
                cleanSkipped = null;
            }
            existing.SkippedVersion = cleanSkipped;

            if (notificationsEnabled.HasValue)
                existing.NotificationsEnabled = notificationsEnabled.Value;
            if (!string.IsNullOrWhiteSpace(hostExePath))
                existing.HostExePath = hostExePath.Trim();

            existing.UpdatedUtc = DateTimeOffset.UtcNow;
            TrySave(existing, pathOverride);
        }
    }

    public static void TrySyncNotificationPreference(bool notificationsEnabled, string? pathOverride = null)
    {
        lock (SyncLock)
        {
            TryLoad(out var existing, pathOverride);
            existing ??= new UpdateNotificationContext();
            existing.NotificationsEnabled = notificationsEnabled;
            existing.UpdatedUtc = DateTimeOffset.UtcNow;
            TrySave(existing, pathOverride);
        }
    }

    public static bool TryLoad(out UpdateNotificationContext? context, string? pathOverride = null)
    {
        context = null;
        if (!string.IsNullOrWhiteSpace(pathOverride))
        {
            context = TryReadFile(pathOverride!);
            return context != null;
        }

        var userCtx = TryReadFile(ResolveUserContextPath());
        var machineCtx = TryReadFile(ResolveMachineContextPath());

        if (userCtx != null && machineCtx != null)
        {
            context = userCtx.UpdatedUtc >= machineCtx.UpdatedUtc ? userCtx : machineCtx;
            return true;
        }

        context = userCtx ?? machineCtx;
        return context != null;
    }

    public static bool TrySave(UpdateNotificationContext context, string? pathOverride = null)
    {
        if (context == null)
            return false;

        var normalized = Normalize(context);

        if (!string.IsNullOrWhiteSpace(pathOverride))
            return WriteAtomic(pathOverride!, normalized, applyMachineAcl: false);

        // Always persist per-user copy (works for both Standard User Standalone and Admin).
        bool userSaved = WriteAtomic(ResolveUserContextPath(), normalized, applyMachineAcl: false);

        // Also mirror to ProgramData when writable (Setup / elevated host) so other local profiles see status.
        bool machineSaved = WriteAtomic(ResolveMachineContextPath(), normalized, applyMachineAcl: true);

        return userSaved || machineSaved;
    }

    public static void ClearAll(string? pathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(pathOverride))
        {
            try { if (File.Exists(pathOverride)) File.Delete(pathOverride); } catch { }
            return;
        }

        foreach (string p in new[] { ResolveUserContextPath(), ResolveMachineContextPath() })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private static UpdateNotificationContext Normalize(UpdateNotificationContext src)
    {
        string inst = UpdateNotificationProtocol.IsValidVersion(src.InstalledVersion)
            ? src.InstalledVersion.Trim()
            : string.Empty;
        string? skip = UpdateNotificationProtocol.IsValidVersion(src.SkippedVersion)
            ? src.SkippedVersion!.Trim()
            : null;
        if (!string.IsNullOrWhiteSpace(inst) &&
            !string.IsNullOrWhiteSpace(skip) &&
            UpdateVersionHelper.CompareVersions(inst, skip) >= 0)
        {
            skip = null;
        }

        return new UpdateNotificationContext
        {
            IsLicensedActive = src.IsLicensedActive,
            SelectedChannel = UpdateVersionHelper.IsValidChannel(src.SelectedChannel)
                ? UpdateVersionHelper.NormalizeChannel(src.SelectedChannel)
                : "stable",
            InstalledVersion = inst,
            SkippedVersion = skip,
            NotificationsEnabled = src.NotificationsEnabled,
            DeviceId = string.IsNullOrWhiteSpace(src.DeviceId) ? null : src.DeviceId.Trim(),
            HostExePath = string.IsNullOrWhiteSpace(src.HostExePath) ? null : src.HostExePath.Trim(),
            UpdatedUtc = src.UpdatedUtc == default ? DateTimeOffset.UtcNow : src.UpdatedUtc
        };
    }

    private static UpdateNotificationContext? TryReadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var loaded = JsonSerializer.Deserialize<UpdateNotificationContext>(File.ReadAllText(path), JsonOptions);
            return loaded == null ? null : Normalize(loaded);
        }
        catch
        {
            return null;
        }
    }

    private static bool WriteAtomic(string path, UpdateNotificationContext normalized, bool applyMachineAcl)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(normalized, JsonOptions));
            if (File.Exists(path))
                File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, path, overwrite: true);

            if (applyMachineAcl)
                TryApplyReadOnlyUsersAcl(dir, path);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryApplyReadOnlyUsersAcl(string? dirPath, string filePath)
    {
        try
        {
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var currentUser = WindowsIdentity.GetCurrent().User;

            if (!string.IsNullOrEmpty(dirPath) && Directory.Exists(dirPath))
            {
                string? parentDir = Path.GetDirectoryName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parentDir) &&
                    string.Equals(Path.GetFileName(parentDir), "ErrorOptimizer", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(parentDir))
                {
                    var parentInfo = new DirectoryInfo(parentDir);
                    var pSec = parentInfo.GetAccessControl();
                    pSec.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ExecuteFile | FileSystemRights.Synchronize, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                    parentInfo.SetAccessControl(pSec);
                }

                var dInfo = new DirectoryInfo(dirPath);
                var dSec = dInfo.GetAccessControl();
                dSec.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                dInfo.SetAccessControl(dSec);
            }

            if (File.Exists(filePath))
            {
                var fInfo = new FileInfo(filePath);
                var fSec = new FileSecurity();
                fSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                fSec.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
                fSec.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, AccessControlType.Allow));
                if (currentUser != null && currentUser != systemSid && currentUser != adminsSid)
                    fSec.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl, AccessControlType.Allow));
                fSec.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
                fInfo.SetAccessControl(fSec);
            }
        }
        catch
        {
            // Best-effort outside elevated ProgramData setup contexts.
        }
    }
}
