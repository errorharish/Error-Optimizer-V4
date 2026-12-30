#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json.Serialization;

namespace BiosOptimizer.IPC.Contracts
{
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum LicenseActivationStatus
    {
        Unactivated = 0,
        Validating = 1,
        Active = 2,
        InvalidKey = 3,
        Expired = 4,
        Banned = 5,
        Paused = 6,
        HwidMismatch = 7,
        DeviceLimitReached = 8,
        ResetCooldown = 9,
        SelfResetDisabled = 10,
        Maintenance = 11,
        NetworkError = 12,
        SessionTerminated = 13,
        HardwareIdUnavailable = 14,
        SecurityVerificationFailed = 15,
        ConfigurationMissing = 16,
        ClockSkew = 17,
        OpenAccessLimit = 18,
        AccessRestricted = 19,
        ClientUpdateRequired = 20
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseErrorInfo
    {
        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("pwfErrorCode")]
        public string PwfErrorCode { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("isNetworkFailure")]
        public bool IsNetworkFailure { get; set; }

        [JsonPropertyName("endsSession")]
        public bool EndsSession { get; set; }

        [JsonPropertyName("httpStatusCode")]
        public int? HttpStatusCode { get; set; }

        [JsonPropertyName("nextResetAtUtc")]
        public DateTimeOffset? NextResetAtUtc { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseEntitlementInfo
    {
        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("isLifetime")]
        public bool IsLifetime { get; set; }

        [JsonPropertyName("expiresAtUtc")]
        public DateTimeOffset? ExpiresAtUtc { get; set; }

        [JsonPropertyName("daysRemaining")]
        public int? DaysRemaining { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class PwfSocialLinkInfo
    {
        [JsonPropertyName("linkId")]
        public int? LinkId { get; set; }

        [JsonPropertyName("platform")]
        public string Platform { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("displayOrder")]
        public int DisplayOrder { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class PwfSlideInfo
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("subtitle")]
        public string Subtitle { get; set; } = string.Empty;

        [JsonPropertyName("imageUrl")]
        public string? ImageUrl { get; set; }

        [JsonPropertyName("linkUrl")]
        public string? LinkUrl { get; set; }

        [JsonPropertyName("ctaLabel")]
        public string? CtaLabel { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("displayOrder")]
        public int DisplayOrder { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class PwfProtectedResourceInfo
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("available")]
        public bool Available { get; set; }

        [JsonPropertyName("verifiedSha256")]
        public bool VerifiedSha256 { get; set; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; set; }

        [JsonPropertyName("statusNote")]
        public string StatusNote { get; set; } = string.Empty;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class PwfCustomerMetadata
    {
        [JsonPropertyName("customerPortalUrl")]
        public string? CustomerPortalUrl { get; set; }

        [JsonPropertyName("selfResetEnabled")]
        public bool? SelfResetEnabled { get; set; }

        [JsonPropertyName("resetCooldownHours")]
        public int? ResetCooldownHours { get; set; }

        [JsonPropertyName("authMode")]
        public string AuthMode { get; set; } = "LicenseKeyOnly";

        [JsonPropertyName("customerVariables")]
        public Dictionary<string, string> CustomerVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class PwfAppConfigurationSnapshot
    {
        [JsonPropertyName("appName")]
        public string? AppName { get; set; }

        [JsonPropertyName("currentAppVersion")]
        public string? CurrentAppVersion { get; set; }

        [JsonPropertyName("logoUrl")]
        public string? LogoUrl { get; set; }

        [JsonPropertyName("downloadUrl")]
        public string? DownloadUrl { get; set; }

        [JsonPropertyName("maintenanceMode")]
        public bool MaintenanceMode { get; set; }

        [JsonPropertyName("maintenanceMessage")]
        public string? MaintenanceMessage { get; set; }

        [JsonPropertyName("welcomeMessage")]
        public string? WelcomeMessage { get; set; }

        [JsonPropertyName("lastSyncUtc")]
        public DateTimeOffset? LastSyncUtc { get; set; }

        [JsonPropertyName("isStaleCache")]
        public bool IsStaleCache { get; set; }

        [JsonPropertyName("connectionStatus")]
        public string ConnectionStatus { get; set; } = "NotSynced";

        [JsonPropertyName("syncError")]
        public string? SyncError { get; set; }

        [JsonPropertyName("socialLinks")]
        public List<PwfSocialLinkInfo> SocialLinks { get; set; } = new();

        [JsonPropertyName("slides")]
        public List<PwfSlideInfo> Slides { get; set; } = new();

        [JsonPropertyName("remoteTexts")]
        public Dictionary<string, string> RemoteTexts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonPropertyName("customerSettings")]
        public PwfCustomerMetadata CustomerSettings { get; set; } = new();
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseStateSnapshot
    {
        [JsonPropertyName("status")]
        public LicenseActivationStatus Status { get; set; } = LicenseActivationStatus.Unactivated;

        [JsonPropertyName("isLicensed")]
        public bool IsLicensed { get; set; }

        [JsonPropertyName("hasSavedKey")]
        public bool HasSavedKey { get; set; }

        [JsonPropertyName("maskedLicenseKey")]
        public string MaskedLicenseKey { get; set; } = string.Empty;

        [JsonPropertyName("supportId")]
        public string? SupportId { get; set; }

        [JsonPropertyName("sessionId")]
        public string? SessionId { get; set; }

        [JsonPropertyName("heartbeatActive")]
        public bool HeartbeatActive { get; set; }

        [JsonPropertyName("heartbeatIntervalSeconds")]
        public int HeartbeatIntervalSeconds { get; set; }

        [JsonPropertyName("expiresAtUtc")]
        public DateTimeOffset? ExpiresAtUtc { get; set; }

        [JsonPropertyName("daysRemaining")]
        public int? DaysRemaining { get; set; }

        [JsonPropertyName("devicesUsed")]
        public int? DevicesUsed { get; set; }

        [JsonPropertyName("maxDevices")]
        public int? MaxDevices { get; set; }

        [JsonPropertyName("nextResetAtUtc")]
        public DateTimeOffset? NextResetAtUtc { get; set; }

        [JsonPropertyName("lastCheckedUtc")]
        public DateTimeOffset? LastCheckedUtc { get; set; }

        [JsonPropertyName("lastHeartbeatUtc")]
        public DateTimeOffset? LastHeartbeatUtc { get; set; }

        [JsonPropertyName("failureReason")]
        public string FailureReason { get; set; } = string.Empty;

        [JsonPropertyName("lastError")]
        public LicenseErrorInfo? LastError { get; set; }

        [JsonPropertyName("planName")]
        public string? PlanName { get; set; }

        [JsonPropertyName("deviceName")]
        public string? DeviceName { get; set; }

        [JsonPropertyName("osDescription")]
        public string? OsDescription { get; set; }

        [JsonPropertyName("maskedDeviceId")]
        public string? MaskedDeviceId { get; set; }

        [JsonPropertyName("entitlements")]
        public List<LicenseEntitlementInfo> Entitlements { get; set; } = new();

        [JsonPropertyName("discordUrl")]
        public string? DiscordUrl { get; set; }

        [JsonPropertyName("instagramUrl")]
        public string? InstagramUrl { get; set; }

        [JsonPropertyName("ecosystem")]
        public PwfAppConfigurationSnapshot Ecosystem { get; set; } = new();

        [JsonPropertyName("protectedResource")]
        public PwfProtectedResourceInfo? ProtectedResource { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseActivationRequest
    {
        [JsonPropertyName("licenseKey")]
        public string LicenseKey { get; set; } = string.Empty;

        [JsonPropertyName("rememberKey")]
        public bool RememberKey { get; set; } = true;

        [JsonPropertyName("useSavedKey")]
        public bool UseSavedKey { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseDeviceResetRequest
    {
        [JsonPropertyName("licenseKey")]
        public string LicenseKey { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = "Reset from app";

        [JsonPropertyName("confirmed")]
        public bool Confirmed { get; set; }
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class LicenseOperationResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public LicenseActivationStatus Status { get; set; } = LicenseActivationStatus.Unactivated;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("snapshot")]
        public LicenseStateSnapshot Snapshot { get; set; } = new();

        [JsonPropertyName("error")]
        public LicenseErrorInfo? Error { get; set; }
    }
}
