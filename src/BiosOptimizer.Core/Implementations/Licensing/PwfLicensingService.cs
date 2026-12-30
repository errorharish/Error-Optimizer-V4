#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using PWFAuth;

namespace BiosOptimizer.Core.Implementations.Licensing
{
    /// <summary>
    /// Centralized PWF Auth licensing service managing license-key-only activation,
    /// HWID binding validation, DPAPI storage, heartbeat lifecycle, entitlement checks,
    /// and fail-closed state mapping. HWID resets are strictly administrator-only via PWF Auth.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class PwfLicensingService : ILicensingService
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly object _logoutSyncLock = new();
        private readonly ILicenseKeyStore _store;
        private readonly Func<string, IPwfAuthSdkSession> _sessionFactory;
        private readonly string? _explicitAppSecret;
        private readonly string? _ecosystemCachePath;

        private IPwfAuthSdkSession? _session;
        private LicenseStateSnapshot _state = new();
        private Task<LicenseOperationResult>? _inflightLogout;
        private long _sessionEpoch;
        private string? _activeKeyInMemory;
        private bool _pendingRemoteLogout;
        private bool _disposed;

        public LicenseStateSnapshot CurrentState
        {
            get { lock (_stateLock) return CloneSnapshot(_state); }
        }

        public event EventHandler<LicenseStateSnapshot>? StateChanged;

        public PwfLicensingService()
            : this(new DpapiLicenseStore(), secret => new PwfAuthSdkSession(secret), explicitAppSecret: null)
        {
        }

        public PwfLicensingService(
            ILicenseKeyStore store,
            Func<string, IPwfAuthSdkSession> sessionFactory,
            string? explicitAppSecret = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
            _explicitAppSecret = explicitAppSecret;
            _ecosystemCachePath = store is DpapiLicenseStore dp && !string.IsNullOrWhiteSpace(dp.StorageFilePath)
                ? Path.Combine(Path.GetDirectoryName(dp.StorageFilePath)!, "pwf_ecosystem_cache.json")
                : null;

            var cachedEco = LoadCachedEcosystem();
            if (cachedEco != null)
            {
                _state.Ecosystem = cachedEco;
            }

            if (_store.TryLoad(out var saved) && saved != null)
            {
                if (saved.PendingRemoteLogout)
                {
                    _pendingRemoteLogout = true;
                    _state.HasSavedKey = false;
                    _state.MaskedLicenseKey = string.Empty;
                }
                else
                {
                    _state.HasSavedKey = true;
                    _state.Status = LicenseActivationStatus.Validating;
                    _state.MaskedLicenseKey = DpapiLicenseStore.MaskKey(saved.LicenseKey);
                }
            }
            EnrichDeviceAndBrandContext(_state);
        }

        public async Task<LicenseOperationResult> InitializeAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_store.TryLoad(out var saved) && saved != null && saved.PendingRemoteLogout)
            {
                lock (_stateLock) { _pendingRemoteLogout = true; }
                await RefreshEcosystemAsync(ct).ConfigureAwait(false);
                var currentNow = CurrentState;
                return new LicenseOperationResult
                {
                    Success = false,
                    Status = currentNow.Status,
                    Message = string.IsNullOrWhiteSpace(currentNow.FailureReason)
                        ? "Local license deactivated."
                        : currentNow.FailureReason,
                    Snapshot = currentNow
                };
            }

            if (saved == null || string.IsNullOrWhiteSpace(saved.LicenseKey))
            {
                await RefreshEcosystemAsync(ct).ConfigureAwait(false);
                var ecoNow = CurrentState.Ecosystem;
                var unactivated = new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false,
                    HasSavedKey = false,
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    Ecosystem = ecoNow
                };
                PublishState(unactivated);
                return new LicenseOperationResult
                {
                    Success = false,
                    Status = LicenseActivationStatus.Unactivated,
                    Message = ecoNow.MaintenanceMode && !string.IsNullOrWhiteSpace(ecoNow.MaintenanceMessage)
                        ? ecoNow.MaintenanceMessage
                        : "No saved license key found.",
                    Snapshot = CurrentState
                };
            }

            return await ActivateAsync(saved.LicenseKey, rememberKey: true, ct).ConfigureAwait(false);
        }

        public async Task<LicenseOperationResult> ActivateAsync(string licenseKey, bool rememberKey = true, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (string.IsNullOrWhiteSpace(licenseKey))
            {
                return BuildAndPublishFailure(
                    LicenseActivationStatus.InvalidKey,
                    "License key is required.",
                    new LicenseErrorInfo
                    {
                        Code = "KEY_REQUIRED",
                        PwfErrorCode = PwfErrorCodes.KeyRequired,
                        Message = "Please enter a valid license key."
                    },
                    keepSavedKeyIfPresent: true);
            }

            string trimmedKey = licenseKey.Trim();
            long activationEpoch;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_stateLock)
                {
                    activationEpoch = ++_sessionEpoch;
                    _pendingRemoteLogout = false;
                }

                if (!TryEnsureSession(out var session, out var cfgError))
                {
                    return BuildAndPublishFailure(
                        LicenseActivationStatus.ConfigurationMissing,
                        cfgError!.Message,
                        cfgError,
                        keepSavedKeyIfPresent: true,
                        overrideMaskedKey: DpapiLicenseStore.MaskKey(trimmedKey));
                }

                PublishState(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Validating,
                    IsLicensed = false,
                    HasSavedKey = _store.HasSavedKey(),
                    MaskedLicenseKey = DpapiLicenseStore.MaskKey(trimmedKey),
                    LastCheckedUtc = DateTimeOffset.UtcNow
                });

                // Stop any prior heartbeat before re-authenticating
                session!.StopHeartbeat();

                return await LoginWithSessionAsync(session, trimmedKey, rememberKey, activationEpoch, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private long CurrentSessionEpoch()
        {
            lock (_stateLock) return _sessionEpoch;
        }

        private async Task<LicenseOperationResult> LoginWithSessionAsync(
            IPwfAuthSdkSession session,
            string trimmedKey,
            bool rememberKey,
            long activationEpoch,
            CancellationToken ct)
        {
            PwfSdkCallOutcome outcome = await session.LoginAsync(trimmedKey, ct).ConfigureAwait(false);

            if (CurrentSessionEpoch() != activationEpoch)
            {
                try { session.StopHeartbeat(); } catch { }
                return new LicenseOperationResult
                {
                    Success = false,
                    Status = CurrentState.Status,
                    Message = "License activation was superseded by device deactivation.",
                    Snapshot = CurrentState
                };
            }

            if (outcome.IsResponseReturned && outcome.Reply is { Success: true } reply)
            {
                if (rememberKey)
                {
                    _store.Save(trimmedKey);
                }
                else
                {
                    _store.Clear();
                }

                lock (_stateLock)
                {
                    _activeKeyInMemory = trimmedKey;
                    _pendingRemoteLogout = false;
                }

                session.StartHeartbeat();

                var activeSnap = new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Active,
                    IsLicensed = true,
                    HasSavedKey = _store.HasSavedKey(),
                    MaskedLicenseKey = DpapiLicenseStore.MaskKey(trimmedKey),
                    SupportId = reply.SupportId ?? session.SupportId,
                    SessionId = reply.SessionId ?? session.SessionId,
                    HeartbeatActive = true,
                    HeartbeatIntervalSeconds = reply.HeartbeatIntervalSeconds > 0
                        ? reply.HeartbeatIntervalSeconds
                        : session.HeartbeatIntervalSeconds,
                    ExpiresAtUtc = reply.ExpiresAtUtc,
                    DaysRemaining = reply.DaysRemaining,
                    DevicesUsed = reply.DevicesUsed,
                    MaxDevices = reply.MaxDevices,
                    NextResetAtUtc = reply.NextResetAtUtc,
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    LastHeartbeatUtc = DateTimeOffset.UtcNow,
                    PlanName = reply.PlanName,
                    Entitlements = reply.Entitlements.Count > 0
                        ? reply.Entitlements.ToList()
                        : session.Entitlements.ToList()
                };
                PwfAppConfigurationSnapshot nextEco;
                lock (_stateLock) { nextEco = CloneEcosystem(_state.Ecosystem); }
                try
                {
                    var ecoOutcome = await session.FetchEcosystemSnapshotAsync(includeAuthenticatedData: true, ct).ConfigureAwait(false);
                    if (ecoOutcome.Success && ecoOutcome.Configuration != null)
                    {
                        nextEco = ecoOutcome.Configuration;
                        if (ecoOutcome.Addons != null)
                        {
                            activeSnap.Entitlements = ecoOutcome.Addons;
                        }
                        SaveCachedEcosystem(nextEco);
                    }
                    else
                    {
                        nextEco.IsStaleCache = nextEco.LastSyncUtc.HasValue;
                        nextEco.ConnectionStatus = nextEco.LastSyncUtc.HasValue ? "Cached (Offline)" : "Offline";
                        nextEco.SyncError = ecoOutcome.ErrorMessage;
                    }
                }
                catch { }

                if (CurrentSessionEpoch() != activationEpoch)
                {
                    try { session.StopHeartbeat(); } catch { }
                    return new LicenseOperationResult
                    {
                        Success = false,
                        Status = CurrentState.Status,
                        Message = "License activation was superseded by device deactivation.",
                        Snapshot = CurrentState
                    };
                }

                activeSnap.Ecosystem = nextEco;
                PublishState(activeSnap);

                string welcomeMsg = !string.IsNullOrWhiteSpace(reply.Message)
                    ? reply.Message
                    : (!string.IsNullOrWhiteSpace(nextEco.WelcomeMessage) ? nextEco.WelcomeMessage : "License activated successfully.");

                return new LicenseOperationResult
                {
                    Success = true,
                    Status = LicenseActivationStatus.Active,
                    Message = welcomeMsg,
                    Snapshot = CurrentState
                };
            }

            // Activation refused or transport failed: never start heartbeat, never unlock
            var (status, err) = MapOutcomeFailure(outcome);
            lock (_stateLock)
            {
                _activeKeyInMemory = status == LicenseActivationStatus.ClientUpdateRequired ? trimmedKey : null;
            }
            return BuildAndPublishFailure(
                status,
                err.Message,
                err,
                keepSavedKeyIfPresent: true,
                overrideMaskedKey: DpapiLicenseStore.MaskKey(trimmedKey),
                devicesUsed: outcome.Reply?.DevicesUsed,
                maxDevices: outcome.Reply?.MaxDevices,
                nextResetAt: outcome.Reply?.NextResetAtUtc);
        }

        public async Task<LicenseOperationResult> ResetDeviceAsync(
            string licenseKey,
            string? reason = null,
            bool confirmed = true,
            CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!confirmed)
            {
                var err = new LicenseErrorInfo
                {
                    Code = "CONFIRMATION_REQUIRED",
                    Message = "Explicit confirmation is required before resetting hardware binding."
                };
                return BuildAndPublishFailure(
                    LicenseActivationStatus.Unactivated,
                    err.Message,
                    err,
                    keepSavedKeyIfPresent: true);
            }

            string trimmedKey = (licenseKey ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmedKey))
            {
                bool canUseSavedForActive = false;
                lock (_stateLock)
                {
                    canUseSavedForActive = _state.IsLicensed && _state.Status == LicenseActivationStatus.Active && !_pendingRemoteLogout;
                    if (canUseSavedForActive && !string.IsNullOrWhiteSpace(_activeKeyInMemory))
                    {
                        trimmedKey = _activeKeyInMemory.Trim();
                    }
                }
                if (canUseSavedForActive && string.IsNullOrWhiteSpace(trimmedKey) &&
                    _store.TryLoad(out var savedRec) &&
                    savedRec != null &&
                    !savedRec.PendingRemoteLogout &&
                    !string.IsNullOrWhiteSpace(savedRec.LicenseKey))
                {
                    trimmedKey = savedRec.LicenseKey.Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(trimmedKey))
            {
                var err = new LicenseErrorInfo
                {
                    Code = "KEY_REQUIRED",
                    PwfErrorCode = PwfErrorCodes.KeyRequired,
                    Message = "Enter your complete license key to reset hardware binding."
                };
                return BuildAndPublishFailure(
                    LicenseActivationStatus.InvalidKey,
                    err.Message,
                    err,
                    keepSavedKeyIfPresent: true);
            }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_stateLock)
                {
                    ++_sessionEpoch;
                }

                if (!TryEnsureSession(out var session, out var cfgError))
                {
                    return BuildAndPublishFailure(
                        LicenseActivationStatus.ConfigurationMissing,
                        cfgError!.Message,
                        cfgError,
                        keepSavedKeyIfPresent: true,
                        overrideMaskedKey: DpapiLicenseStore.MaskKey(trimmedKey));
                }

                session!.StopHeartbeat();

                string safeReason = string.IsNullOrWhiteSpace(reason) ? "Reset from app" : reason.Trim();
                PwfSdkCallOutcome outcome = await session.ResetHardwareIdAsync(trimmedKey, safeReason, ct).ConfigureAwait(false);

                if (outcome.IsResponseReturned && outcome.Reply is { Success: true } reply)
                {
                    PwfAppConfigurationSnapshot preservedEco;
                    lock (_stateLock)
                    {
                        _activeKeyInMemory = null;
                        _pendingRemoteLogout = false;
                        preservedEco = CloneEcosystem(_state.Ecosystem);
                    }
                    _store.Clear();

                    PublishState(new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.Unactivated,
                        IsLicensed = false,
                        HasSavedKey = false,
                        MaskedLicenseKey = string.Empty,
                        SupportId = reply.SupportId,
                        SessionId = null,
                        HeartbeatActive = false,
                        HeartbeatIntervalSeconds = 0,
                        NextResetAtUtc = reply.NextResetAtUtc,
                        LastCheckedUtc = DateTimeOffset.UtcNow,
                        Ecosystem = preservedEco
                    });

                    string okMsg = !string.IsNullOrWhiteSpace(reply.Message)
                        ? reply.Message
                        : "Hardware ID binding reset successfully. Activate using your license key on this PC.";

                    return new LicenseOperationResult
                    {
                        Success = true,
                        Status = LicenseActivationStatus.Unactivated,
                        Message = okMsg,
                        Snapshot = CurrentState
                    };
                }

                var (status, err) = MapOutcomeFailure(outcome, isResetOperation: true);
                return BuildAndPublishFailure(
                    status,
                    err.Message,
                    err,
                    keepSavedKeyIfPresent: true,
                    overrideMaskedKey: DpapiLicenseStore.MaskKey(trimmedKey),
                    devicesUsed: outcome.Reply?.DevicesUsed,
                    maxDevices: outcome.Reply?.MaxDevices,
                    nextResetAt: outcome.Reply?.NextResetAtUtc);
            }
            finally
            {
                _gate.Release();
            }
        }

        public bool HasEntitlement(string entitlementCode)
        {
            if (string.IsNullOrWhiteSpace(entitlementCode))
                return false;

            string code = entitlementCode.Trim();
            lock (_stateLock)
            {
                if (!_state.IsLicensed || _state.Status != LicenseActivationStatus.Active)
                    return false;

                DateTimeOffset now = DateTimeOffset.UtcNow;
                return _state.Entitlements.Any(e =>
                    string.Equals(e.Code?.Trim(), code, StringComparison.OrdinalIgnoreCase) &&
                    (e.IsLifetime || !e.ExpiresAtUtc.HasValue || e.ExpiresAtUtc.Value > now));
            }
        }

        public Task<LicenseOperationResult> DeactivateLocalAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            lock (_logoutSyncLock)
            {
                if (_inflightLogout != null && !_inflightLogout.IsCompleted)
                {
                    return _inflightLogout;
                }

                // Immediately lock local authorization & stop heartbeats BEFORE awaiting semaphore or network I/O.
                long deactivationEpoch;
                string? keySnapshot;
                IPwfAuthSdkSession? sessionSnapshot;
                PwfAppConfigurationSnapshot preservedEco;
                lock (_stateLock)
                {
                    deactivationEpoch = ++_sessionEpoch;
                    sessionSnapshot = _session;
                    keySnapshot = _activeKeyInMemory;
                    preservedEco = CloneEcosystem(_state.Ecosystem);
                }

                try { sessionSnapshot?.StopHeartbeat(); } catch { }

                PublishState(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false,
                    HasSavedKey = false,
                    MaskedLicenseKey = string.Empty,
                    SupportId = null,
                    SessionId = null,
                    HeartbeatActive = false,
                    HeartbeatIntervalSeconds = 0,
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    Ecosystem = preservedEco
                });

                _inflightLogout = ExecuteDeactivateCoreAsync(deactivationEpoch, keySnapshot, ct);
                return _inflightLogout;
            }
        }

        private async Task<LicenseOperationResult> ExecuteDeactivateCoreAsync(
            long deactivationEpoch,
            string? keySnapshot,
            CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (CurrentSessionEpoch() != deactivationEpoch)
                {
                    return new LicenseOperationResult
                    {
                        Success = false,
                        Status = CurrentState.Status,
                        Message = "Deactivation superseded by newer session action.",
                        Snapshot = CurrentState
                    };
                }

                string? keyForReconcile = !string.IsNullOrWhiteSpace(keySnapshot)
                    ? keySnapshot
                    : (_store.TryLoad(out var priorRec) && !string.IsNullOrWhiteSpace(priorRec?.LicenseKey)
                        ? priorRec.LicenseKey
                        : null);

                PwfLogoutOutcome logoutOutcome = new()
                {
                    Success = true,
                    Message = "Remote session signed out."
                };

                if (_session != null)
                {
                    _session.StopHeartbeat();
                    logoutOutcome = await _session.LogoutAsync(ct).ConfigureAwait(false);
                }

                PwfAppConfigurationSnapshot ecoNow;
                lock (_stateLock) { ecoNow = CloneEcosystem(_state.Ecosystem); }

                if (!logoutOutcome.Success)
                {
                    lock (_stateLock)
                    {
                        _pendingRemoteLogout = true;
                        _activeKeyInMemory = null;
                    }
                    _store.SavePendingRemoteLogout(keyForReconcile);

                    string failMsg = $"Local access locked, but remote session logout failed: {logoutOutcome.Message}";
                    var err = new LicenseErrorInfo
                    {
                        Code = "REMOTE_LOGOUT_PENDING",
                        PwfErrorCode = logoutOutcome.ErrorCode,
                        Message = failMsg,
                        IsNetworkFailure = logoutOutcome.IsNetworkOrServerError,
                        EndsSession = true,
                        HttpStatusCode = logoutOutcome.HttpStatusCode
                    };

                    PublishState(new LicenseStateSnapshot
                    {
                        Status = LicenseActivationStatus.NetworkError,
                        IsLicensed = false,
                        HasSavedKey = false,
                        MaskedLicenseKey = string.Empty,
                        SupportId = null,
                        SessionId = null,
                        HeartbeatActive = false,
                        HeartbeatIntervalSeconds = 0,
                        LastCheckedUtc = DateTimeOffset.UtcNow,
                        FailureReason = failMsg,
                        LastError = err,
                        Ecosystem = ecoNow
                    });

                    return new LicenseOperationResult
                    {
                        Success = false,
                        Status = LicenseActivationStatus.NetworkError,
                        Message = failMsg,
                        Snapshot = CurrentState,
                        Error = err
                    };
                }

                lock (_stateLock)
                {
                    _pendingRemoteLogout = false;
                    _activeKeyInMemory = null;
                }
                _store.Clear();

                PublishState(new LicenseStateSnapshot
                {
                    Status = LicenseActivationStatus.Unactivated,
                    IsLicensed = false,
                    HasSavedKey = false,
                    MaskedLicenseKey = string.Empty,
                    SupportId = null,
                    SessionId = null,
                    HeartbeatActive = false,
                    HeartbeatIntervalSeconds = 0,
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    Ecosystem = ecoNow
                });

                return new LicenseOperationResult
                {
                    Success = true,
                    Status = LicenseActivationStatus.Unactivated,
                    Message = "Device deactivated and remote session terminated.",
                    Snapshot = CurrentState
                };
            }
            finally
            {
                _gate.Release();
                lock (_logoutSyncLock)
                {
                    _inflightLogout = null;
                }
            }
        }

        private async Task ReconcilePendingRemoteLogoutLockedAsync(CancellationToken ct)
        {
            bool isPending;
            lock (_stateLock) { isPending = _pendingRemoteLogout; }
            if (!isPending && !_store.IsPendingRemoteLogout())
                return;

            if (_session == null && !TryEnsureSession(out _, out _))
                return;

            if (_session!.IsSignedIn)
            {
                var outcome = await _session.LogoutAsync(ct).ConfigureAwait(false);
                if (outcome.Success)
                {
                    CompleteRemoteLogoutReconciliationLocked();
                }
                return;
            }

            if (_store.TryLoad(out var saved) && saved != null && saved.PendingRemoteLogout && !string.IsNullOrWhiteSpace(saved.LicenseKey))
            {
                var loginRes = await _session.LoginAsync(saved.LicenseKey, ct).ConfigureAwait(false);
                if (loginRes.IsResponseReturned && loginRes.Reply is { Success: true })
                {
                    var logoutOutcome = await _session.LogoutAsync(ct).ConfigureAwait(false);
                    if (logoutOutcome.Success)
                    {
                        CompleteRemoteLogoutReconciliationLocked();
                    }
                    return;
                }

                // If server already invalidated/unbound the key (non-network/non-5xx refusal), clear pending logout cleanly.
                if (loginRes.IsResponseReturned &&
                    loginRes.ExceptionKind is not (PwfSdkExceptionKind.Network or PwfSdkExceptionKind.Timeout) &&
                    !(loginRes.HttpStatusCode >= 500 || loginRes.HttpStatusCode == 429))
                {
                    CompleteRemoteLogoutReconciliationLocked();
                }
                return;
            }

            // Nothing pending in SDK or store with a recoverable token -> remote session cannot remain active from local store.
            CompleteRemoteLogoutReconciliationLocked();
        }

        private void CompleteRemoteLogoutReconciliationLocked()
        {
            lock (_stateLock)
            {
                _pendingRemoteLogout = false;
                _activeKeyInMemory = null;
            }
            _store.Clear();

            var next = CurrentState;
            if (!next.IsLicensed)
            {
                next.Status = LicenseActivationStatus.Unactivated;
                next.HasSavedKey = false;
                next.MaskedLicenseKey = string.Empty;
                next.FailureReason = string.Empty;
                next.LastError = null;
                next.LastCheckedUtc = DateTimeOffset.UtcNow;
                PublishState(next);
            }
        }

        private bool TryEnsureSession(out IPwfAuthSdkSession? session, out LicenseErrorInfo? error)
        {
            if (_session != null)
            {
                session = _session;
                error = null;
                return true;
            }

            string? secret = PwfAppSecretResolver.ResolveWithDiagnostic(_explicitAppSecret, out var cfgErr);
            if (string.IsNullOrWhiteSpace(secret))
            {
                session = null;
                error = cfgErr ?? new LicenseErrorInfo
                {
                    Code = "APP_SECRET_NOT_CONFIGURED",
                    Message = "PWF Auth App Secret is not configured for this build."
                };
                return false;
            }

            _session = _sessionFactory(secret);
            _session.SessionEnded += OnSdkSessionEnded;
            _session.AddonsChanged += OnSdkAddonsChanged;
            session = _session;
            error = null;
            return true;
        }

        private void OnSdkAddonsChanged(object? sender, EventArgs e)
        {
            if (_disposed || _session == null) return;
            try
            {
                LicenseStateSnapshot updated;
                lock (_stateLock)
                {
                    if (!_state.IsLicensed || _state.Status != LicenseActivationStatus.Active || _pendingRemoteLogout)
                        return;

                    updated = CloneSnapshot(_state);
                }

                updated.Entitlements = _session.Entitlements.Select(a => new LicenseEntitlementInfo
                {
                    Code = a.Code,
                    Name = a.Name,
                    IsLifetime = a.IsLifetime,
                    ExpiresAtUtc = a.ExpiresAtUtc,
                    DaysRemaining = a.DaysRemaining
                }).ToList();
                PublishState(updated);
            }
            catch { }
        }

        public async Task<LicenseOperationResult> RefreshEcosystemAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ReconcilePendingRemoteLogoutLockedAsync(ct).ConfigureAwait(false);

                if (!TryEnsureSession(out var session, out var cfgError))
                {
                    var cur = CurrentState;
                    cur.Ecosystem.ConnectionStatus = "ConfigurationMissing";
                    cur.Ecosystem.SyncError = cfgError?.Message;
                    cur.Ecosystem.IsStaleCache = cur.Ecosystem.LastSyncUtc.HasValue;
                    PublishState(cur);
                    return new LicenseOperationResult
                    {
                        Success = false,
                        Status = cur.Status,
                        Message = cfgError?.Message ?? "App Secret is not configured.",
                        Snapshot = CurrentState,
                        Error = cfgError
                    };
                }

                bool signedIn = session!.IsSignedIn && CurrentState.IsLicensed;
                PwfEcosystemFetchOutcome ecoOutcome = await session.FetchEcosystemSnapshotAsync(signedIn, ct).ConfigureAwait(false);

                if (!ecoOutcome.Success)
                {
                    if (ecoOutcome.EndsSession && signedIn)
                    {
                        session.StopHeartbeat();
                        var mappedStatus = MapErrorCode(ecoOutcome.ErrorCode, isSessionEvent: true, isNetworkHint: false);
                        return BuildAndPublishFailure(
                            mappedStatus,
                            ecoOutcome.ErrorMessage,
                            new LicenseErrorInfo
                            {
                                Code = mappedStatus.ToString().ToUpperInvariant(),
                                PwfErrorCode = ecoOutcome.ErrorCode,
                                Message = ecoOutcome.ErrorMessage,
                                EndsSession = true
                            },
                            keepSavedKeyIfPresent: true);
                    }

                    var stale = CurrentState;
                    stale.Ecosystem.IsStaleCache = stale.Ecosystem.LastSyncUtc.HasValue;
                    stale.Ecosystem.ConnectionStatus = ecoOutcome.IsNetworkOrServerError
                        ? (stale.Ecosystem.LastSyncUtc.HasValue ? "Cached (Offline)" : "Offline")
                        : "SyncError";
                    stale.Ecosystem.SyncError = ecoOutcome.ErrorMessage;
                    PublishState(stale);

                    return new LicenseOperationResult
                    {
                        Success = false,
                        Status = stale.Status,
                        Message = ecoOutcome.ErrorMessage,
                        Snapshot = CurrentState
                    };
                }

                var updated = CurrentState;
                if (ecoOutcome.Configuration != null)
                {
                    updated.Ecosystem = ecoOutcome.Configuration;
                    SaveCachedEcosystem(ecoOutcome.Configuration);
                }
                if (ecoOutcome.Addons != null)
                {
                    updated.Entitlements = ecoOutcome.Addons;
                }
                PublishState(updated);

                return new LicenseOperationResult
                {
                    Success = true,
                    Status = updated.Status,
                    Message = "PWF Auth configuration synchronized.",
                    Snapshot = CurrentState
                };
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (linkId <= 0) return false;
            if (!TryEnsureSession(out var session, out _)) return false;
            return await session!.TrackSocialClickAsync(linkId, ct).ConfigureAwait(false);
        }

        public async Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!CurrentState.IsLicensed || _session == null || !_session.IsSignedIn)
                {
                    return new PwfProtectedResourceInfo
                    {
                        Name = resourceName?.Trim() ?? string.Empty,
                        Available = false,
                        StatusNote = "Active licensed PWF Auth session is required to access protected resources."
                    };
                }

                var info = await _session.FetchProtectedResourceMetadataAsync(resourceName, ct).ConfigureAwait(false);
                var snap = CurrentState;
                snap.ProtectedResource = info;
                PublishState(snap);
                return info;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<PwfUpdateCheckOutcome> CheckForAppUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                LicenseStateSnapshot snap = CurrentState;
                bool allowForForcedUpdate = snap.Status == LicenseActivationStatus.ClientUpdateRequired;
                if (!allowForForcedUpdate && (!snap.IsLicensed || snap.Status != LicenseActivationStatus.Active || _session == null || !_session.IsSignedIn))
                {
                    return new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = false,
                        Success = false,
                        UpdateAvailable = false,
                        ErrorCode = snap.Status == LicenseActivationStatus.Unactivated ? "LICENSE_AUTH_REQUIRED" : snap.Status.ToString().ToUpperInvariant(),
                        Message = snap.Status == LicenseActivationStatus.SessionTerminated || snap.Status == LicenseActivationStatus.Expired
                            ? "Your license session expired or ended. Re-activate your license to check PWF Auth updates."
                            : "Activate a valid license session before checking PWF Auth updates."
                    };
                }

                if (_session == null && !TryEnsureSession(out _, out var cfgErr))
                {
                    return new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = false,
                        Success = false,
                        UpdateAvailable = false,
                        ErrorCode = cfgErr?.Code ?? "APP_SECRET_NOT_CONFIGURED",
                        Message = cfgErr?.Message ?? "PWF Auth App Secret is not configured."
                    };
                }

                PwfUpdateCheckOutcome outcome = await _session!.CheckUpdateAsync(currentVersion, channel, ct).ConfigureAwait(false);

                if (!outcome.Success && !string.IsNullOrWhiteSpace(outcome.ErrorCode) &&
                    (PwfErrorCodes.EndsSession(outcome.ErrorCode) || string.Equals(outcome.ErrorCode, "CLIENT_TOO_OLD", StringComparison.OrdinalIgnoreCase)))
                {
                    _session.StopHeartbeat();
                    var mappedStatus = MapErrorCode(outcome.ErrorCode, isSessionEvent: true, isNetworkHint: false);
                    BuildAndPublishFailure(
                        mappedStatus,
                        outcome.Message,
                        new LicenseErrorInfo
                        {
                            Code = mappedStatus.ToString().ToUpperInvariant(),
                            PwfErrorCode = outcome.ErrorCode,
                            Message = outcome.Message,
                            EndsSession = true,
                            HttpStatusCode = outcome.HttpStatusCode
                        },
                        keepSavedKeyIfPresent: true);
                }

                return outcome;
            }
            finally
            {
                _gate.Release();
            }
        }

        private void OnSdkSessionEnded(object? sender, PwfSessionEndedInfo e)
        {
            var mappedStatus = MapErrorCode(e.ErrorCode, isSessionEvent: true, e.IsNetworkFailure);
            string resolvedMsg = !string.IsNullOrWhiteSpace(e.Message)
                ? e.Message
                : ResolveRemoteFailureText(mappedStatus, e.ErrorCode, DefaultMessageForStatus(mappedStatus, e.ErrorCode));
            var err = new LicenseErrorInfo
            {
                Code = mappedStatus.ToString().ToUpperInvariant(),
                PwfErrorCode = e.ErrorCode,
                Message = resolvedMsg,
                IsNetworkFailure = e.IsNetworkFailure,
                EndsSession = e.EndsSession || mappedStatus == LicenseActivationStatus.ClientUpdateRequired
            };

            LicenseStateSnapshot next;
            lock (_stateLock)
            {
                if (!_state.IsLicensed && (_state.Status == LicenseActivationStatus.Unactivated || _pendingRemoteLogout))
                    return;

                next = CloneSnapshot(_state);
                next.Status = mappedStatus;
                next.IsLicensed = false;
                next.HeartbeatActive = false;
                next.SessionId = null;
                next.LastCheckedUtc = DateTimeOffset.UtcNow;
                next.FailureReason = err.Message;
                next.LastError = err;
            }

            PublishState(next);
        }

        private LicenseOperationResult BuildAndPublishFailure(
            LicenseActivationStatus status,
            string message,
            LicenseErrorInfo error,
            bool keepSavedKeyIfPresent,
            string? overrideMaskedKey = null,
            int? devicesUsed = null,
            int? maxDevices = null,
            DateTimeOffset? nextResetAt = null)
        {
            LicenseStateSnapshot snap;
            lock (_stateLock)
            {
                snap = new LicenseStateSnapshot
                {
                    Status = status,
                    IsLicensed = false,
                    HasSavedKey = keepSavedKeyIfPresent && _store.HasSavedKey(),
                    MaskedLicenseKey = overrideMaskedKey ?? _state.MaskedLicenseKey,
                    SupportId = _state.SupportId,
                    SessionId = null,
                    HeartbeatActive = false,
                    HeartbeatIntervalSeconds = 0,
                    DevicesUsed = devicesUsed ?? _state.DevicesUsed,
                    MaxDevices = maxDevices ?? _state.MaxDevices,
                    NextResetAtUtc = nextResetAt ?? _state.NextResetAtUtc,
                    LastCheckedUtc = DateTimeOffset.UtcNow,
                    FailureReason = message,
                    LastError = error,
                    Ecosystem = CloneEcosystem(_state.Ecosystem)
                };
            }

            PublishState(snap);

            return new LicenseOperationResult
            {
                Success = false,
                Status = status,
                Message = message,
                Snapshot = CurrentState,
                Error = error
            };
        }

        private void PublishState(LicenseStateSnapshot snapshot)
        {
            EnrichDeviceAndBrandContext(snapshot);
            LicenseStateSnapshot copy;
            lock (_stateLock)
            {
                _state = CloneSnapshot(snapshot);
                copy = CloneSnapshot(_state);
            }

            try
            {
                if (_store is DpapiLicenseStore dp &&
                    copy.Status != LicenseActivationStatus.Validating)
                {
                    string expectedProdLicDir = Path.Combine(HostIsolation.CommonAppData, "ErrorOptimizer", "licensing");
                    string? actualLicDir = Path.GetDirectoryName(dp.StorageFilePath);
                    if (!string.IsNullOrWhiteSpace(actualLicDir) &&
                        string.Equals(actualLicDir, expectedProdLicDir, StringComparison.OrdinalIgnoreCase))
                    {
                        bool isActiveOrForcedUpdate = copy.IsLicensed || copy.Status == LicenseActivationStatus.ClientUpdateRequired;
                        BiosOptimizer.Core.Implementations.Updates.Notifications.UpdateNotificationContextStore.TrySyncLicenseStatus(
                            isActiveOrForcedUpdate,
                            copy.MaskedDeviceId);
                    }
                }
            }
            catch { }

            try
            {
                StateChanged?.Invoke(this, copy);
            }
            catch { }
        }

        private void EnrichDeviceAndBrandContext(LicenseStateSnapshot snap)
        {
            snap.DeviceName ??= Environment.MachineName;
            snap.OsDescription ??= TryGetOsDescription();
            snap.MaskedDeviceId ??= MaskDeviceId(_session?.HardwareId ?? TryGetMachineHardwareId());
            snap.Ecosystem ??= new PwfAppConfigurationSnapshot();

            // Social links come exclusively from dynamic PWF Auth configuration (never hardcoded).
            var enabledLinks = snap.Ecosystem.SocialLinks.Where(s => s.Enabled).OrderBy(s => s.DisplayOrder).ToList();
            snap.DiscordUrl = enabledLinks.FirstOrDefault(s => s.Platform.Contains("discord", StringComparison.OrdinalIgnoreCase))?.Url;
            snap.InstagramUrl = enabledLinks.FirstOrDefault(s => s.Platform.Contains("instagram", StringComparison.OrdinalIgnoreCase))?.Url;
        }

        private PwfAppConfigurationSnapshot? LoadCachedEcosystem()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_ecosystemCachePath) || !File.Exists(_ecosystemCachePath))
                    return null;
                var cached = JsonSerializer.Deserialize<PwfAppConfigurationSnapshot>(File.ReadAllText(_ecosystemCachePath));
                if (cached == null) return null;
                cached.IsStaleCache = true;
                cached.ConnectionStatus = cached.LastSyncUtc.HasValue ? "Cached (Offline)" : "NotSynced";
                return cached;
            }
            catch
            {
                return null;
            }
        }

        private void SaveCachedEcosystem(PwfAppConfigurationSnapshot cfg)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_ecosystemCachePath))
                    return;
                string? dir = Path.GetDirectoryName(_ecosystemCachePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                string tmp = _ecosystemCachePath + $".{Environment.ProcessId}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, _ecosystemCachePath, overwrite: true);
            }
            catch { }
        }

        private static string? TryGetOsDescription()
        {
            try
            {
                return CanonicalSystemIdentity.GetWindowsIdentity().FullDisplayString;
            }
            catch
            {
                return Environment.OSVersion.VersionString;
            }
        }

        private static string? TryGetMachineHardwareId()
        {
            try
            {
                return PWFAuth.HardwareId.Get();
            }
            catch
            {
                return null;
            }
        }

        private static string? MaskDeviceId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;
            string t = id.Trim();
            if (t.Length <= 8)
                return DpapiLicenseStore.MaskKey(t);
            return $"{t[..4]}****{t[^4..]}";
        }

        private string ResolveRemoteFailureText(LicenseActivationStatus status, string pwfCode, string defaultMessage)
        {
            Dictionary<string, string> texts;
            lock (_stateLock) { texts = _state.Ecosystem.RemoteTexts; }
            if (texts.Count == 0) return defaultMessage;

            string[] candidateKeys = status switch
            {
                LicenseActivationStatus.InvalidKey => IsExplicitInvalidKeyCode(pwfCode)
                    ? new[] { "key_redeemed", "key_not_found", "invalid_key", "signin_refused", "auth_refused" }
                    : new[] { "signin_refused", "auth_refused" },
                LicenseActivationStatus.Banned => new[] { "key_banned", "banned", "running_refused", "auth_refused" },
                LicenseActivationStatus.Expired => new[] { "key_expired", "expired", "running_refused", "auth_refused" },
                LicenseActivationStatus.HwidMismatch => new[] { "hwid_mismatch", "device_mismatch", "signin_refused" },
                LicenseActivationStatus.SessionTerminated => new[] { "session_terminated", "running_refused", "session_ended" },
                LicenseActivationStatus.ClockSkew => new[] { "clock_skew", "signin_refused" },
                LicenseActivationStatus.OpenAccessLimit => new[] { "open_access_limit", "signin_refused" },
                LicenseActivationStatus.AccessRestricted => new[] { "access_restricted", "blocked", "signin_refused", "auth_refused" },
                LicenseActivationStatus.ClientUpdateRequired => new[] { "client_too_old", "update_required", "signin_refused", "running_refused" },
                _ => new[] { pwfCode.ToLowerInvariant(), "signin_refused", "auth_refused", "running_refused" }
            };

            foreach (string key in candidateKeys)
            {
                if (!string.IsNullOrWhiteSpace(key) && texts.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
                    return val;
            }
            return defaultMessage;
        }

        private static string DefaultMessageForStatus(LicenseActivationStatus status, string? pwfCode = null)
        {
            if (string.Equals(pwfCode?.Trim(), PwfErrorCodes.KeyRedeemed, StringComparison.OrdinalIgnoreCase))
            {
                return "This license key has already been redeemed to an account and cannot be used for key-only activation.";
            }

            return status switch
            {
                LicenseActivationStatus.ClockSkew => "Your Windows system clock differs significantly from server time. Sync Date & Time in Windows Settings and try again.",
                LicenseActivationStatus.OpenAccessLimit => "Open-access user capacity reached for now. Try again later.",
                LicenseActivationStatus.AccessRestricted => "Access is restricted by server policy (IP, network, VPN, region, or hardware rule).",
                LicenseActivationStatus.ClientUpdateRequired => "A newer version of ERROR OPTIMIZER V4 is required. Check and install the update to continue.",
                LicenseActivationStatus.Maintenance => "PWF Auth licensing service is currently in maintenance mode.",
                LicenseActivationStatus.NetworkError => "Unable to reach PWF Auth licensing service or temporary server error occurred. Please retry.",
                LicenseActivationStatus.SecurityVerificationFailed => "Application licensing security verification failed.",
                _ => "License request rejected."
            };
        }

        private static bool IsExplicitInvalidKeyCode(string? pwfCode)
        {
            if (string.IsNullOrWhiteSpace(pwfCode))
                return true;

            string normalized = pwfCode.Trim().ToUpperInvariant();
            return normalized == PwfErrorCodes.InvalidKey ||
                   normalized == PwfErrorCodes.KeyRequired ||
                   normalized == PwfErrorCodes.MissingFields ||
                   normalized == PwfErrorCodes.KeyAlreadyUsed ||
                   normalized == PwfErrorCodes.KeyInUse ||
                   normalized == PwfErrorCodes.KeyRedeemed;
        }

        private (LicenseActivationStatus Status, LicenseErrorInfo Error) MapOutcomeFailure(PwfSdkCallOutcome outcome, bool isResetOperation = false)
        {
            if (outcome.ExceptionKind != PwfSdkExceptionKind.None && outcome.Reply == null)
            {
                LicenseActivationStatus exStatus = outcome.ExceptionKind switch
                {
                    PwfSdkExceptionKind.Network or PwfSdkExceptionKind.Timeout => LicenseActivationStatus.NetworkError,
                    PwfSdkExceptionKind.Security => LicenseActivationStatus.SecurityVerificationFailed,
                    PwfSdkExceptionKind.Crypto => LicenseActivationStatus.SecurityVerificationFailed,
                    PwfSdkExceptionKind.HardwareId => LicenseActivationStatus.HardwareIdUnavailable,
                    _ => LicenseActivationStatus.NetworkError
                };

                return (exStatus, new LicenseErrorInfo
                {
                    Code = exStatus.ToString().ToUpperInvariant(),
                    Message = string.IsNullOrWhiteSpace(outcome.ExceptionMessage)
                        ? "Failed to reach PWF Auth licensing service."
                        : outcome.ExceptionMessage,
                    IsNetworkFailure = outcome.ExceptionKind is PwfSdkExceptionKind.Network or PwfSdkExceptionKind.Timeout,
                    HttpStatusCode = outcome.HttpStatusCode
                });
            }

            string pwfCode = outcome.Reply?.ErrorCode ?? string.Empty;
            LicenseActivationStatus status = MapErrorCode(pwfCode, isSessionEvent: false, isNetworkHint: false, outcome.HttpStatusCode, isResetOperation);
            string msg = !string.IsNullOrWhiteSpace(outcome.Reply?.Message)
                ? outcome.Reply!.Message
                : ResolveRemoteFailureText(status, pwfCode, !string.IsNullOrWhiteSpace(outcome.ExceptionMessage) ? outcome.ExceptionMessage : DefaultMessageForStatus(status, pwfCode));

            if (status == LicenseActivationStatus.ClockSkew && !msg.Contains("clock", StringComparison.OrdinalIgnoreCase) && !msg.Contains("time", StringComparison.OrdinalIgnoreCase))
            {
                msg = $"{msg} Synchronize your Windows system clock in Date & Time settings and retry.";
            }

            return (status, new LicenseErrorInfo
            {
                Code = status.ToString().ToUpperInvariant(),
                PwfErrorCode = pwfCode,
                Message = msg,
                IsNetworkFailure = status == LicenseActivationStatus.NetworkError,
                EndsSession = (!string.IsNullOrWhiteSpace(pwfCode) && PwfErrorCodes.EndsSession(pwfCode)) ||
                              status == LicenseActivationStatus.ClientUpdateRequired,
                HttpStatusCode = outcome.HttpStatusCode,
                NextResetAtUtc = outcome.Reply?.NextResetAtUtc
            });
        }

        private static LicenseActivationStatus MapErrorCode(string? pwfCode, bool isSessionEvent, bool isNetworkHint, int? httpStatusCode = null, bool isResetOperation = false)
        {
            if (string.IsNullOrWhiteSpace(pwfCode))
            {
                if (httpStatusCode >= 500 || httpStatusCode == 429)
                    return LicenseActivationStatus.NetworkError;

                return isNetworkHint
                    ? LicenseActivationStatus.NetworkError
                    : (isSessionEvent ? LicenseActivationStatus.SessionTerminated : LicenseActivationStatus.InvalidKey);
            }

            string normalized = pwfCode.Trim().ToUpperInvariant();

            if (normalized == "CLIENT_TOO_OLD")
                return LicenseActivationStatus.ClientUpdateRequired;

            if (normalized is "BLOCKED" or "RULE_BLOCKED" or "IP_BLOCKED" or "VPN_BLOCKED" or "COUNTRY_BLOCKED" or "GEO_BLOCKED" or "ACCESS_RESTRICTED")
                return LicenseActivationStatus.AccessRestricted;

            if (normalized is "INVALID_APP_SECRET" or "INVALID_SECRET" or "APP_REVOKED" or "INVALID_SIGNATURE")
                return LicenseActivationStatus.SecurityVerificationFailed;

            if (normalized == PwfErrorCodes.ClockSkew)
                return LicenseActivationStatus.ClockSkew;

            if (normalized == PwfErrorCodes.OpenAccessLimit)
                return LicenseActivationStatus.OpenAccessLimit;

            if (normalized == PwfErrorCodes.InvalidKey ||
                normalized == PwfErrorCodes.KeyRequired ||
                normalized == PwfErrorCodes.MissingFields ||
                normalized == PwfErrorCodes.KeyAlreadyUsed ||
                normalized == PwfErrorCodes.KeyInUse ||
                normalized == PwfErrorCodes.KeyRedeemed)
                return LicenseActivationStatus.InvalidKey;

            if (normalized == PwfErrorCodes.Expired || normalized == PwfErrorCodes.KeyNotActive)
                return LicenseActivationStatus.Expired;

            if (normalized == PwfErrorCodes.Banned)
                return LicenseActivationStatus.Banned;

            if (normalized == PwfErrorCodes.Paused)
                return LicenseActivationStatus.Paused;

            if (normalized == PwfErrorCodes.HwidMismatch ||
                normalized == PwfErrorCodes.HwidReset ||
                normalized == PwfErrorCodes.NoHwid)
                return LicenseActivationStatus.HwidMismatch;

            if (normalized == PwfErrorCodes.DeviceLimit)
                return LicenseActivationStatus.DeviceLimitReached;

            if (normalized == PwfErrorCodes.RateLimited)
                return isResetOperation ? LicenseActivationStatus.ResetCooldown : LicenseActivationStatus.NetworkError;

            if (normalized == "RESET_COOLDOWN")
                return LicenseActivationStatus.ResetCooldown;

            if (normalized == PwfErrorCodes.SelfResetDisabled)
                return LicenseActivationStatus.SelfResetDisabled;

            if (normalized == PwfErrorCodes.Maintenance)
                return LicenseActivationStatus.Maintenance;

            if (normalized == PwfErrorCodes.NetworkLost || isNetworkHint)
                return LicenseActivationStatus.NetworkError;

            if (normalized == PwfErrorCodes.SessionExpired ||
                normalized == PwfErrorCodes.SessionMismatch ||
                normalized == PwfErrorCodes.SessionRevoked)
                return LicenseActivationStatus.SessionTerminated;

            if (httpStatusCode >= 500 || httpStatusCode == 429)
                return LicenseActivationStatus.NetworkError;

            return isSessionEvent ? LicenseActivationStatus.SessionTerminated : LicenseActivationStatus.InvalidKey;
        }

        private static LicenseStateSnapshot CloneSnapshot(LicenseStateSnapshot src) => new()
        {
            Status = src.Status,
            IsLicensed = src.IsLicensed,
            HasSavedKey = src.HasSavedKey,
            MaskedLicenseKey = src.MaskedLicenseKey,
            SupportId = src.SupportId,
            SessionId = src.SessionId,
            HeartbeatActive = src.HeartbeatActive,
            HeartbeatIntervalSeconds = src.HeartbeatIntervalSeconds,
            ExpiresAtUtc = src.ExpiresAtUtc,
            DaysRemaining = src.DaysRemaining,
            DevicesUsed = src.DevicesUsed,
            MaxDevices = src.MaxDevices,
            NextResetAtUtc = src.NextResetAtUtc,
            LastCheckedUtc = src.LastCheckedUtc,
            LastHeartbeatUtc = src.LastHeartbeatUtc,
            FailureReason = src.FailureReason,
            PlanName = src.PlanName,
            DeviceName = src.DeviceName,
            OsDescription = src.OsDescription,
            MaskedDeviceId = src.MaskedDeviceId,
            DiscordUrl = src.DiscordUrl,
            InstagramUrl = src.InstagramUrl,
            Ecosystem = CloneEcosystem(src.Ecosystem),
            ProtectedResource = src.ProtectedResource == null ? null : new PwfProtectedResourceInfo
            {
                Name = src.ProtectedResource.Name,
                Available = src.ProtectedResource.Available,
                VerifiedSha256 = src.ProtectedResource.VerifiedSha256,
                Sha256 = src.ProtectedResource.Sha256,
                SizeBytes = src.ProtectedResource.SizeBytes,
                StatusNote = src.ProtectedResource.StatusNote
            },
            Entitlements = src.Entitlements.Select(e => new LicenseEntitlementInfo
            {
                Code = e.Code,
                Name = e.Name,
                IsLifetime = e.IsLifetime,
                ExpiresAtUtc = e.ExpiresAtUtc,
                DaysRemaining = e.DaysRemaining
            }).ToList(),
            LastError = src.LastError == null ? null : new LicenseErrorInfo
            {
                Code = src.LastError.Code,
                PwfErrorCode = src.LastError.PwfErrorCode,
                Message = src.LastError.Message,
                IsNetworkFailure = src.LastError.IsNetworkFailure,
                EndsSession = src.LastError.EndsSession,
                HttpStatusCode = src.LastError.HttpStatusCode,
                NextResetAtUtc = src.LastError.NextResetAtUtc
            }
        };

        private static PwfAppConfigurationSnapshot CloneEcosystem(PwfAppConfigurationSnapshot? src)
        {
            if (src == null) return new PwfAppConfigurationSnapshot();
            return new PwfAppConfigurationSnapshot
            {
                AppName = src.AppName,
                CurrentAppVersion = src.CurrentAppVersion,
                LogoUrl = src.LogoUrl,
                DownloadUrl = src.DownloadUrl,
                MaintenanceMode = src.MaintenanceMode,
                MaintenanceMessage = src.MaintenanceMessage,
                WelcomeMessage = src.WelcomeMessage,
                LastSyncUtc = src.LastSyncUtc,
                IsStaleCache = src.IsStaleCache,
                ConnectionStatus = src.ConnectionStatus,
                SyncError = src.SyncError,
                SocialLinks = src.SocialLinks.Select(s => new PwfSocialLinkInfo
                {
                    LinkId = s.LinkId,
                    Platform = s.Platform,
                    Label = s.Label,
                    Url = s.Url,
                    Enabled = s.Enabled,
                    DisplayOrder = s.DisplayOrder
                }).ToList(),
                Slides = src.Slides.Select(s => new PwfSlideInfo
                {
                    Id = s.Id,
                    Title = s.Title,
                    Subtitle = s.Subtitle,
                    ImageUrl = s.ImageUrl,
                    LinkUrl = s.LinkUrl,
                    CtaLabel = s.CtaLabel,
                    Enabled = s.Enabled,
                    DisplayOrder = s.DisplayOrder
                }).ToList(),
                RemoteTexts = new Dictionary<string, string>(src.RemoteTexts, StringComparer.OrdinalIgnoreCase),
                CustomerSettings = new PwfCustomerMetadata
                {
                    CustomerPortalUrl = src.CustomerSettings?.CustomerPortalUrl,
                    SelfResetEnabled = src.CustomerSettings?.SelfResetEnabled,
                    ResetCooldownHours = src.CustomerSettings?.ResetCooldownHours,
                    AuthMode = src.CustomerSettings?.AuthMode ?? "LicenseKeyOnly",
                    CustomerVariables = src.CustomerSettings?.CustomerVariables != null
                        ? new Dictionary<string, string>(src.CustomerSettings.CustomerVariables, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                }
            };
        }

        public bool TryGetUpdateDownloadAuth(Uri requestUri, bool allowNonHttpsInTests, out PwfUpdateDownloadAuth? auth)
        {
            auth = null;
            if (_disposed || requestUri == null || !requestUri.IsAbsoluteUri)
                return false;

            bool isHttps = string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            bool isAllowedScheme = isHttps || (allowNonHttpsInTests && string.Equals(requestUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
            if (!isAllowedScheme)
                return false;

            Uri trustedBase = _session?.BaseUri ?? new Uri("https://pwfauth.com", UriKind.Absolute);
            if (!string.Equals(requestUri.Scheme, trustedBase.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(requestUri.Host, trustedBase.Host, StringComparison.OrdinalIgnoreCase) ||
                requestUri.Port != trustedBase.Port)
            {
                return false;
            }

            string? secret = PwfAppSecretResolver.Resolve(_explicitAppSecret);
            if (string.IsNullOrWhiteSpace(secret))
                return false;

            string? sessionId = _session?.SessionId;
            string? fallbackKey = null;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                LicenseActivationStatus status;
                string? activeKey;
                lock (_stateLock)
                {
                    status = _state.Status;
                    activeKey = _activeKeyInMemory;
                }

                if (status == LicenseActivationStatus.ClientUpdateRequired)
                {
                    fallbackKey = activeKey;
                    if (string.IsNullOrWhiteSpace(fallbackKey) &&
                        _store.TryLoad(out var saved) &&
                        saved != null &&
                        !saved.PendingRemoteLogout &&
                        !string.IsNullOrWhiteSpace(saved.LicenseKey))
                    {
                        fallbackKey = saved.LicenseKey.Trim();
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(fallbackKey))
                return false;

            auth = new PwfUpdateDownloadAuth
            {
                AppSecret = secret.Trim(),
                SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim(),
                LicenseKey = string.IsNullOrWhiteSpace(fallbackKey) ? null : fallbackKey.Trim()
            };
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_session != null)
            {
                try { _session.SessionEnded -= OnSdkSessionEnded; } catch { }
                try { _session.AddonsChanged -= OnSdkAddonsChanged; } catch { }
                try { _session.StopHeartbeat(); } catch { }
                try { _session.Dispose(); } catch { }
                _session = null;
            }

            _gate.Dispose();
        }
    }
}
