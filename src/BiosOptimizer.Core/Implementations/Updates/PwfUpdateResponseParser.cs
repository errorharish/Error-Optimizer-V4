#nullable enable
using System;
using System.Text.Json;
using PWFAuth;

namespace BiosOptimizer.Core.Implementations.Licensing
{
    public sealed class PwfUpdatePayload
    {
        public string Version { get; set; } = string.Empty;
        public string Channel { get; set; } = "stable";
        public string Changelog { get; set; } = string.Empty;
        public bool IsMandatory { get; set; }
        public string? NotificationTitle { get; set; }
        public string? NotificationMessage { get; set; }
        public string? ReleaseDateUtc { get; set; }
        public string? DownloadUrl { get; set; }
        public string? Sha256 { get; set; }
        public long? PackageSizeBytes { get; set; }
        public bool AuthenticodeRequired { get; set; }
        public string? SignatureThumbprint { get; set; }
        public string? DownloadToken { get; set; }
        public string? MinimumCompatibleVersion { get; set; }
        public int? RolloutPercentage { get; set; }
        public string? ScheduledMandatoryAtUtc { get; set; }
        public string? SupportedOs { get; set; }
        public string? SupportedArch { get; set; }
        public long? DownloadCount { get; set; }
    }

    public sealed class PwfUpdateCheckOutcome
    {
        public bool IsResponseReturned { get; set; }
        public bool Success { get; set; }
        public bool UpdateAvailable { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public PwfSdkExceptionKind ExceptionKind { get; set; } = PwfSdkExceptionKind.None;
        public int? HttpStatusCode { get; set; }
        public PwfUpdatePayload? Update { get; set; }
    }

    public enum PwfSdkExceptionKind
    {
        None = 0,
        Network = 1,
        Timeout = 2,
        Security = 3,
        Crypto = 4,
        HardwareId = 5,
        Refused = 6,
        Unexpected = 7
    }

    /// <summary>
    /// Shared PWF Auth update metadata parser used identically by the desktop app
    /// and the unelevated background update notifier.
    /// </summary>
    internal static class PwfUpdateResponseParser
    {
        public static PwfUpdateCheckOutcome ParseUpdateResponse(PwfResponse resp, string requestedChannel, Uri? baseUri = null)
        {
            if (!resp.Success)
            {
                return new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = false,
                    UpdateAvailable = false,
                    ErrorCode = resp.ErrorCode ?? string.Empty,
                    Message = !string.IsNullOrWhiteSpace(resp.Message) ? resp.Message : "PWF Auth update check refused."
                };
            }

            bool available = resp.GetBoolean("update_available", false);
            if (!available && resp.Root.ValueKind == JsonValueKind.Object &&
                resp.Root.TryGetProperty("updateAvailable", out var availEl) &&
                availEl.ValueKind == JsonValueKind.True)
            {
                available = true;
            }

            if (!available)
            {
                return new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = true,
                    UpdateAvailable = false,
                    Message = !string.IsNullOrWhiteSpace(resp.Message) ? resp.Message : "ERROR OPTIMIZER V4 is up to date."
                };
            }

            if (!resp.TryGetProperty("update", out var updEl) || updEl.ValueKind != JsonValueKind.Object)
            {
                return new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = false,
                    UpdateAvailable = false,
                    ErrorCode = "INVALID_UPDATE_PAYLOAD",
                    Message = "PWF Auth indicated an update is available but omitted update metadata."
                };
            }

            // Fail closed if server response indicates a draft or unpublished release.
            bool? isDraftFlag = ReadBool(updEl, "is_draft") ?? ReadBool(updEl, "draft") ?? ReadBool(updEl, "isDraft");
            bool? isPublishedFlag = ReadBool(updEl, "is_published") ?? ReadBool(updEl, "published") ?? ReadBool(updEl, "isPublished");
            string? releaseStatusText = ReadString(updEl, "status")
                ?? ReadString(updEl, "publication_status")
                ?? ReadString(updEl, "publicationStatus")
                ?? ReadString(updEl, "state");
            if (isDraftFlag == true ||
                isPublishedFlag == false ||
                (!string.IsNullOrWhiteSpace(releaseStatusText) &&
                 (releaseStatusText.Equals("draft", StringComparison.OrdinalIgnoreCase) ||
                  releaseStatusText.Equals("unpublished", StringComparison.OrdinalIgnoreCase) ||
                  releaseStatusText.Equals("archived", StringComparison.OrdinalIgnoreCase) ||
                  releaseStatusText.Equals("inactive", StringComparison.OrdinalIgnoreCase) ||
                  releaseStatusText.Equals("disabled", StringComparison.OrdinalIgnoreCase))))
            {
                return new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = true,
                    UpdateAvailable = false,
                    Message = "ERROR OPTIMIZER V4 is up to date."
                };
            }

            string? version = ReadString(updEl, "version") ?? ReadString(updEl, "latest_version");
            string channel = ReadString(updEl, "channel") ?? ReadString(updEl, "release_channel") ?? requestedChannel;
            string? whatsNewRaw = ReadString(updEl, "changelog")
                ?? ReadString(updEl, "release_notes")
                ?? ReadString(updEl, "releaseNotes")
                ?? ReadString(updEl, "whats_new")
                ?? ReadString(updEl, "whatsNew")
                ?? ReadString(updEl, "notes");
            string? descriptionRaw = ReadString(updEl, "description")
                ?? ReadString(updEl, "update_description")
                ?? ReadString(updEl, "updateDescription");
            string changelog = whatsNewRaw ?? descriptionRaw ?? string.Empty;
            bool isMandatory = ReadBool(updEl, "mandatory")
                ?? ReadBool(updEl, "is_mandatory")
                ?? ReadBool(updEl, "required")
                ?? ReadBool(updEl, "is_required")
                ?? false;
            string? rawDownloadUrl = ReadString(updEl, "download_url")
                ?? ReadString(updEl, "downloadUrl")
                ?? ReadString(updEl, "url")
                ?? ReadString(updEl, "zip_url")
                ?? ReadString(updEl, "file_url");
            string? downloadUrl = ResolveDownloadUrl(rawDownloadUrl, baseUri);
            string? sha256 = ReadString(updEl, "sha256")
                ?? ReadString(updEl, "hash")
                ?? ReadString(updEl, "checksum");
            long? sizeBytes = ReadNullableLong(updEl, "size_bytes")
                ?? ReadNullableLong(updEl, "file_size")
                ?? ReadNullableLong(updEl, "package_size_bytes")
                ?? ReadNullableLong(updEl, "size");
            string? releaseDate = ReadString(updEl, "released_at")
                ?? ReadString(updEl, "release_date")
                ?? ReadString(updEl, "releaseDateUtc")
                ?? ReadString(updEl, "created_at");
            string? sigThumb = ReadString(updEl, "signature_thumbprint") ?? ReadString(updEl, "signatureThumbprint");
            bool authReq = ReadBool(updEl, "authenticode_required") ?? ReadBool(updEl, "authenticodeRequired") ?? false;
            string? downloadToken = ReadString(updEl, "download_token") ?? ReadString(updEl, "token");
            string? minCompVer = ReadString(updEl, "minimum_compatible_version")
                ?? ReadString(updEl, "min_app_version")
                ?? ReadString(updEl, "minimum_version")
                ?? ReadString(updEl, "min_version")
                ?? ReadString(updEl, "minimumCompatibleVersion");
            int? rolloutPct = ReadNullableInt(updEl, "rollout_percentage")
                ?? ReadNullableInt(updEl, "rolloutPercentage")
                ?? ReadNullableInt(updEl, "rollout");
            string? schedMand = ReadString(updEl, "scheduled_mandatory_at")
                ?? ReadString(updEl, "mandatory_after")
                ?? ReadString(updEl, "mandatory_at")
                ?? ReadString(updEl, "enforce_at")
                ?? ReadString(updEl, "scheduledMandatoryAtUtc");
            string? suppOs = ReadString(updEl, "supported_os")
                ?? ReadString(updEl, "os_compatibility")
                ?? ReadString(updEl, "supportedOs");
            string? suppArch = ReadString(updEl, "supported_arch")
                ?? ReadString(updEl, "cpu_architecture")
                ?? ReadString(updEl, "arch")
                ?? ReadString(updEl, "supportedArch");
            long? downloadCount = ReadNullableLong(updEl, "download_count")
                ?? ReadNullableLong(updEl, "downloads")
                ?? ReadNullableLong(updEl, "downloadCount");

            string? notifTitle = ReadString(updEl, "notification_title")
                ?? ReadString(updEl, "notificationTitle")
                ?? ReadString(updEl, "release_title")
                ?? ReadString(updEl, "releaseTitle")
                ?? ReadString(updEl, "title")
                ?? ReadString(updEl, "headline")
                ?? ReadString(resp.Root, "notification_title")
                ?? ReadString(resp.Root, "title");
            string? notifMsg = ReadString(updEl, "notification_message")
                ?? ReadString(updEl, "notificationMessage")
                ?? ReadString(updEl, "message")
                ?? ReadString(updEl, "summary")
                ?? (whatsNewRaw != null ? descriptionRaw : null);
            if (string.IsNullOrWhiteSpace(notifMsg) &&
                !string.IsNullOrWhiteSpace(resp.Message) &&
                !string.Equals(resp.Message.Trim(), "OK", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(resp.Message.Trim(), "Success", StringComparison.OrdinalIgnoreCase))
            {
                notifMsg = resp.Message.Trim();
            }

            return new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Message = !string.IsNullOrWhiteSpace(resp.Message) ? resp.Message : $"Update v{version} available.",
                Update = new PwfUpdatePayload
                {
                    Version = version ?? string.Empty,
                    Channel = channel,
                    Changelog = changelog,
                    IsMandatory = isMandatory,
                    NotificationTitle = notifTitle,
                    NotificationMessage = notifMsg,
                    ReleaseDateUtc = releaseDate,
                    DownloadUrl = downloadUrl,
                    Sha256 = sha256,
                    PackageSizeBytes = sizeBytes,
                    AuthenticodeRequired = authReq,
                    SignatureThumbprint = sigThumb,
                    DownloadToken = downloadToken,
                    MinimumCompatibleVersion = minCompVer,
                    RolloutPercentage = rolloutPct,
                    ScheduledMandatoryAtUtc = schedMand,
                    SupportedOs = suppOs,
                    SupportedArch = suppArch,
                    DownloadCount = downloadCount
                }
            };
        }

        public static string? ResolveDownloadUrl(string? rawDownloadUrl, Uri? baseUri)
        {
            if (string.IsNullOrWhiteSpace(rawDownloadUrl))
                return null;

            string trimmed = rawDownloadUrl.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out _))
                return trimmed;

            if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return trimmed;
            }

            if (baseUri != null &&
                baseUri.IsAbsoluteUri &&
                Uri.TryCreate(trimmed, UriKind.Relative, out _))
            {
                Uri normalizedBase = baseUri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
                    ? baseUri
                    : new Uri(baseUri.AbsoluteUri + "/", UriKind.Absolute);

                if (Uri.TryCreate(normalizedBase, trimmed, out var resolved) &&
                    string.Equals(resolved.Scheme, normalizedBase.Scheme, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(resolved.Host, normalizedBase.Host, StringComparison.OrdinalIgnoreCase) &&
                    resolved.Port == normalizedBase.Port)
                {
                    return resolved.AbsoluteUri;
                }
            }

            return trimmed;
        }

        private static bool? ReadBool(JsonElement obj, string propName)
        {
            if (!obj.TryGetProperty(propName, out var el))
                return null;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num)) return num != 0;
            if (el.ValueKind == JsonValueKind.String)
            {
                string? raw = el.GetString()?.Trim();
                if (bool.TryParse(raw, out bool parsed)) return parsed;
                if (raw == "1") return true;
                if (raw == "0") return false;
            }
            return null;
        }

        private static long? ReadNullableLong(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v))
                return v;
            return null;
        }

        private static int? ReadNullableInt(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                return v;
            return null;
        }

        private static string? ReadString(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            {
                string? s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
            return null;
        }
    }
}
