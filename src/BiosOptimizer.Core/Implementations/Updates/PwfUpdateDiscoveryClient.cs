#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates
{
    internal sealed class ResolvedPwfRelease
    {
        public string Version { get; init; } = string.Empty;
        public string Channel { get; init; } = "stable";
        public UpdateClassification Classification { get; init; } = UpdateClassification.Optional;
        public bool IsMandatory { get; init; }
        public string? NotificationTitle { get; init; }
        public string? NotificationMessage { get; init; }
        public string? ReleaseDateUtc { get; init; }
        public string Changelog { get; init; } = string.Empty;
        public string? MinimumCompatibleVersion { get; init; }
        public int? RolloutPercentage { get; init; }
        public string? ScheduledMandatoryAtUtc { get; init; }
        public string? SupportedOs { get; init; }
        public string? SupportedArch { get; init; }
        public string DownloadUrl { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public long? PackageSizeBytes { get; init; }
        public string? DownloadToken { get; init; }
    }

    /// <summary>
    /// Validates PWF Auth update metadata, checks OS/architecture/minimum-version/rollout eligibility,
    /// and constructs normalized channel statuses without duplicate probing or cross-channel leakage.
    /// </summary>
    internal static class PwfUpdateDiscoveryClient
    {
        public const long MaxPwfDownloadBytes = 100L * 1024L * 1024L;
        public static readonly string[] SupportedChannels = { "stable", "beta", "alpha" };

        public static bool IsMatchingChannel(string? returnedChannel, string expectedChannel)
            => string.IsNullOrWhiteSpace(returnedChannel) ||
               string.Equals(returnedChannel.Trim(), expectedChannel.Trim(), StringComparison.OrdinalIgnoreCase);

        public static bool TryValidatePwfUpdatePayload(
            PwfUpdatePayload? upd,
            string installedVersion,
            bool allowNonHttpsInTests,
            out string error)
        {
            error = string.Empty;
            if (upd == null)
            {
                error = "PWF Auth returned empty update metadata.";
                return false;
            }
            if (!UpdateVersionHelper.TryParseVersion(upd.Version, out _))
            {
                error = $"PWF Auth returned invalid update version '{upd.Version}'.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(upd.DownloadUrl) ||
                !Uri.TryCreate(upd.DownloadUrl.Trim(), UriKind.Absolute, out var uri) ||
                (!allowNonHttpsInTests && uri.Scheme != Uri.UriSchemeHttps) ||
                (allowNonHttpsInTests && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                error = "PWF Auth update download URL must use HTTPS.";
                return false;
            }
            string sha = (upd.Sha256 ?? string.Empty).Trim();
            if (sha.Length != 64 || !IsHexString(sha))
            {
                error = "PWF Auth update response omitted a valid SHA-256 checksum.";
                return false;
            }
            if (upd.PackageSizeBytes.HasValue && (upd.PackageSizeBytes.Value <= 0 || upd.PackageSizeBytes.Value > MaxPwfDownloadBytes))
            {
                error = $"PWF Auth update package size ({upd.PackageSizeBytes.Value} B) is outside allowed bounds.";
                return false;
            }
            _ = installedVersion;
            return true;
        }

        public static bool CheckCompatibilityAndRollout(
            PwfUpdatePayload upd,
            string installedVersion,
            string? deviceSeed,
            out bool compatible,
            out string? reason,
            out bool rolloutDeferred,
            out int? rolloutPct)
        {
            compatible = true;
            reason = null;
            rolloutDeferred = false;
            rolloutPct = upd.RolloutPercentage;

            if (!string.IsNullOrWhiteSpace(upd.MinimumCompatibleVersion))
            {
                if (!UpdateVersionHelper.TryParseVersion(upd.MinimumCompatibleVersion, out var minVer) ||
                    !UpdateVersionHelper.TryParseVersion(installedVersion, out var curVer) ||
                    curVer < minVer)
                {
                    compatible = false;
                    reason = $"Installed version {installedVersion} is below minimum compatible version {upd.MinimumCompatibleVersion}.";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(upd.SupportedArch))
            {
                string arch = upd.SupportedArch.Trim();
                string actualArch = RuntimeInformation.OSArchitecture.ToString();
                if (!arch.Equals("any", StringComparison.OrdinalIgnoreCase) &&
                    !arch.Equals("all", StringComparison.OrdinalIgnoreCase) &&
                    !arch.Contains(actualArch, StringComparison.OrdinalIgnoreCase) &&
                    !(actualArch.Equals("X64", StringComparison.OrdinalIgnoreCase) && arch.Contains("amd64", StringComparison.OrdinalIgnoreCase)))
                {
                    compatible = false;
                    reason = $"Update requires CPU architecture '{arch}' (current system: '{actualArch}').";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(upd.SupportedOs))
            {
                string osReq = upd.SupportedOs.Trim();
                bool isWindows = OperatingSystem.IsWindows();
                if (!isWindows || (!osReq.Equals("any", StringComparison.OrdinalIgnoreCase) &&
                                   !osReq.Equals("all", StringComparison.OrdinalIgnoreCase) &&
                                   !osReq.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                                   !osReq.Contains("win", StringComparison.OrdinalIgnoreCase)))
                {
                    compatible = false;
                    reason = $"Update OS compatibility '{osReq}' does not match this Windows system.";
                    return false;
                }
            }

            bool effectiveMandatory = upd.IsMandatory || UpdateVersionHelper.IsScheduledMandatoryReached(upd.ScheduledMandatoryAtUtc);
            if (!effectiveMandatory && upd.RolloutPercentage is int pct)
            {
                int clamped = Math.Clamp(pct, 0, 100);
                rolloutPct = clamped;
                if (clamped < 100)
                {
                    string seed = string.IsNullOrWhiteSpace(deviceSeed) ? Environment.MachineName : deviceSeed!;
                    byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(seed + ":" + upd.Version));
                    int bucket = digest[0] % 100;
                    if (clamped == 0 || bucket >= clamped)
                    {
                        rolloutDeferred = true;
                        reason = $"Staged at {clamped}% rollout (this device bucket {bucket}% is waiting for expansion).";
                        return false;
                    }
                }
            }

            return true;
        }

        public static UpdateChannelStatus CreatePublishedChannelStatus(
            string channel,
            PwfUpdatePayload upd,
            bool isNewer,
            bool isCompatible,
            string? compatReason,
            bool rolloutDeferred,
            int? rolloutPct)
        {
            bool effectiveMandatory = upd.IsMandatory || UpdateVersionHelper.IsScheduledMandatoryReached(upd.ScheduledMandatoryAtUtc);
            return new UpdateChannelStatus
            {
                Channel = UpdateVersionHelper.NormalizeChannel(channel),
                Published = true,
                LatestVersion = upd.Version,
                UpdateAvailable = isNewer,
                IsMandatory = effectiveMandatory,
                Classification = effectiveMandatory ? UpdateClassification.CriticalSecurity : UpdateClassification.Optional,
                NotificationTitle = upd.NotificationTitle,
                NotificationMessage = upd.NotificationMessage,
                ReleaseDateUtc = upd.ReleaseDateUtc,
                MinimumCompatibleVersion = upd.MinimumCompatibleVersion,
                ScheduledMandatoryAtUtc = upd.ScheduledMandatoryAtUtc,
                SupportedOs = upd.SupportedOs,
                SupportedArch = upd.SupportedArch,
                Compatible = isCompatible && !rolloutDeferred,
                CompatibilityReason = compatReason,
                RolloutPercentage = rolloutPct,
                ReleaseNotes = upd.Changelog ?? string.Empty,
                Sha256 = upd.Sha256?.Trim().ToLowerInvariant(),
                PackageSizeBytes = upd.PackageSizeBytes,
                DownloadCount = upd.DownloadCount,
                StatusLabel = rolloutDeferred ? "Rollout Held" : (!isCompatible ? "Incompatible" : (isNewer ? "Published" : "Up to Date")),
                ErrorMessage = compatReason ?? string.Empty
            };
        }

        public static UpdateChannelStatus CloneChannelStatus(UpdateChannelStatus c) => new()
        {
            Channel = c.Channel,
            Published = c.Published,
            LatestVersion = c.LatestVersion,
            UpdateAvailable = c.UpdateAvailable,
            IsMandatory = c.IsMandatory,
            Classification = c.Classification,
            NotificationTitle = c.NotificationTitle,
            NotificationMessage = c.NotificationMessage,
            ReleaseDateUtc = c.ReleaseDateUtc,
            MinimumCompatibleVersion = c.MinimumCompatibleVersion,
            ScheduledMandatoryAtUtc = c.ScheduledMandatoryAtUtc,
            SupportedOs = c.SupportedOs,
            SupportedArch = c.SupportedArch,
            Compatible = c.Compatible,
            CompatibilityReason = c.CompatibilityReason,
            RolloutPercentage = c.RolloutPercentage,
            ReleaseNotes = c.ReleaseNotes,
            Sha256 = c.Sha256,
            PackageSizeBytes = c.PackageSizeBytes,
            DownloadCount = c.DownloadCount,
            StatusLabel = c.StatusLabel,
            ErrorMessage = c.ErrorMessage
        };

        private static bool IsHexString(string value)
        {
            foreach (char c in value)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }
    }
}
