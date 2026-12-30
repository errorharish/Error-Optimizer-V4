#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;
using PWFAuth;

namespace BiosOptimizer.Core.Implementations.Licensing
{
    public sealed class PwfParsedReply
    {
        public bool Success { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? SupportId { get; set; }
        public string? SessionId { get; set; }
        public int HeartbeatIntervalSeconds { get; set; }
        public DateTimeOffset? ExpiresAtUtc { get; set; }
        public int? DaysRemaining { get; set; }
        public int? DevicesUsed { get; set; }
        public int? MaxDevices { get; set; }
        public DateTimeOffset? NextResetAtUtc { get; set; }
        public string? PlanName { get; set; }
        public List<LicenseEntitlementInfo> Entitlements { get; set; } = new();
    }

    public sealed class PwfSdkCallOutcome
    {
        public bool IsResponseReturned { get; set; }
        public PwfParsedReply? Reply { get; set; }
        public PwfSdkExceptionKind ExceptionKind { get; set; } = PwfSdkExceptionKind.None;
        public int? HttpStatusCode { get; set; }
        public string ExceptionMessage { get; set; } = string.Empty;
    }

    public sealed class PwfSessionEndedInfo : EventArgs
    {
        public string ErrorCode { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public bool IsNetworkFailure { get; init; }
        public bool EndsSession { get; init; }
    }

    /// <summary>
    /// In-memory-only credentials attached solely to HTTPS download requests targeting the
    /// verified PWF Auth host. Never serialized into IPC contracts, snapshots, or logs.
    /// </summary>
    public sealed class PwfUpdateDownloadAuth
    {
        public string AppSecret { get; init; } = string.Empty;
        public string? SessionId { get; init; }
        public string? LicenseKey { get; init; }
    }

    public sealed class PwfEcosystemFetchOutcome
    {
        public bool Success { get; set; }
        public bool IsNetworkOrServerError { get; set; }
        public bool EndsSession { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;
        public PwfAppConfigurationSnapshot? Configuration { get; set; }
        public List<LicenseEntitlementInfo>? Addons { get; set; }
    }

    public sealed class PwfLogoutOutcome
    {
        public bool Success { get; set; }
        public bool IsNetworkOrServerError { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int? HttpStatusCode { get; set; }
    }

    /// <summary>
    /// Thin abstraction over <see cref="PwfClient"/> so production code holds exactly one
    /// official SDK instance while unit tests substitute deterministic mocked SDK outcomes.
    /// </summary>
    public interface IPwfAuthSdkSession : IDisposable
    {
        bool IsSignedIn { get; }
        string? SessionId { get; }
        string? SupportId { get; }
        int HeartbeatIntervalSeconds { get; }
        string? HardwareId => null;
        Uri? BaseUri => null;
        IReadOnlyList<LicenseEntitlementInfo> Entitlements => Array.Empty<LicenseEntitlementInfo>();

        event EventHandler<PwfSessionEndedInfo>? SessionEnded;
        event EventHandler? AddonsChanged { add { } remove { } }

        Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default);
        Task<PwfSdkCallOutcome> ResetHardwareIdAsync(string licenseKey, string reason = "Reset from app", CancellationToken ct = default)
            => Task.FromResult(new PwfSdkCallOutcome { IsResponseReturned = false, ExceptionMessage = "HWID reset is not implemented." });
        Task<PwfSdkCallOutcome> CheckKeyAsync(string licenseKey, CancellationToken ct = default)
            => Task.FromResult(new PwfSdkCallOutcome { IsResponseReturned = false });
        Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
            => Task.FromResult(new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false, Message = "Up to date." });
        Task<PwfEcosystemFetchOutcome> FetchEcosystemSnapshotAsync(bool includeAuthenticatedData, CancellationToken ct = default)
            => Task.FromResult(new PwfEcosystemFetchOutcome { Success = true, Configuration = new PwfAppConfigurationSnapshot { ConnectionStatus = "Connected", LastSyncUtc = DateTimeOffset.UtcNow } });
        Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default) => Task.FromResult(false);
        Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default)
            => Task.FromResult(new PwfProtectedResourceInfo { Name = resourceName, Available = false, StatusNote = "Not fetched." });
        Task<(string? DiscordUrl, string? InstagramUrl)> TryGetSocialLinksAsync(CancellationToken ct = default) => Task.FromResult<(string?, string?)>((null, null));
        void StartHeartbeat();
        void StopHeartbeat();
        Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Official PWF Auth .NET SDK (v1.11.1) transport wrapper owning a single <see cref="PwfClient"/>.
    /// </summary>
    internal sealed class PwfAuthSdkSession : IPwfAuthSdkSession
    {
        private readonly PwfClient _client;
        private readonly HttpClient _httpClient;
        private readonly Uri _baseUri;
        private bool _disposed;

        public bool IsSignedIn => !_disposed && _client.IsSignedIn;
        public string? SessionId => _disposed ? null : _client.SessionId;
        public string? SupportId => _disposed ? null : _client.SupportId;
        public int HeartbeatIntervalSeconds => _disposed ? 0 : _client.HeartbeatIntervalSeconds;
        public Uri? BaseUri => _disposed ? null : _baseUri;
        public string? HardwareId
        {
            get
            {
                if (_disposed) return null;
                try { return _client.HardwareId; } catch { return null; }
            }
        }
        public IReadOnlyList<LicenseEntitlementInfo> Entitlements
        {
            get
            {
                if (_disposed) return Array.Empty<LicenseEntitlementInfo>();
                try
                {
                    return _client.Addons.Select(a => new LicenseEntitlementInfo
                    {
                        Code = a.Code ?? string.Empty,
                        Name = a.Name ?? string.Empty,
                        IsLifetime = a.IsLifetime,
                        ExpiresAtUtc = a.ExpiresAt,
                        DaysRemaining = a.DaysRemaining
                    }).ToList();
                }
                catch
                {
                    return Array.Empty<LicenseEntitlementInfo>();
                }
            }
        }

        public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
        public event EventHandler? AddonsChanged;

        public PwfAuthSdkSession(string appSecret)
        {
            if (!PwfAppSecretResolver.IsValidAppSecret(appSecret))
                throw new ArgumentException("A valid 64-character PWF Auth App Secret is required.", nameof(appSecret));

            _httpClient = new HttpClient();
            var options = new PwfClientOptions
            {
                AppSecret = appSecret,
                RaiseEventsOnCapturedContext = false
            };
            options.Validate();
            _baseUri = Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var parsedBase)
                ? parsedBase
                : new Uri("https://pwfauth.com", UriKind.Absolute);

            _client = new PwfClient(options, _httpClient);
            _client.SessionEnded += OnClientSessionEnded;
            _client.AddonsChanged += OnClientAddonsChanged;
        }

        private void OnClientAddonsChanged(object? sender, EventArgs e)
        {
            try { AddonsChanged?.Invoke(this, e); } catch { }
        }

        public async Task<PwfSdkCallOutcome> CheckKeyAsync(string licenseKey, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                PwfResponse resp = await _client.CheckKeyAsync(licenseKey, ct).ConfigureAwait(false);
                return new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = ParseResponse(resp, _client)
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return MapExceptionOutcome(ex);
            }
        }

        public async Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                PwfResponse resp = await _client.LoginAsync(licenseKey, ct).ConfigureAwait(false);
                return new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = ParseResponse(resp, _client)
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return MapExceptionOutcome(ex);
            }
        }

        public async Task<PwfSdkCallOutcome> ResetHardwareIdAsync(
            string licenseKey,
            string reason = "Reset from app",
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string safeReason = string.IsNullOrWhiteSpace(reason) ? "Reset from app" : reason.Trim();
            if (safeReason.Length > 255) safeReason = safeReason[..255];

            try
            {
                PwfResponse resp = await _client.ResetHardwareIdAsync(licenseKey, safeReason, ct).ConfigureAwait(false);
                return new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = ParseResponse(resp, _client)
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return MapExceptionOutcome(ex);
            }
        }

        public void StartHeartbeat()
        {
            if (!_disposed)
                _client.StartHeartbeat();
        }

        public void StopHeartbeat()
        {
            if (!_disposed)
            {
                try { _client.StopHeartbeat(); } catch { }
            }
        }

        public async Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default)
        {
            if (_disposed)
            {
                return new PwfLogoutOutcome
                {
                    Success = false,
                    ErrorCode = "DISPOSED",
                    Message = "Licensing SDK session has been disposed."
                };
            }

            try
            {
                await _client.LogoutAsync(ct).ConfigureAwait(false);
                return new PwfLogoutOutcome
                {
                    Success = true,
                    Message = "Remote PWF Auth session terminated."
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new PwfLogoutOutcome
                {
                    Success = false,
                    IsNetworkOrServerError = true,
                    ErrorCode = "LOGOUT_TIMEOUT_OR_CANCELLED",
                    Message = "Remote session logout timed out or was cancelled."
                };
            }
            catch (Exception ex)
            {
                PwfSdkCallOutcome mapped = MapExceptionOutcome(ex);
                return new PwfLogoutOutcome
                {
                    Success = false,
                    IsNetworkOrServerError =
                        mapped.ExceptionKind is PwfSdkExceptionKind.Network or PwfSdkExceptionKind.Timeout ||
                        mapped.HttpStatusCode >= 500 ||
                        mapped.HttpStatusCode == 429,
                    ErrorCode = mapped.Reply?.ErrorCode ?? mapped.ExceptionKind.ToString().ToUpperInvariant(),
                    Message = string.IsNullOrWhiteSpace(mapped.ExceptionMessage) ? ex.Message : mapped.ExceptionMessage,
                    HttpStatusCode = mapped.HttpStatusCode
                };
            }
        }

        public async Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                string safeChannel = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
                PwfResponse resp = await _client.CheckUpdateAsync(currentVersion, safeChannel, ct).ConfigureAwait(false);
                return ParseUpdateResponse(resp, safeChannel, _baseUri);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                PwfSdkCallOutcome mapped = MapExceptionOutcome(ex);
                string code = mapped.Reply?.ErrorCode ?? string.Empty;
                if (string.IsNullOrWhiteSpace(code) && mapped.HttpStatusCode == 429)
                    code = PwfErrorCodes.RateLimited;
                return new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = mapped.IsResponseReturned,
                    Success = false,
                    UpdateAvailable = false,
                    ErrorCode = code,
                    Message = !string.IsNullOrWhiteSpace(mapped.Reply?.Message) ? mapped.Reply!.Message : mapped.ExceptionMessage,
                    ExceptionKind = mapped.ExceptionKind,
                    HttpStatusCode = mapped.HttpStatusCode
                };
            }
        }

        internal static PwfUpdateCheckOutcome ParseUpdateResponse(PwfResponse resp, string requestedChannel, Uri? baseUri = null)
            => PwfUpdateResponseParser.ParseUpdateResponse(resp, requestedChannel, baseUri);

        internal static string? ResolveDownloadUrl(string? rawDownloadUrl, Uri? baseUri)
            => PwfUpdateResponseParser.ResolveDownloadUrl(rawDownloadUrl, baseUri);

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

        public async Task<PwfEcosystemFetchOutcome> FetchEcosystemSnapshotAsync(bool includeAuthenticatedData, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var cfg = new PwfAppConfigurationSnapshot
            {
                LastSyncUtc = DateTimeOffset.UtcNow,
                IsStaleCache = false,
                ConnectionStatus = "Connected"
            };
            List<LicenseEntitlementInfo>? refreshedAddons = null;

            try
            {
                PwfResponse info = await _client.GetAppInfoAsync(ct).ConfigureAwait(false);
                if (!info.Success)
                {
                    return new PwfEcosystemFetchOutcome
                    {
                        Success = false,
                        ErrorCode = info.ErrorCode ?? string.Empty,
                        ErrorMessage = !string.IsNullOrWhiteSpace(info.Message) ? info.Message : "Failed to fetch PWF Auth application settings."
                    };
                }

                ApplyAppInfoResponse(info, cfg);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var mapped = MapExceptionOutcome(ex);
                string code = mapped.Reply?.ErrorCode ?? string.Empty;
                return new PwfEcosystemFetchOutcome
                {
                    Success = false,
                    IsNetworkOrServerError = mapped.ExceptionKind is PwfSdkExceptionKind.Network or PwfSdkExceptionKind.Timeout,
                    EndsSession = !string.IsNullOrWhiteSpace(code) && PwfErrorCodes.EndsSession(code),
                    ErrorCode = code,
                    ErrorMessage = !string.IsNullOrWhiteSpace(mapped.Reply?.Message) ? mapped.Reply!.Message : mapped.ExceptionMessage
                };
            }

            // Slides (non-fatal if absent)
            try
            {
                PwfResponse slidesResp = await _client.GetSlidesAsync(ct).ConfigureAwait(false);
                if (slidesResp.Success)
                {
                    ApplySlidesResponse(slidesResp, cfg);
                }
            }
            catch { }

            if (includeAuthenticatedData && _client.IsSignedIn)
            {
                // Remote texts (with per-key overrides)
                try
                {
                    PwfResponse textsResp = await _client.GetTextsAsync(ct).ConfigureAwait(false);
                    if (!textsResp.Success && !string.IsNullOrWhiteSpace(textsResp.ErrorCode) && PwfErrorCodes.EndsSession(textsResp.ErrorCode))
                    {
                        return new PwfEcosystemFetchOutcome
                        {
                            Success = false,
                            EndsSession = true,
                            ErrorCode = textsResp.ErrorCode,
                            ErrorMessage = textsResp.Message ?? "License session ended."
                        };
                    }
                    if (textsResp.Success)
                    {
                        ApplyTextsResponse(textsResp, cfg);
                    }
                }
                catch (PwfRefusedException refEx) when (!string.IsNullOrWhiteSpace(refEx.ErrorCode) && PwfErrorCodes.EndsSession(refEx.ErrorCode))
                {
                    return new PwfEcosystemFetchOutcome
                    {
                        Success = false,
                        EndsSession = true,
                        ErrorCode = refEx.ErrorCode,
                        ErrorMessage = refEx.Response?.Message ?? refEx.Message
                    };
                }
                catch { }

                // Refresh live entitlements
                try
                {
                    var addons = await _client.GetAddonsAsync(ct).ConfigureAwait(false);
                    refreshedAddons = addons.Select(a => new LicenseEntitlementInfo
                    {
                        Code = a.Code ?? string.Empty,
                        Name = a.Name ?? string.Empty,
                        IsLifetime = a.IsLifetime,
                        ExpiresAtUtc = a.ExpiresAt,
                        DaysRemaining = a.DaysRemaining
                    }).ToList();
                }
                catch { }

                // Refresh customer variables
                try
                {
                    var vars = await _client.GetVariablesAsync(ct).ConfigureAwait(false);
                    foreach (var kv in vars)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                            cfg.CustomerSettings.CustomerVariables[kv.Key] = kv.Value ?? string.Empty;
                    }
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(cfg.WelcomeMessage) &&
                (cfg.RemoteTexts.TryGetValue("welcome", out var w) || cfg.RemoteTexts.TryGetValue("welcome_message", out w)))
            {
                cfg.WelcomeMessage = w;
            }

            return new PwfEcosystemFetchOutcome
            {
                Success = true,
                Configuration = cfg,
                Addons = refreshedAddons
            };
        }

        public async Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default)
        {
            if (_disposed || linkId <= 0) return false;
            try
            {
                PwfResponse resp = await _client.TrackSocialClickAsync(linkId, ct).ConfigureAwait(false);
                return resp.Success;
            }
            catch
            {
                return false;
            }
        }

        public async Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string trimmed = resourceName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return new PwfProtectedResourceInfo
                {
                    Name = string.Empty,
                    Available = false,
                    StatusNote = "Resource name is required."
                };
            }

            if (!_client.IsSignedIn)
            {
                return new PwfProtectedResourceInfo
                {
                    Name = trimmed,
                    Available = false,
                    StatusNote = "Active signed-in PWF Auth session required to retrieve protected files."
                };
            }

            try
            {
                byte[] bytes = await _client.GetResourceAsync(trimmed, ct).ConfigureAwait(false);
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                return new PwfProtectedResourceInfo
                {
                    Name = trimmed,
                    Available = true,
                    VerifiedSha256 = true,
                    Sha256 = sha,
                    SizeBytes = bytes.LongLength,
                    StatusNote = $"Retrieved and verified SHA-256 ({bytes.LongLength} bytes)."
                };
            }
            catch (PwfSecurityException secEx)
            {
                return new PwfProtectedResourceInfo
                {
                    Name = trimmed,
                    Available = false,
                    VerifiedSha256 = false,
                    StatusNote = $"Protected resource checksum verification failed: {secEx.Message}"
                };
            }
            catch (PwfRefusedException refEx)
            {
                return new PwfProtectedResourceInfo
                {
                    Name = trimmed,
                    Available = false,
                    StatusNote = !string.IsNullOrWhiteSpace(refEx.Response?.Message) ? refEx.Response!.Message : refEx.Message
                };
            }
            catch (Exception ex)
            {
                return new PwfProtectedResourceInfo
                {
                    Name = trimmed,
                    Available = false,
                    StatusNote = ex.Message
                };
            }
        }

        internal static void ApplyAppInfoResponse(PwfResponse info, PwfAppConfigurationSnapshot cfg)
        {
            JsonElement target = info.Root;
            if (info.TryGetProperty("app", out var appEl) && appEl.ValueKind == JsonValueKind.Object)
            {
                target = appEl;
            }

            cfg.AppName = ReadString(target, "display_name") ?? ReadString(target, "name") ?? ReadString(target, "app_name")
                ?? ReadString(info.Root, "display_name") ?? ReadString(info.Root, "name");
            cfg.CurrentAppVersion = ReadString(target, "current_version") ?? ReadString(target, "version")
                ?? ReadString(info.Root, "current_version") ?? ReadString(info.Root, "version");

            string? dl = ReadString(target, "download_url") ?? ReadString(info.Root, "download_url");
            if (IsHttpsUrl(dl)) cfg.DownloadUrl = dl;

            string? logo = ReadString(target, "logo_url") ?? ReadString(target, "icon_url") ?? ReadString(info.Root, "logo_url");
            if (IsHttpsUrl(logo)) cfg.LogoUrl = logo;

            cfg.WelcomeMessage = ReadString(target, "login_message") ?? ReadString(target, "welcome_message")
                ?? ReadString(info.Root, "login_message") ?? ReadString(info.Root, "welcome_message");

            bool? maint = ReadBool(target, "maintenance") ?? ReadBool(target, "maintenance_mode") ?? ReadBool(target, "is_maintenance")
                ?? ReadBool(info.Root, "maintenance") ?? ReadBool(info.Root, "maintenance_mode");
            cfg.MaintenanceMode = maint ?? false;
            cfg.MaintenanceMessage = ReadString(target, "maintenance_message") ?? ReadString(info.Root, "maintenance_message");

            cfg.CustomerSettings.SelfResetEnabled = ReadBool(target, "self_reset_enabled")
                ?? ReadBool(target, "allow_hwid_reset")
                ?? ReadBool(info.Root, "self_reset_enabled")
                ?? ReadBool(info.Root, "allow_hwid_reset");
            cfg.CustomerSettings.ResetCooldownHours = ReadNullableInt(target, "reset_cooldown_hours")
                ?? ReadNullableInt(info.Root, "reset_cooldown_hours");
            string? portal = ReadString(target, "customer_portal_url") ?? ReadString(target, "portal_url") ?? ReadString(info.Root, "customer_portal_url");
            if (IsHttpsUrl(portal)) cfg.CustomerSettings.CustomerPortalUrl = portal;

            JsonElement linksEl = default;
            bool hasLinks = (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("social_links", out linksEl)) ||
                            info.TryGetProperty("social_links", out linksEl);
            if (hasLinks && linksEl.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var item in linksEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? url = ReadString(item, "url") ?? ReadString(item, "href");
                    if (!IsHttpsUrl(url)) continue;

                    string platform = ReadString(item, "platform") ?? ReadString(item, "name") ?? "Link";
                    string label = ReadString(item, "label") ?? ReadString(item, "button_label") ?? ReadString(item, "name") ?? platform;
                    bool enabled = ReadBool(item, "enabled") ?? ReadBool(item, "is_enabled") ?? ReadBool(item, "active") ?? true;
                    int order = ReadNullableInt(item, "display_order") ?? ReadNullableInt(item, "sort_order") ?? ReadNullableInt(item, "order") ?? idx;
                    int? linkId = ReadNullableInt(item, "id") ?? ReadNullableInt(item, "link_id");

                    cfg.SocialLinks.Add(new PwfSocialLinkInfo
                    {
                        LinkId = linkId,
                        Platform = platform,
                        Label = label,
                        Url = url!,
                        Enabled = enabled,
                        DisplayOrder = order
                    });
                    idx++;
                }
                cfg.SocialLinks = cfg.SocialLinks.OrderBy(s => s.DisplayOrder).ToList();
            }
        }

        internal static void ApplySlidesResponse(PwfResponse slidesResp, PwfAppConfigurationSnapshot cfg)
        {
            if (!slidesResp.TryGetProperty("slides", out var slidesEl) || slidesEl.ValueKind != JsonValueKind.Array)
                return;

            int idx = 0;
            foreach (var item in slidesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                bool enabled = ReadBool(item, "enabled") ?? ReadBool(item, "is_active") ?? ReadBool(item, "active") ?? true;
                string title = ReadString(item, "title") ?? ReadString(item, "heading") ?? ReadString(item, "name") ?? string.Empty;
                string subtitle = ReadString(item, "subtitle") ?? ReadString(item, "body") ?? ReadString(item, "message") ?? ReadString(item, "description") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(subtitle))
                    continue;

                string? img = ReadString(item, "image_url") ?? ReadString(item, "image");
                string? link = ReadString(item, "link_url") ?? ReadString(item, "cta_url") ?? ReadString(item, "url");
                string? cta = ReadString(item, "cta_label") ?? ReadString(item, "button_text") ?? ReadString(item, "button_label");
                int order = ReadNullableInt(item, "display_order") ?? ReadNullableInt(item, "sort_order") ?? ReadNullableInt(item, "order") ?? idx;
                string id = ReadString(item, "id") ?? $"slide-{idx}";

                cfg.Slides.Add(new PwfSlideInfo
                {
                    Id = id,
                    Title = title,
                    Subtitle = subtitle,
                    ImageUrl = IsHttpsUrl(img) ? img : null,
                    LinkUrl = IsHttpsUrl(link) ? link : null,
                    CtaLabel = cta,
                    Enabled = enabled,
                    DisplayOrder = order
                });
                idx++;
            }
            cfg.Slides = cfg.Slides.OrderBy(s => s.DisplayOrder).ToList();
        }

        internal static void ApplyTextsResponse(PwfResponse textsResp, PwfAppConfigurationSnapshot cfg)
        {
            IReadOnlyDictionary<string, string> map = textsResp.GetStringMap("texts");
            foreach (var kv in map)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    cfg.RemoteTexts[kv.Key] = kv.Value ?? string.Empty;
            }
            if (textsResp.Root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in textsResp.Root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        !string.Equals(prop.Name, "message", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(prop.Name, "error_code", StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.RemoteTexts[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }
        }

        private static bool IsHttpsUrl(string? url)
            => !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

        public async Task<(string? DiscordUrl, string? InstagramUrl)> TryGetSocialLinksAsync(CancellationToken ct = default)
        {
            var outcome = await FetchEcosystemSnapshotAsync(includeAuthenticatedData: false, ct).ConfigureAwait(false);
            if (!outcome.Success || outcome.Configuration == null)
                return (null, null);

            string? discord = outcome.Configuration.SocialLinks
                .FirstOrDefault(s => s.Enabled && s.Platform.Contains("discord", StringComparison.OrdinalIgnoreCase))?.Url;
            string? instagram = outcome.Configuration.SocialLinks
                .FirstOrDefault(s => s.Enabled && s.Platform.Contains("instagram", StringComparison.OrdinalIgnoreCase))?.Url;
            return (discord, instagram);
        }

        private void OnClientSessionEnded(object? sender, SessionEndedEventArgs e)
        {
            SessionEnded?.Invoke(this, new PwfSessionEndedInfo
            {
                ErrorCode = e.ErrorCode ?? string.Empty,
                Message = e.Message ?? string.Empty,
                IsNetworkFailure = e.IsNetworkFailure,
                EndsSession = PwfErrorCodes.EndsSession(e.ErrorCode ?? string.Empty)
            });
        }

        private static PwfParsedReply ParseResponse(PwfResponse resp, PwfClient client)
        {
            var reply = new PwfParsedReply
            {
                Success = resp.Success,
                ErrorCode = resp.ErrorCode ?? string.Empty,
                Message = resp.Message ?? string.Empty,
                SupportId = client.SupportId,
                SessionId = client.SessionId,
                HeartbeatIntervalSeconds = client.HeartbeatIntervalSeconds
            };

            JsonElement root = resp.Root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                reply.ExpiresAtUtc = ReadDateTimeOffset(root, "expires_at");
                reply.DaysRemaining = ReadNullableInt(root, "days_remaining");
                reply.DevicesUsed = ReadNullableInt(root, "devices_used");
                reply.MaxDevices = ReadNullableInt(root, "max_devices");
                reply.NextResetAtUtc = ReadDateTimeOffset(root, "next_reset_at");
                reply.PlanName = ReadString(root, "plan_name") ?? ReadString(root, "plan") ?? ReadString(root, "subscription");

                try
                {
                    foreach (var addon in client.Addons)
                    {
                        reply.Entitlements.Add(new LicenseEntitlementInfo
                        {
                            Code = addon.Code ?? string.Empty,
                            Name = addon.Name ?? string.Empty,
                            IsLifetime = addon.IsLifetime,
                            ExpiresAtUtc = addon.ExpiresAt,
                            DaysRemaining = addon.DaysRemaining
                        });
                    }
                }
                catch { }

                // Also inspect nested "user" object emitted on key/account replies
                if (resp.TryGetProperty("user", out var userEl) && userEl.ValueKind == JsonValueKind.Object)
                {
                    reply.ExpiresAtUtc ??= ReadDateTimeOffset(userEl, "expires_at");
                    reply.DaysRemaining ??= ReadNullableInt(userEl, "days_remaining");
                    reply.MaxDevices ??= ReadNullableInt(userEl, "max_devices");
                    reply.NextResetAtUtc ??= ReadDateTimeOffset(userEl, "next_reset_at");
                    reply.DevicesUsed ??= ReadNullableInt(userEl, "devices_used");
                    reply.PlanName ??= ReadString(userEl, "plan_name") ?? ReadString(userEl, "plan") ?? ReadString(userEl, "key_type");
                    if (string.IsNullOrWhiteSpace(reply.SupportId) &&
                        userEl.TryGetProperty("support_id", out var sid) &&
                        sid.ValueKind == JsonValueKind.String)
                    {
                        reply.SupportId = sid.GetString();
                    }
                }
            }

            return reply;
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

        private static DateTimeOffset? ReadDateTimeOffset(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            {
                string? raw = el.GetString();
                if (!string.IsNullOrWhiteSpace(raw) &&
                    DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                {
                    return parsed;
                }
            }
            return null;
        }

        private static int? ReadNullableInt(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                return v;
            return null;
        }

        private static PwfSdkCallOutcome MapExceptionOutcome(Exception ex) => ex switch
        {
            PwfSecurityException sec => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Security,
                ExceptionMessage = sec.Message
            },
            PwfCryptoException cry => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Crypto,
                ExceptionMessage = cry.Message
            },
            PwfHardwareIdException hwid => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.HardwareId,
                ExceptionMessage = hwid.Message
            },
            PwfRefusedException refEx => new PwfSdkCallOutcome
            {
                IsResponseReturned = true,
                ExceptionKind = PwfSdkExceptionKind.Refused,
                ExceptionMessage = refEx.Message,
                Reply = refEx.Response != null ? new PwfParsedReply
                {
                    Success = false,
                    ErrorCode = refEx.ErrorCode ?? string.Empty,
                    Message = refEx.Response.Message ?? refEx.Message
                } : null
            },
            PwfHttpException http => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Network,
                HttpStatusCode = http.StatusCode,
                ExceptionMessage = http.Message
            },
            TaskCanceledException tce => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Timeout,
                ExceptionMessage = "Connection to license server timed out: " + tce.Message
            },
            HttpRequestException hre => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Network,
                ExceptionMessage = hre.Message
            },
            _ => new PwfSdkCallOutcome
            {
                ExceptionKind = PwfSdkExceptionKind.Unexpected,
                ExceptionMessage = ex.Message
            }
        };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _client.SessionEnded -= OnClientSessionEnded; } catch { }
            try { _client.AddonsChanged -= OnClientAddonsChanged; } catch { }
            try { _client.StopHeartbeat(); } catch { }
            try { _client.Dispose(); } catch { }
            try { _httpClient.Dispose(); } catch { }
        }
    }
}
