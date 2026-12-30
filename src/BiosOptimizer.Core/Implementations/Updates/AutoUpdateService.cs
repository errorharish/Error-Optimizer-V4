#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.Implementations.Updates
{
    internal sealed class UpdateConfigFile
    {
        public string? ReleaseChannel { get; set; }
    }

    /// <summary>
    /// Modular, PWF Auth-authoritative application update orchestrator.
    /// Discovers updates cleanly across Stable, Beta, and Alpha without duplicate polling,
    /// preserves the user's selected release channel, enforces HTTPS + SHA-256 + RSA-SHA256
    /// integrity verification, and delegates replacement and rollback to UpdateInstallerRunner.
    /// </summary>
    public sealed class AutoUpdateService : IUpdateService
    {
        public const string ExpectedProductId = "ERROR_OPTIMIZER_V4";
        public const long MaxPwfDownloadBytes = PwfUpdateDiscoveryClient.MaxPwfDownloadBytes;
        public const long MaxExtractedZipBytes = UpdatePackageVerifier.MaxExtractedZipBytes;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly ILicensingService? _licensingService;
        private readonly IReleaseIntegrityVerifier? _integrityVerifier;
        private readonly string _updatesRoot;
        private readonly string _stagingDir;
        private readonly string _backupDir;
        private readonly string _stateFilePath;
        private readonly string _configFilePath;
        private readonly string _installedVersion;
        private readonly UpdateDistributionKind _distributionKind;
        private string _releaseChannel;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly bool _allowNonHttpsInTests;
        private readonly bool _isDefaultMachineUpdatesRoot;
        private readonly Action<UpdateApplyRequest>? _detachedLauncherOverride;

        private ResolvedPwfRelease? _currentRelease;
        private bool _installLaunched;
        private readonly Dictionary<string, UpdateChannelStatus> _channelStatuses = new(StringComparer.OrdinalIgnoreCase);
        private UpdateStatusSnapshot _state;
        private bool _disposed;

        public UpdateStatusSnapshot CurrentState
        {
            get { lock (_stateLock) return CloneSnapshot(_state); }
        }

        public event EventHandler<UpdateStatusSnapshot>? StateChanged;

        public AutoUpdateService(
            ILicensingService? licensingService = null,
            IReleaseIntegrityVerifier? integrityVerifier = null,
            string? updatesDirectoryOverride = null,
            string? installedVersionOverride = null,
            UpdateDistributionKind? distributionOverride = null,
            HttpMessageHandler? httpHandlerOverride = null,
            bool allowNonHttpsInTests = false,
            Action<UpdateApplyRequest>? detachedLauncherOverride = null,
            string? releaseChannelOverride = null)
        {
            _licensingService = licensingService;
            _integrityVerifier = integrityVerifier;
            _updatesRoot = !string.IsNullOrWhiteSpace(updatesDirectoryOverride)
                ? updatesDirectoryOverride!
                : AppEnvironment.ResolveWritableDataDirectory("updates");
            _stagingDir = Path.Combine(_updatesRoot, "staging");
            _backupDir = Path.Combine(_updatesRoot, "backup");
            _stateFilePath = Path.Combine(_updatesRoot, "update_state.json");
            _configFilePath = Path.Combine(_updatesRoot, "update_config.json");
            Directory.CreateDirectory(_updatesRoot);
            Directory.CreateDirectory(_stagingDir);

            _installedVersion = !string.IsNullOrWhiteSpace(installedVersionOverride)
                ? installedVersionOverride!.Trim()
                : ResolveCurrentAppVersion();
            _distributionKind = distributionOverride ?? DetectDistributionKind();
            _releaseChannel = !string.IsNullOrWhiteSpace(releaseChannelOverride)
                ? UpdateVersionHelper.NormalizeChannel(releaseChannelOverride)
                : ResolveReleaseChannel(null);
            _allowNonHttpsInTests = allowNonHttpsInTests;
            _detachedLauncherOverride = detachedLauncherOverride;
            _isDefaultMachineUpdatesRoot = string.IsNullOrWhiteSpace(updatesDirectoryOverride) &&
                string.Equals(
                    _updatesRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.Combine(HostIsolation.CommonAppData, "ErrorOptimizer", "updates"),
                    StringComparison.OrdinalIgnoreCase);

            _httpClient = httpHandlerOverride != null
                ? new HttpClient(httpHandlerOverride, disposeHandler: false)
                : new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttpClient = true;

            var persisted = UpdateInstallerRunner.LoadState(_stateFilePath);
            bool stateDirty = false;
            if (!string.IsNullOrWhiteSpace(persisted.SkippedVersion) &&
                CompareVersions(_installedVersion, persisted.SkippedVersion) >= 0)
            {
                persisted.SkippedVersion = null;
                stateDirty = true;
            }
            if (!string.IsNullOrWhiteSpace(persisted.VerifiedVersion) &&
                CompareVersions(_installedVersion, persisted.VerifiedVersion) >= 0)
            {
                CleanStaleUpdateArtifacts(_stagingDir, _updatesRoot);
            }
            if (stateDirty)
            {
                UpdateInstallerRunner.SaveState(_stateFilePath, persisted);
            }
            if (string.IsNullOrWhiteSpace(releaseChannelOverride) &&
                !string.IsNullOrWhiteSpace(persisted.SelectedChannel) &&
                UpdateVersionHelper.IsValidChannel(persisted.SelectedChannel))
            {
                _releaseChannel = UpdateVersionHelper.NormalizeChannel(persisted.SelectedChannel);
            }

            InitializeDefaultChannelStatuses();
            _state = new UpdateStatusSnapshot
            {
                InstalledVersion = _installedVersion,
                DistributionKind = _distributionKind,
                ReleaseChannel = _releaseChannel,
                Phase = persisted.RollbackOccurred ? UpdateStatePhase.RolledBack : UpdateStatePhase.Idle,
                LastCheckUtc = persisted.LastCheckUtc,
                SkippedVersion = persisted.SkippedVersion,
                RollbackOccurred = persisted.RollbackOccurred,
                ErrorMessage = persisted.LastUpdateError ?? string.Empty,
                ProviderName = "PWFAuth",
                ManifestUrl = null,
                Configured = true,
                Channels = BuildChannelStatusList()
            };
            SyncPublicNotificationContext(_state);
        }

        public async Task<UpdateOperationResult> CheckForUpdatesAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await CheckPwfAuthUpdatesCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<UpdateOperationResult> CheckPwfAuthUpdatesCoreAsync(CancellationToken ct)
        {
            _currentRelease = null;
            _installLaunched = false;

            var checking = CloneSnapshot(_state);
            checking.Configured = true;
            checking.ProviderName = "PWFAuth";
            checking.ManifestUrl = null;
            checking.ReleaseChannel = _releaseChannel;
            checking.StagedPackagePath = null;
            checking.RestartRequired = false;
            checking.Phase = UpdateStatePhase.Checking;
            checking.ErrorMessage = string.Empty;
            checking.RollbackOccurred = false;
            PublishState(checking);

            if (_licensingService == null)
            {
                return FailState("PWF Auth licensing service is not available for update checks.");
            }

            PwfUpdateCheckOutcome outcome = await _licensingService
                .CheckForAppUpdateAsync(_installedVersion, _releaseChannel, ct)
                .ConfigureAwait(false);

            if (!outcome.Success)
            {
                bool isRateLimited = outcome.HttpStatusCode == 429 ||
                    string.Equals(outcome.ErrorCode, PWFAuth.PwfErrorCodes.RateLimited, StringComparison.OrdinalIgnoreCase);
                bool isSessionEnded = string.Equals(outcome.ErrorCode, PWFAuth.PwfErrorCodes.SessionExpired, StringComparison.OrdinalIgnoreCase);
                string err = !string.IsNullOrWhiteSpace(outcome.Message)
                    ? outcome.Message
                    : $"PWF Auth update check failed ({outcome.ErrorCode}).";
                if (isRateLimited)
                {
                    err = "PWF Auth update service rate limit reached. Please wait a moment before retrying.";
                }
                SetChannelStatus(new UpdateChannelStatus
                {
                    Channel = _releaseChannel,
                    Published = false,
                    UpdateAvailable = false,
                    StatusLabel = "Channel Unavailable",
                    ErrorMessage = err
                });
                if (!isRateLimited && !isSessionEnded)
                {
                    await RefreshSecondaryChannelsAsync(_releaseChannel, ct).ConfigureAwait(false);
                }
                var failedSnap = CloneSnapshot(_state);
                failedSnap.Configured = true;
                failedSnap.ProviderName = "PWFAuth";
                failedSnap.ReleaseChannel = _releaseChannel;
                failedSnap.UpdateAvailable = false;
                failedSnap.Phase = UpdateStatePhase.Failed;
                failedSnap.ErrorMessage = err;
                failedSnap.Channels = BuildChannelStatusList();
                PublishState(failedSnap);
                return new UpdateOperationResult
                {
                    Success = false,
                    Message = err,
                    Snapshot = CurrentState
                };
            }

            var persisted = UpdateInstallerRunner.LoadState(_stateFilePath);
            persisted.LastCheckUtc = DateTimeOffset.UtcNow;
            UpdateInstallerRunner.SaveState(_stateFilePath, persisted);

            if (!outcome.UpdateAvailable || outcome.Update == null)
            {
                SetChannelStatus(new UpdateChannelStatus
                {
                    Channel = _releaseChannel,
                    Published = false,
                    UpdateAvailable = false,
                    StatusLabel = "No Release"
                });

                var upToDate = CloneSnapshot(_state);
                upToDate.Configured = true;
                upToDate.ProviderName = "PWFAuth";
                upToDate.ReleaseChannel = _releaseChannel;
                upToDate.LastCheckUtc = persisted.LastCheckUtc;
                upToDate.SkippedVersion = persisted.SkippedVersion;
                upToDate.LatestVersion = null;
                upToDate.Changelog = string.Empty;
                upToDate.NotificationTitle = null;
                upToDate.NotificationMessage = null;
                upToDate.ReleaseDateUtc = null;
                upToDate.MinimumCompatibleVersion = null;
                upToDate.SupportedOs = null;
                upToDate.SupportedArch = null;
                upToDate.ScheduledMandatoryAtUtc = null;
                upToDate.PackageSizeBytes = null;
                upToDate.ExpectedSha256 = null;
                upToDate.DownloadUrl = null;
                upToDate.IsMandatory = false;
                upToDate.Classification = UpdateClassification.Optional;
                upToDate.RolloutPercentage = null;
                upToDate.UpdateAvailable = false;
                upToDate.IsSkipped = false;
                upToDate.Phase = UpdateStatePhase.UpToDate;
                upToDate.VerificationStatus = "Current";
                upToDate.VerificationDetail = "You are running the latest version.";
                upToDate.ErrorMessage = string.Empty;
                upToDate.RollbackOccurred = false;

                await RefreshSecondaryChannelsAsync(_releaseChannel, ct).ConfigureAwait(false);
                upToDate.Channels = BuildChannelStatusList();
                PublishState(upToDate);
                return new UpdateOperationResult
                {
                    Success = true,
                    Message = "ERROR OPTIMIZER V4 is up to date.",
                    Snapshot = CurrentState
                };
            }

            PwfUpdatePayload upd = outcome.Update;
            if (!PwfUpdateDiscoveryClient.IsMatchingChannel(upd.Channel, _releaseChannel))
            {
                string mismatchErr = $"PWF Auth returned a '{upd.Channel}' release while checking '{_releaseChannel}'. Refusing cross-channel update.";
                SetChannelStatus(new UpdateChannelStatus
                {
                    Channel = _releaseChannel,
                    Published = false,
                    UpdateAvailable = false,
                    StatusLabel = "Channel Mismatch",
                    ErrorMessage = mismatchErr
                });
                return FailState(mismatchErr);
            }

            if (!PwfUpdateDiscoveryClient.TryValidatePwfUpdatePayload(upd, _installedVersion, _allowNonHttpsInTests, out string validationError))
            {
                SetChannelStatus(new UpdateChannelStatus
                {
                    Channel = _releaseChannel,
                    Published = false,
                    LatestVersion = string.IsNullOrWhiteSpace(upd.Version) ? null : upd.Version,
                    UpdateAvailable = false,
                    StatusLabel = "Validation Failed",
                    ErrorMessage = validationError
                });
                return FailState(validationError);
            }

            if (!PwfUpdateDiscoveryClient.CheckCompatibilityAndRollout(
                    upd,
                    _installedVersion,
                    _licensingService?.CurrentState.MaskedDeviceId,
                    out bool isCompatible,
                    out string? compatReason,
                    out bool rolloutDeferred,
                    out int? rolloutPct))
            {
                SetChannelStatus(PwfUpdateDiscoveryClient.CreatePublishedChannelStatus(
                    _releaseChannel,
                    upd,
                    isNewer: false,
                    isCompatible: isCompatible,
                    compatReason: compatReason,
                    rolloutDeferred: rolloutDeferred,
                    rolloutPct: rolloutPct));

                var incompat = CloneSnapshot(_state);
                incompat.Configured = true;
                incompat.ProviderName = "PWFAuth";
                incompat.ReleaseChannel = _releaseChannel;
                incompat.LastCheckUtc = persisted.LastCheckUtc;
                incompat.LatestVersion = upd.Version;
                incompat.MinimumCompatibleVersion = upd.MinimumCompatibleVersion;
                incompat.SupportedOs = upd.SupportedOs;
                incompat.SupportedArch = upd.SupportedArch;
                incompat.RolloutPercentage = rolloutPct;
                incompat.ScheduledMandatoryAtUtc = upd.ScheduledMandatoryAtUtc;
                incompat.Compatible = isCompatible;
                incompat.CompatibilityReason = compatReason;
                incompat.UpdateAvailable = false;

                await RefreshSecondaryChannelsAsync(_releaseChannel, ct).ConfigureAwait(false);
                incompat.Channels = BuildChannelStatusList();

                if (rolloutDeferred)
                {
                    incompat.Phase = UpdateStatePhase.UpToDate;
                    incompat.VerificationStatus = "StagedRollout";
                    incompat.VerificationDetail = compatReason ?? "Staged rollout has not reached this device yet.";
                    incompat.ErrorMessage = string.Empty;
                    PublishState(incompat);
                    return new UpdateOperationResult
                    {
                        Success = true,
                        Message = incompat.VerificationDetail,
                        Snapshot = CurrentState
                    };
                }

                incompat.Phase = UpdateStatePhase.Failed;
                incompat.VerificationStatus = "INCOMPATIBLE";
                incompat.VerificationDetail = compatReason ?? "Update is not compatible with this system.";
                incompat.ErrorMessage = incompat.VerificationDetail;
                PublishState(incompat);
                return new UpdateOperationResult
                {
                    Success = false,
                    Message = incompat.ErrorMessage,
                    Snapshot = CurrentState
                };
            }

            bool isNewer = CompareVersions(upd.Version, _installedVersion) > 0;
            bool scheduledMandReached = UpdateVersionHelper.IsScheduledMandatoryReached(upd.ScheduledMandatoryAtUtc);
            bool effectiveMandatory = upd.IsMandatory || scheduledMandReached;
            UpdateClassification classification = effectiveMandatory
                ? UpdateClassification.CriticalSecurity
                : UpdateClassification.Optional;

            SetChannelStatus(PwfUpdateDiscoveryClient.CreatePublishedChannelStatus(
                _releaseChannel,
                upd,
                isNewer: isNewer,
                isCompatible: true,
                compatReason: null,
                rolloutDeferred: false,
                rolloutPct: rolloutPct));

            if (!isNewer)
            {
                var upToDate = CloneSnapshot(_state);
                upToDate.Configured = true;
                upToDate.ProviderName = "PWFAuth";
                upToDate.ReleaseChannel = _releaseChannel;
                upToDate.LastCheckUtc = persisted.LastCheckUtc;
                upToDate.SkippedVersion = persisted.SkippedVersion;
                upToDate.LatestVersion = upd.Version;
                upToDate.UpdateAvailable = false;
                upToDate.IsSkipped = false;
                upToDate.Compatible = true;
                upToDate.CompatibilityReason = null;
                upToDate.Phase = UpdateStatePhase.UpToDate;
                upToDate.VerificationStatus = "Current";
                upToDate.VerificationDetail = "You are running the latest version.";
                upToDate.ErrorMessage = string.Empty;
                await RefreshSecondaryChannelsAsync(_releaseChannel, ct).ConfigureAwait(false);
                upToDate.Channels = BuildChannelStatusList();
                PublishState(upToDate);
                return new UpdateOperationResult
                {
                    Success = true,
                    Message = "ERROR OPTIMIZER V4 is up to date.",
                    Snapshot = CurrentState
                };
            }

            _currentRelease = new ResolvedPwfRelease
            {
                Version = upd.Version,
                Channel = _releaseChannel,
                Classification = classification,
                IsMandatory = effectiveMandatory,
                NotificationTitle = upd.NotificationTitle,
                NotificationMessage = upd.NotificationMessage,
                ReleaseDateUtc = upd.ReleaseDateUtc,
                Changelog = upd.Changelog ?? string.Empty,
                MinimumCompatibleVersion = upd.MinimumCompatibleVersion,
                RolloutPercentage = rolloutPct,
                ScheduledMandatoryAtUtc = upd.ScheduledMandatoryAtUtc,
                SupportedOs = upd.SupportedOs,
                SupportedArch = upd.SupportedArch,
                DownloadUrl = upd.DownloadUrl!.Trim(),
                Sha256 = upd.Sha256!.Trim().ToLowerInvariant(),
                PackageSizeBytes = upd.PackageSizeBytes,
                DownloadToken = upd.DownloadToken
            };

            bool isSkipped = !effectiveMandatory &&
                             !string.IsNullOrWhiteSpace(persisted.SkippedVersion) &&
                             string.Equals(persisted.SkippedVersion, upd.Version, StringComparison.OrdinalIgnoreCase);

            var avail = CloneSnapshot(_state);
            avail.Configured = true;
            avail.ProviderName = "PWFAuth";
            avail.ManifestUrl = null;
            avail.LastCheckUtc = persisted.LastCheckUtc;
            avail.SkippedVersion = persisted.SkippedVersion;
            avail.LatestVersion = upd.Version;
            avail.MinimumCompatibleVersion = upd.MinimumCompatibleVersion;
            avail.RolloutPercentage = rolloutPct;
            avail.ScheduledMandatoryAtUtc = upd.ScheduledMandatoryAtUtc;
            avail.SupportedOs = upd.SupportedOs;
            avail.SupportedArch = upd.SupportedArch;
            avail.Compatible = true;
            avail.CompatibilityReason = null;
            avail.Classification = classification;
            avail.IsMandatory = effectiveMandatory;
            avail.NotificationTitle = upd.NotificationTitle;
            avail.NotificationMessage = upd.NotificationMessage;
            avail.ReleaseDateUtc = upd.ReleaseDateUtc;
            avail.ReleaseChannel = _currentRelease.Channel;
            avail.Changelog = _currentRelease.Changelog;
            avail.DownloadUrl = _currentRelease.DownloadUrl;
            avail.ExpectedSha256 = _currentRelease.Sha256;
            avail.PackageSizeBytes = upd.PackageSizeBytes;
            avail.IsSkipped = isSkipped;
            avail.UpdateAvailable = true;
            avail.ErrorMessage = string.Empty;
            avail.RollbackOccurred = false;
            avail.Phase = UpdateStatePhase.Available;
            avail.VerificationStatus = "Pending";
            avail.VerificationDetail = isSkipped
                ? $"Optional version {upd.Version} was skipped by user."
                : $"Version {upd.Version} is available for download from PWF Auth.";

            await RefreshSecondaryChannelsAsync(_releaseChannel, ct).ConfigureAwait(false);
            avail.Channels = BuildChannelStatusList();
            PublishState(avail);

            return new UpdateOperationResult
            {
                Success = true,
                Message = $"Update v{upd.Version} is available.",
                Snapshot = CurrentState
            };
        }

        public async Task<UpdateOperationResult> DownloadUpdateAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_currentRelease == null || !_state.UpdateAvailable || string.IsNullOrWhiteSpace(_state.DownloadUrl))
                {
                    return FailState("Check for updates first before downloading.");
                }
                if (CompareVersions(_currentRelease.Version, _installedVersion) <= 0)
                {
                    return FailState($"Version {_currentRelease.Version} is already installed (current version: {_installedVersion}).");
                }
                if (!string.Equals(_currentRelease.Channel, _releaseChannel, StringComparison.OrdinalIgnoreCase))
                {
                    return FailState($"Refusing download: release channel '{_currentRelease.Channel}' does not match selected channel '{_releaseChannel}'.");
                }

                string url = _currentRelease.DownloadUrl;
                if (!UpdatePackageVerifier.IsAllowedEndpointUri(url, _allowNonHttpsInTests, out var uriErr))
                {
                    return FailState(uriErr!);
                }

                string stagedDownloadPath = Path.Combine(_stagingDir, $"ErrorOptimizer-{_currentRelease.Version}-{_distributionKind}.zip");
                string partialPath = stagedDownloadPath + ".partial";

                var downloading = CloneSnapshot(_state);
                downloading.Phase = UpdateStatePhase.Downloading;
                downloading.DownloadProgressPercent = 0;
                downloading.DownloadedBytes = 0;
                downloading.TotalBytes = _state.PackageSizeBytes ?? 0;
                downloading.ErrorMessage = string.Empty;
                downloading.VerificationStatus = "Downloading";
                PublishState(downloading);

                try
                {
                    if (File.Exists(partialPath)) File.Delete(partialPath);
                    using var reqMsg = new HttpRequestMessage(HttpMethod.Get, url);
                    reqMsg.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true, MustRevalidate = true };
                    reqMsg.Headers.Pragma.ParseAdd("no-cache");

                    if (!string.IsNullOrWhiteSpace(_currentRelease.DownloadToken))
                    {
                        reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _currentRelease.DownloadToken);
                    }
                    if (Uri.TryCreate(url, UriKind.Absolute, out var downloadUri) &&
                        _licensingService?.TryGetUpdateDownloadAuth(downloadUri, _allowNonHttpsInTests, out var pwfAuth) == true &&
                        pwfAuth != null)
                    {
                        if (!string.IsNullOrWhiteSpace(pwfAuth.AppSecret))
                            reqMsg.Headers.TryAddWithoutValidation("X-App-Secret", pwfAuth.AppSecret);
                        if (!string.IsNullOrWhiteSpace(pwfAuth.SessionId))
                            reqMsg.Headers.TryAddWithoutValidation("X-Session-Id", pwfAuth.SessionId);
                        else if (!string.IsNullOrWhiteSpace(pwfAuth.LicenseKey))
                            reqMsg.Headers.TryAddWithoutValidation("X-License-Key", pwfAuth.LicenseKey);
                    }

                    using var resp = await _httpClient.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return FailState($"Download failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
                    }

                    long? contentLen = resp.Content.Headers.ContentLength;
                    if (contentLen.HasValue && contentLen.Value > MaxPwfDownloadBytes)
                    {
                        return FailVerification("SIZE_LIMIT_EXCEEDED", $"Remote package ({contentLen.Value} B) exceeds maximum supported PWF Auth package cap ({MaxPwfDownloadBytes} B).");
                    }

                    long expectedTotal = contentLen ?? _state.PackageSizeBytes ?? 0;
                    await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var fs = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buf = new byte[81920];
                        long readTotal = 0;
                        int lastReportedPct = -1;
                        int n;
                        while ((n = await remoteStream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            readTotal += n;
                            if (readTotal > MaxPwfDownloadBytes)
                            {
                                TryDeleteFile(partialPath);
                                return FailVerification("SIZE_LIMIT_EXCEEDED", "Update stream exceeded maximum supported size cap.");
                            }
                            await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                            int pct = expectedTotal > 0 ? (int)Math.Clamp((readTotal * 100L) / expectedTotal, 0, 100) : 0;
                            if (pct != lastReportedPct)
                            {
                                lastReportedPct = pct;
                                var prog = CloneSnapshot(_state);
                                prog.Phase = UpdateStatePhase.Downloading;
                                prog.DownloadedBytes = readTotal;
                                prog.TotalBytes = expectedTotal > 0 ? expectedTotal : readTotal;
                                prog.DownloadProgressPercent = pct;
                                PublishState(prog);
                            }
                        }
                    }

                    long actualLen = new FileInfo(partialPath).Length;
                    if (_state.PackageSizeBytes.HasValue && _state.PackageSizeBytes.Value > 0 && actualLen != _state.PackageSizeBytes.Value)
                    {
                        TryDeleteFile(partialPath);
                        return FailVerification("SIZE_MISMATCH", $"Downloaded package size ({actualLen} B) does not match expected size ({_state.PackageSizeBytes.Value} B).");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    TryDeleteFile(partialPath);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteFile(partialPath);
                    return FailState($"Update download interrupted: {ex.Message}");
                }

                var verifying = CloneSnapshot(_state);
                verifying.Phase = UpdateStatePhase.Verifying;
                verifying.DownloadProgressPercent = 100;
                verifying.VerificationStatus = "Verifying";
                verifying.VerificationDetail = "Verifying SHA-256 digest and RSA-SHA256 release integrity...";
                PublishState(verifying);

                string actualSha = UpdatePackageVerifier.ComputeSha256Hex(partialPath);
                if (!string.Equals(actualSha, _currentRelease.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(partialPath);
                    return FailVerification("SHA256_MISMATCH", "Package SHA-256 verification failed. The download may be corrupted or tampered with.");
                }

                if (!UpdatePackageVerifier.HasZipMagic(partialPath))
                {
                    TryDeleteFile(partialPath);
                    return FailVerification(
                        "UNSUPPORTED_PACKAGE_FORMAT",
                        "PWF Auth updates require a ZIP release package containing signed release_integrity.json and release_integrity.sig.");
                }

                if (!UpdatePackageVerifier.TryExtractAndVerifyReleaseZip(
                        partialPath,
                        _stagingDir,
                        _currentRelease.Version,
                        _distributionKind,
                        _integrityVerifier,
                        out string verifiedPayloadDir,
                        out int verifiedFilesCount,
                        out string rsaCode,
                        out string rsaError))
                {
                    TryDeleteFile(partialPath);
                    return FailVerification(rsaCode, rsaError);
                }

                TryDeleteFile(partialPath);

                var verifiedZip = CloneSnapshot(_state);
                verifiedZip.Phase = UpdateStatePhase.Verified;
                verifiedZip.DownloadProgressPercent = 100;
                verifiedZip.DownloadedBytes = _state.PackageSizeBytes ?? verifiedZip.DownloadedBytes;
                verifiedZip.TotalBytes = verifiedZip.DownloadedBytes;
                verifiedZip.StagedPackagePath = verifiedPayloadDir;
                verifiedZip.VerificationStatus = "Verified";
                verifiedZip.VerificationDetail = $"SHA-256 and RSA-SHA256 release integrity verified ({verifiedFilesCount} signed files).";
                verifiedZip.RestartRequired = true;
                verifiedZip.ErrorMessage = string.Empty;
                PublishState(verifiedZip);

                return new UpdateOperationResult
                {
                    Success = true,
                    Message = $"Update v{_currentRelease.Version} verified and staged for installation.",
                    Snapshot = CurrentState
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<UpdateOperationResult> SkipVersionAsync(string version, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(version))
            {
                return FailState("Version identifier is required to skip.");
            }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_currentRelease != null &&
                    string.Equals(_currentRelease.Version, version.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    _currentRelease.Classification != UpdateClassification.Optional)
                {
                    return new UpdateOperationResult
                    {
                        Success = false,
                        Message = "Recommended and Critical Security updates cannot be permanently skipped.",
                        Snapshot = CurrentState
                    };
                }

                var persisted = UpdateInstallerRunner.LoadState(_stateFilePath);
                persisted.SkippedVersion = version.Trim();
                UpdateInstallerRunner.SaveState(_stateFilePath, persisted);

                var next = CloneSnapshot(_state);
                next.SkippedVersion = persisted.SkippedVersion;
                next.IsSkipped = string.Equals(next.LatestVersion, persisted.SkippedVersion, StringComparison.OrdinalIgnoreCase) &&
                                 next.Classification == UpdateClassification.Optional;
                PublishState(next);

                return new UpdateOperationResult
                {
                    Success = true,
                    Message = $"Optional update {persisted.SkippedVersion} skipped.",
                    Snapshot = CurrentState
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<UpdateOperationResult> SetChannelAsync(string channel, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!UpdateVersionHelper.IsValidChannel(channel))
            {
                return FailState($"Unsupported release channel '{channel}'. Valid channels: stable, beta, alpha.");
            }

            string normalized = UpdateVersionHelper.NormalizeChannel(channel);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _releaseChannel = normalized;
                var persisted = UpdateInstallerRunner.LoadState(_stateFilePath);
                persisted.SelectedChannel = normalized;
                UpdateInstallerRunner.SaveState(_stateFilePath, persisted);

                _currentRelease = null;
                var next = CloneSnapshot(_state);
                next.ReleaseChannel = normalized;
                next.LatestVersion = null;
                next.UpdateAvailable = false;
                next.IsSkipped = false;
                next.Classification = UpdateClassification.Optional;
                next.IsMandatory = false;
                next.NotificationTitle = null;
                next.NotificationMessage = null;
                next.ReleaseDateUtc = null;
                next.Changelog = string.Empty;
                next.MinimumCompatibleVersion = null;
                next.RolloutPercentage = null;
                next.ScheduledMandatoryAtUtc = null;
                next.SupportedOs = null;
                next.SupportedArch = null;
                next.Compatible = true;
                next.CompatibilityReason = null;
                next.PackageSizeBytes = null;
                next.DownloadUrl = null;
                next.ExpectedSha256 = null;
                next.Phase = UpdateStatePhase.Idle;
                next.VerificationStatus = "Pending";
                next.VerificationDetail = string.Empty;
                next.StagedPackagePath = null;
                next.RestartRequired = false;
                next.ErrorMessage = string.Empty;
                PublishState(next);
            }
            finally
            {
                _gate.Release();
            }

            return await CheckForUpdatesAsync(ct).ConfigureAwait(false);
        }

        public async Task<UpdateOperationResult> PrepareAndLaunchInstallerAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_installLaunched || UpdateInstallerRunner.IsUpdateApplyInProgress())
                {
                    return FailState("An update installation is already in progress.");
                }

                bool stagedExists = !string.IsNullOrWhiteSpace(_state.StagedPackagePath) &&
                                    Directory.Exists(_state.StagedPackagePath);

                if (_state.Phase != UpdateStatePhase.Verified ||
                    !stagedExists ||
                    string.IsNullOrWhiteSpace(_state.LatestVersion))
                {
                    return FailState("A verified update package must be downloaded before installation.");
                }
                if (CompareVersions(_state.LatestVersion!, _installedVersion) <= 0)
                {
                    return FailState($"Update version v{_state.LatestVersion} is not newer than installed v{_installedVersion}.");
                }
                if (!string.Equals(_state.ReleaseChannel, _releaseChannel, StringComparison.OrdinalIgnoreCase) ||
                    (_currentRelease != null && !string.Equals(_currentRelease.Channel, _releaseChannel, StringComparison.OrdinalIgnoreCase)))
                {
                    return FailState($"Refusing installation: staged update does not belong to active channel '{_releaseChannel}'.");
                }

                string targetExe = Environment.ProcessPath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(targetExe))
                {
                    return FailState("Cannot resolve active executable path for update replacement.");
                }

                string reqInstallDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string exeParentDir = Path.GetFullPath(Path.GetDirectoryName(targetExe) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (_detachedLauncherOverride == null &&
                    !string.Equals(exeParentDir, reqInstallDir, StringComparison.OrdinalIgnoreCase))
                {
                    return FailState($"Active executable directory '{exeParentDir}' does not match application installation directory '{reqInstallDir}'.");
                }

                var req = new UpdateApplyRequest
                {
                    ParentPid = Environment.ProcessId,
                    DistributionKind = _distributionKind,
                    TargetExePath = targetExe,
                    TargetInstallDir = reqInstallDir,
                    PackagePath = _state.StagedPackagePath!,
                    BackupDir = Path.Combine(_backupDir, _installedVersion),
                    ExpectedVersion = _state.LatestVersion!,
                    StateFilePath = _stateFilePath,
                    RequireRsaIntegrity = true
                };

                var installing = CloneSnapshot(_state);
                installing.Phase = UpdateStatePhase.Installing;
                installing.InstallProgressPercent = 35;
                installing.RestartRequired = true;
                PublishState(installing);

                if (_detachedLauncherOverride != null)
                {
                    _detachedLauncherOverride(req);
                }
                else
                {
                    LaunchDetachedUpdaterHost(req);
                }

                _installLaunched = true;

                return new UpdateOperationResult
                {
                    Success = true,
                    LaunchUpdaterDetached = true,
                    Message = $"Update installer launched. Restarting to apply v{_state.LatestVersion}...",
                    Snapshot = CurrentState
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task RefreshSecondaryChannelsAsync(string activeChannel, CancellationToken ct)
        {
            if (_licensingService == null)
                return;

            foreach (string ch in PwfUpdateDiscoveryClient.SupportedChannels)
            {
                if (string.Equals(ch, activeChannel, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    PwfUpdateCheckOutcome outcome = await _licensingService.CheckForAppUpdateAsync(_installedVersion, ch, ct).ConfigureAwait(false);
                    if (!outcome.Success)
                    {
                        bool isSecondaryRateLimited = outcome.HttpStatusCode == 429 ||
                            string.Equals(outcome.ErrorCode, PWFAuth.PwfErrorCodes.RateLimited, StringComparison.OrdinalIgnoreCase);
                        string secErr = isSecondaryRateLimited
                            ? "Rate limit reached while checking this channel."
                            : (!string.IsNullOrWhiteSpace(outcome.Message)
                                ? outcome.Message
                                : $"PWF Auth check failed ({outcome.ErrorCode}).");
                        SetChannelStatus(new UpdateChannelStatus
                        {
                            Channel = ch,
                            Published = false,
                            UpdateAvailable = false,
                            StatusLabel = "Channel Unavailable",
                            ErrorMessage = secErr
                        });
                        continue;
                    }

                    if (!outcome.UpdateAvailable || outcome.Update == null)
                    {
                        SetChannelStatus(new UpdateChannelStatus
                        {
                            Channel = ch,
                            Published = false,
                            UpdateAvailable = false,
                            StatusLabel = "No Release"
                        });
                        continue;
                    }

                    PwfUpdatePayload upd = outcome.Update;
                    string secValErr = string.Empty;
                    if (!PwfUpdateDiscoveryClient.IsMatchingChannel(upd.Channel, ch) ||
                        !PwfUpdateDiscoveryClient.TryValidatePwfUpdatePayload(upd, _installedVersion, _allowNonHttpsInTests, out secValErr))
                    {
                        SetChannelStatus(new UpdateChannelStatus
                        {
                            Channel = ch,
                            Published = false,
                            UpdateAvailable = false,
                            StatusLabel = "Channel Unavailable",
                            ErrorMessage = !PwfUpdateDiscoveryClient.IsMatchingChannel(upd.Channel, ch)
                                ? $"Rejected cross-channel '{upd.Channel}' release on '{ch}'."
                                : secValErr
                        });
                        continue;
                    }

                    bool compatOk = PwfUpdateDiscoveryClient.CheckCompatibilityAndRollout(
                        upd,
                        _installedVersion,
                        _licensingService?.CurrentState.MaskedDeviceId,
                        out bool isCompatible,
                        out string? compatReason,
                        out bool rolloutDeferred,
                        out int? rolloutPct);

                    bool isNewer = compatOk && CompareVersions(upd.Version, _installedVersion) > 0;
                    SetChannelStatus(PwfUpdateDiscoveryClient.CreatePublishedChannelStatus(
                        ch,
                        upd,
                        isNewer: isNewer,
                        isCompatible: isCompatible,
                        compatReason: compatReason,
                        rolloutDeferred: rolloutDeferred,
                        rolloutPct: rolloutPct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Non-fatal secondary channel failure preserves prior channel status
                }
            }
        }

        private static void LaunchDetachedUpdaterHost(UpdateApplyRequest req)
        {
            string updaterDir = Path.Combine(Path.GetDirectoryName(req.StateFilePath)!, "updater");
            Directory.CreateDirectory(updaterDir);
            string updaterExe = Path.Combine(updaterDir, "ERROR_OPTIMIZER_UPDATER.exe");
            File.Copy(req.TargetExePath, updaterExe, overwrite: true);

            string reqPath = Path.Combine(updaterDir, "apply_request.json");
            File.WriteAllText(reqPath, JsonSerializer.Serialize(req));

            var psi = new ProcessStartInfo
            {
                FileName = updaterExe,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("--eo-apply-update");
            psi.ArgumentList.Add(reqPath);
            Process.Start(psi);
        }

        // Exposed static helpers for existing callers/tests
        internal static bool TryValidatePwfUpdatePayload(
            PwfUpdatePayload? upd,
            string installedVersion,
            bool allowNonHttpsInTests,
            out string error)
            => PwfUpdateDiscoveryClient.TryValidatePwfUpdatePayload(upd, installedVersion, allowNonHttpsInTests, out error);

        internal static bool CheckCompatibilityAndRollout(
            PwfUpdatePayload upd,
            string installedVersion,
            string? deviceSeed,
            out bool compatible,
            out string? reason,
            out bool rolloutDeferred,
            out int? rolloutPct)
            => PwfUpdateDiscoveryClient.CheckCompatibilityAndRollout(upd, installedVersion, deviceSeed, out compatible, out reason, out rolloutDeferred, out rolloutPct);

        internal static bool IsScheduledMandatoryReached(string? scheduledIso)
            => UpdateVersionHelper.IsScheduledMandatoryReached(scheduledIso);

        public static UpdateDistributionKind DetectDistributionKind()
            => UpdateVersionHelper.DetectDistributionKind();

        public static string ResolveCurrentAppVersion()
            => UpdateVersionHelper.ResolveCurrentAppVersion();

        public static int CompareVersions(string left, string right)
            => UpdateVersionHelper.CompareVersions(left, right);

        internal static bool TryParseSemVer(string? raw, out Version parsed, out string? preRelease)
            => UpdateVersionHelper.TryParseSemVer(raw, out parsed, out preRelease);

        private string ResolveReleaseChannel(string? overrideChannel)
        {
            if (!string.IsNullOrWhiteSpace(overrideChannel))
                return UpdateVersionHelper.NormalizeChannel(overrideChannel);
            try
            {
                if (File.Exists(_configFilePath))
                {
                    var cfg = JsonSerializer.Deserialize<UpdateConfigFile>(
                        File.ReadAllText(_configFilePath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (!string.IsNullOrWhiteSpace(cfg?.ReleaseChannel) && UpdateVersionHelper.IsValidChannel(cfg.ReleaseChannel))
                        return UpdateVersionHelper.NormalizeChannel(cfg.ReleaseChannel);
                }
            }
            catch { }
            return "stable";
        }

        private void InitializeDefaultChannelStatuses()
        {
            foreach (string ch in PwfUpdateDiscoveryClient.SupportedChannels)
            {
                _channelStatuses[ch] = new UpdateChannelStatus
                {
                    Channel = ch,
                    Published = false,
                    UpdateAvailable = false,
                    StatusLabel = "No Release"
                };
            }
        }

        private void SetChannelStatus(UpdateChannelStatus status)
        {
            string key = UpdateVersionHelper.NormalizeChannel(status.Channel);
            status.Channel = key;
            _channelStatuses[key] = PwfUpdateDiscoveryClient.CloneChannelStatus(status);
        }

        private List<UpdateChannelStatus> BuildChannelStatusList()
        {
            var list = new List<UpdateChannelStatus>(PwfUpdateDiscoveryClient.SupportedChannels.Length);
            foreach (string ch in PwfUpdateDiscoveryClient.SupportedChannels)
            {
                list.Add(_channelStatuses.TryGetValue(ch, out var existing)
                    ? PwfUpdateDiscoveryClient.CloneChannelStatus(existing)
                    : new UpdateChannelStatus { Channel = ch, Published = false, UpdateAvailable = false, StatusLabel = "No Release" });
            }
            return list;
        }

        private static void CleanStaleUpdateArtifacts(string stagingDir, string updatesRoot)
        {
            try
            {
                if (Directory.Exists(stagingDir))
                {
                    foreach (string dir in Directory.GetDirectories(stagingDir))
                        TryDeleteDir(dir);
                    foreach (string f in Directory.GetFiles(stagingDir, "*.partial"))
                        TryDeleteFile(f);
                }
                string reqFile = Path.Combine(updatesRoot, "updater", "apply_request.json");
                TryDeleteFile(reqFile);
            }
            catch { }
        }

        private UpdateOperationResult FailState(string message)
        {
            var next = CloneSnapshot(_state);
            next.Phase = UpdateStatePhase.Failed;
            next.ErrorMessage = message;
            PublishState(next);
            return new UpdateOperationResult
            {
                Success = false,
                Message = message,
                Snapshot = CurrentState
            };
        }

        private UpdateOperationResult FailVerification(string code, string message)
        {
            var next = CloneSnapshot(_state);
            next.Phase = UpdateStatePhase.Failed;
            next.VerificationStatus = code;
            next.VerificationDetail = message;
            next.ErrorMessage = message;
            next.RestartRequired = false;
            next.StagedPackagePath = null;
            PublishState(next);
            return new UpdateOperationResult
            {
                Success = false,
                Message = message,
                Snapshot = CurrentState
            };
        }

        private void PublishState(UpdateStatusSnapshot snapshot)
        {
            UpdateStatusSnapshot copy;
            lock (_stateLock)
            {
                _state = CloneSnapshot(snapshot);
                copy = CloneSnapshot(_state);
            }
            SyncPublicNotificationContext(copy);
            try { StateChanged?.Invoke(this, copy); } catch { }
        }

        private void SyncPublicNotificationContext(UpdateStatusSnapshot snap)
        {
            if (!_isDefaultMachineUpdatesRoot)
                return;

            try
            {
                bool notifEnabled = true;
                try
                {
                    notifEnabled = Config.UnifiedSettingsStore.LoadSafe().UpdateNotificationsEnabled;
                }
                catch { }

                Notifications.UpdateNotificationContextStore.TrySyncUpdateMetadata(
                    snap.ReleaseChannel,
                    snap.InstalledVersion,
                    snap.SkippedVersion,
                    notificationsEnabled: notifEnabled);
            }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void TryDeleteDir(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
        }

        private static UpdateStatusSnapshot CloneSnapshot(UpdateStatusSnapshot s) => new()
        {
            InstalledVersion = s.InstalledVersion,
            LatestVersion = s.LatestVersion,
            UpdateAvailable = s.UpdateAvailable,
            IsSkipped = s.IsSkipped,
            Classification = s.Classification,
            IsMandatory = s.IsMandatory,
            NotificationTitle = s.NotificationTitle,
            NotificationMessage = s.NotificationMessage,
            ReleaseDateUtc = s.ReleaseDateUtc,
            ReleaseChannel = s.ReleaseChannel,
            Changelog = s.Changelog,
            MinimumCompatibleVersion = s.MinimumCompatibleVersion,
            RolloutPercentage = s.RolloutPercentage,
            ScheduledMandatoryAtUtc = s.ScheduledMandatoryAtUtc,
            SupportedOs = s.SupportedOs,
            SupportedArch = s.SupportedArch,
            Compatible = s.Compatible,
            CompatibilityReason = s.CompatibilityReason,
            PackageSizeBytes = s.PackageSizeBytes,
            DownloadUrl = s.DownloadUrl,
            ExpectedSha256 = s.ExpectedSha256,
            DistributionKind = s.DistributionKind,
            Phase = s.Phase,
            DownloadProgressPercent = s.DownloadProgressPercent,
            DownloadedBytes = s.DownloadedBytes,
            TotalBytes = s.TotalBytes,
            VerificationStatus = s.VerificationStatus,
            VerificationDetail = s.VerificationDetail,
            InstallProgressPercent = s.InstallProgressPercent,
            RestartRequired = s.RestartRequired,
            LastCheckUtc = s.LastCheckUtc,
            SkippedVersion = s.SkippedVersion,
            ProviderName = s.ProviderName,
            ManifestUrl = s.ManifestUrl,
            Configured = s.Configured,
            StagedPackagePath = s.StagedPackagePath,
            RollbackOccurred = s.RollbackOccurred,
            ErrorMessage = s.ErrorMessage,
            Channels = s.Channels?.ConvertAll(PwfUpdateDiscoveryClient.CloneChannelStatus) ?? new List<UpdateChannelStatus>()
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _gate.Dispose();
            if (_ownsHttpClient) _httpClient.Dispose();
        }
    }
}
