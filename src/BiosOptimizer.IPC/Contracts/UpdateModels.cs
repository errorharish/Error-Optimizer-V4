#nullable enable
using System;
using System.Reflection;
using System.Text.Json.Serialization;

namespace BiosOptimizer.IPC.Contracts
{
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum UpdateClassification
    {
        Optional = 0,
        Recommended = 1,
        CriticalSecurity = 2
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum UpdateDistributionKind
    {
        Standalone = 0,
        InstalledSetup = 1
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum UpdateStatePhase
    {
        Idle = 0,
        Checking = 1,
        UpToDate = 2,
        Available = 3,
        Downloading = 4,
        Downloaded = 5,
        Verifying = 6,
        Verified = 7,
        Installing = 8,
        RestartRequired = 9,
        RolledBack = 10,
        Failed = 11
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class UpdateChannelStatus
    {
        [JsonPropertyName("channel")]
        public string Channel { get; set; } = "stable";

        [JsonPropertyName("published")]
        public bool Published { get; set; }

        [JsonPropertyName("latestVersion")]
        public string? LatestVersion { get; set; }

        [JsonPropertyName("updateAvailable")]
        public bool UpdateAvailable { get; set; }

        [JsonPropertyName("isMandatory")]
        public bool IsMandatory { get; set; }

        [JsonPropertyName("rolloutPercentage")]
        public int? RolloutPercentage { get; set; }

        [JsonPropertyName("releaseNotes")]
        public string ReleaseNotes { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("packageSizeBytes")]
        public long? PackageSizeBytes { get; set; }

        [JsonPropertyName("downloadCount")]
        public long? DownloadCount { get; set; }

        [JsonPropertyName("classification")]
        public UpdateClassification Classification { get; set; } = UpdateClassification.Optional;

        [JsonPropertyName("notificationTitle")]
        public string? NotificationTitle { get; set; }

        [JsonPropertyName("notificationMessage")]
        public string? NotificationMessage { get; set; }

        [JsonPropertyName("releaseDateUtc")]
        public string? ReleaseDateUtc { get; set; }

        [JsonPropertyName("minimumCompatibleVersion")]
        public string? MinimumCompatibleVersion { get; set; }

        [JsonPropertyName("scheduledMandatoryAtUtc")]
        public string? ScheduledMandatoryAtUtc { get; set; }

        [JsonPropertyName("supportedOs")]
        public string? SupportedOs { get; set; }

        [JsonPropertyName("supportedArch")]
        public string? SupportedArch { get; set; }

        [JsonPropertyName("compatible")]
        public bool Compatible { get; set; } = true;

        [JsonPropertyName("compatibilityReason")]
        public string? CompatibilityReason { get; set; }

        [JsonPropertyName("statusLabel")]
        public string StatusLabel { get; set; } = "No Release";

        [JsonPropertyName("errorMessage")]
        public string ErrorMessage { get; set; } = string.Empty;
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class UpdateStatusSnapshot
    {
        [JsonPropertyName("installedVersion")]
        public string InstalledVersion { get; set; } = string.Empty;

        [JsonPropertyName("latestVersion")]
        public string? LatestVersion { get; set; }

        [JsonPropertyName("updateAvailable")]
        public bool UpdateAvailable { get; set; }

        [JsonPropertyName("isSkipped")]
        public bool IsSkipped { get; set; }

        [JsonPropertyName("classification")]
        public UpdateClassification Classification { get; set; } = UpdateClassification.Optional;

        [JsonPropertyName("isMandatory")]
        public bool IsMandatory { get; set; }

        [JsonPropertyName("notificationTitle")]
        public string? NotificationTitle { get; set; }

        [JsonPropertyName("notificationMessage")]
        public string? NotificationMessage { get; set; }

        [JsonPropertyName("releaseDateUtc")]
        public string? ReleaseDateUtc { get; set; }

        [JsonPropertyName("releaseChannel")]
        public string ReleaseChannel { get; set; } = "stable";

        [JsonPropertyName("changelog")]
        public string Changelog { get; set; } = string.Empty;

        [JsonPropertyName("minimumCompatibleVersion")]
        public string? MinimumCompatibleVersion { get; set; }

        [JsonPropertyName("rolloutPercentage")]
        public int? RolloutPercentage { get; set; }

        [JsonPropertyName("scheduledMandatoryAtUtc")]
        public string? ScheduledMandatoryAtUtc { get; set; }

        [JsonPropertyName("supportedOs")]
        public string? SupportedOs { get; set; }

        [JsonPropertyName("supportedArch")]
        public string? SupportedArch { get; set; }

        [JsonPropertyName("compatible")]
        public bool Compatible { get; set; } = true;

        [JsonPropertyName("compatibilityReason")]
        public string? CompatibilityReason { get; set; }

        [JsonPropertyName("packageSizeBytes")]
        public long? PackageSizeBytes { get; set; }

        [JsonPropertyName("downloadUrl")]
        public string? DownloadUrl { get; set; }

        [JsonPropertyName("expectedSha256")]
        public string? ExpectedSha256 { get; set; }

        [JsonPropertyName("distributionKind")]
        public UpdateDistributionKind DistributionKind { get; set; } = UpdateDistributionKind.Standalone;

        [JsonPropertyName("phase")]
        public UpdateStatePhase Phase { get; set; } = UpdateStatePhase.Idle;

        [JsonPropertyName("downloadProgressPercent")]
        public int DownloadProgressPercent { get; set; }

        [JsonPropertyName("downloadedBytes")]
        public long DownloadedBytes { get; set; }

        [JsonPropertyName("totalBytes")]
        public long TotalBytes { get; set; }

        [JsonPropertyName("verificationStatus")]
        public string VerificationStatus { get; set; } = "Pending";

        [JsonPropertyName("verificationDetail")]
        public string VerificationDetail { get; set; } = string.Empty;

        [JsonPropertyName("installProgressPercent")]
        public int InstallProgressPercent { get; set; }

        [JsonPropertyName("restartRequired")]
        public bool RestartRequired { get; set; }

        [JsonPropertyName("lastCheckUtc")]
        public DateTimeOffset? LastCheckUtc { get; set; }

        [JsonPropertyName("skippedVersion")]
        public string? SkippedVersion { get; set; }

        [JsonPropertyName("manifestUrl")]
        public string? ManifestUrl { get; set; }

        [JsonPropertyName("providerName")]
        public string ProviderName { get; set; } = "PWFAuth";

        [JsonPropertyName("configured")]
        public bool Configured { get; set; }

        [JsonPropertyName("stagedPackagePath")]
        public string? StagedPackagePath { get; set; }

        [JsonPropertyName("rollbackOccurred")]
        public bool RollbackOccurred { get; set; }

        [JsonPropertyName("errorMessage")]
        public string ErrorMessage { get; set; } = string.Empty;

        [JsonPropertyName("channels")]
        public System.Collections.Generic.List<UpdateChannelStatus> Channels { get; set; } = new();
    }

    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public sealed class UpdateOperationResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("launchUpdaterDetached")]
        public bool LaunchUpdaterDetached { get; set; }

        [JsonPropertyName("snapshot")]
        public UpdateStatusSnapshot Snapshot { get; set; } = new();
    }
}
