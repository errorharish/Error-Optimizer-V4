#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.IPC.Security;
using BiosOptimizer.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PWFAuth;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class PwfLicensingServiceTests
    {
        private const string ValidTestAppSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        private sealed class FakePwfSdkSession : IPwfAuthSdkSession
        {
            public bool IsSignedIn { get; set; }
            public string? SessionId { get; set; }
            public string? SupportId { get; set; }
            public int HeartbeatIntervalSeconds { get; set; } = 30;

            public int LoginCalls { get; private set; }
            public int ResetHardwareIdCalls { get; private set; }
            public int StartHeartbeatCalls { get; private set; }
            public int StopHeartbeatCalls { get; private set; }
            public int LogoutCalls { get; private set; }
            public int CheckUpdateCalls { get; private set; }
            public bool Disposed { get; private set; }

            public Func<string, PwfSdkCallOutcome>? OnLogin { get; set; }
            public Func<string, string, PwfSdkCallOutcome>? OnResetHardwareId { get; set; }
            public Func<string, string, PwfUpdateCheckOutcome>? OnCheckUpdate { get; set; }
            public Func<CancellationToken, Task<PwfLogoutOutcome>>? OnLogout { get; set; }

            public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
            public event EventHandler? AddonsChanged;

            public Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default)
            {
                LoginCalls++;
                PwfSdkCallOutcome outcome = OnLogin != null
                    ? OnLogin(licenseKey)
                    : new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply { Success = true, SupportId = "48271935", SessionId = "sess-1" }
                    };

                if (outcome.IsResponseReturned && outcome.Reply is { Success: true })
                {
                    IsSignedIn = true;
                    SupportId = outcome.Reply.SupportId ?? "48271935";
                    SessionId = outcome.Reply.SessionId ?? "sess-1";
                }
                else
                {
                    IsSignedIn = false;
                }

                return Task.FromResult(outcome);
            }

            public Task<PwfSdkCallOutcome> ResetHardwareIdAsync(string licenseKey, string reason = "Reset from app", CancellationToken ct = default)
            {
                ResetHardwareIdCalls++;
                PwfSdkCallOutcome outcome = OnResetHardwareId != null
                    ? OnResetHardwareId(licenseKey, reason)
                    : new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply
                        {
                            Success = true,
                            Message = "Hardware ID reset complete.",
                            NextResetAtUtc = DateTimeOffset.UtcNow.AddHours(720)
                        }
                    };

                if (outcome.IsResponseReturned && outcome.Reply is { Success: true })
                {
                    IsSignedIn = false;
                    SessionId = null;
                }

                return Task.FromResult(outcome);
            }

            public Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
            {
                CheckUpdateCalls++;
                if (OnCheckUpdate != null)
                    return Task.FromResult(OnCheckUpdate(currentVersion, channel));
                return Task.FromResult(new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = true,
                    UpdateAvailable = false,
                    Message = "Up to date"
                });
            }

            public void StartHeartbeat() => StartHeartbeatCalls++;
            public void StopHeartbeat() => StopHeartbeatCalls++;

            public async Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default)
            {
                LogoutCalls++;
                if (OnLogout != null)
                {
                    PwfLogoutOutcome res = await OnLogout(ct).ConfigureAwait(false);
                    if (res.Success)
                    {
                        IsSignedIn = false;
                        SessionId = null;
                    }
                    return res;
                }

                IsSignedIn = false;
                SessionId = null;
                return new PwfLogoutOutcome { Success = true, Message = "Signed out." };
            }

            public void RaiseAddonsChanged() => AddonsChanged?.Invoke(this, EventArgs.Empty);

            public void RaiseSessionEnded(string errorCode, string message, bool isNetworkFailure = false)
            {
                IsSignedIn = false;
                SessionEnded?.Invoke(this, new PwfSessionEndedInfo
                {
                    ErrorCode = errorCode,
                    Message = message,
                    IsNetworkFailure = isNetworkFailure,
                    EndsSession = PwfErrorCodes.EndsSession(errorCode)
                });
            }

            public void Dispose() => Disposed = true;
        }

        private static string CreateTempLicenseDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eo_pwf_lic_tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        [Fact]
        public async Task FirstActivation_BindsAndSavesKeyWithDpapi_StartsSingleHeartbeat_AndMasksKey()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                int sessionCreations = 0;
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply
                        {
                            Success = true,
                            Message = "Activated and bound to device.",
                            SupportId = "48271935",
                            SessionId = "sess-first-001",
                            HeartbeatIntervalSeconds = 30,
                            DaysRemaining = 365,
                            ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(365),
                            DevicesUsed = 1,
                            MaxDevices = 1
                        }
                    }
                };

                using var svc = new PwfLicensingService(store, _ =>
                {
                    sessionCreations++;
                    return fakeSession;
                }, ValidTestAppSecret);

                const string rawKey = "ERRV4-AAAA1-BBBB2-CCCC3-DDDD4";
                var res = await svc.ActivateAsync(rawKey, rememberKey: true);

                Assert.True(res.Success);
                Assert.Equal(LicenseActivationStatus.Active, res.Status);
                Assert.True(res.Snapshot.IsLicensed);
                Assert.True(res.Snapshot.HeartbeatActive);
                Assert.True(res.Snapshot.HasSavedKey);
                Assert.Equal("48271935", res.Snapshot.SupportId);
                Assert.Equal("sess-first-001", res.Snapshot.SessionId);
                Assert.DoesNotContain(rawKey, res.Snapshot.MaskedLicenseKey, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1, sessionCreations);
                Assert.Equal(1, fakeSession.LoginCalls);
                Assert.Equal(1, fakeSession.StartHeartbeatCalls);
                Assert.True(store.TryLoad(out var loaded) && loaded?.LicenseKey == rawKey);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task InitializeAsync_WithSavedDpapiKey_LogsInAutomaticallyAndReusesSingleSession()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                const string rawKey = "ERRV4-SAVED-11111-22222-33333";
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                Assert.True(store.Save(rawKey));

                int sessionCreations = 0;
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ =>
                {
                    sessionCreations++;
                    return fakeSession;
                }, ValidTestAppSecret);

                var initRes = await svc.InitializeAsync();
                Assert.True(initRes.Success);
                Assert.Equal(LicenseActivationStatus.Active, svc.CurrentState.Status);
                Assert.Equal(1, fakeSession.LoginCalls);
                Assert.Equal(1, sessionCreations);

                // Re-activating reuses the same single SDK session instead of allocating duplicates
                await svc.ActivateAsync(rawKey);
                Assert.Equal(1, sessionCreations);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Theory]
        [InlineData("INVALID_KEY", LicenseActivationStatus.InvalidKey)]
        [InlineData("EXPIRED", LicenseActivationStatus.Expired)]
        [InlineData("BANNED", LicenseActivationStatus.Banned)]
        [InlineData("PAUSED", LicenseActivationStatus.Paused)]
        [InlineData("HWID_MISMATCH", LicenseActivationStatus.HwidMismatch)]
        [InlineData("DEVICE_LIMIT", LicenseActivationStatus.DeviceLimitReached)]
        public async Task RejectedLoginStates_MapAccurately_AndNeverUnlockOrStartHeartbeat(string pwfErrorCode, LicenseActivationStatus expectedStatus)
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply
                        {
                            Success = false,
                            ErrorCode = pwfErrorCode,
                            Message = $"Rejected with {pwfErrorCode}",
                            DevicesUsed = 1,
                            MaxDevices = 1
                        }
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var res = await svc.ActivateAsync("ERRV4-TESTK-00000-00000-00001");

                Assert.False(res.Success);
                Assert.Equal(expectedStatus, res.Status);
                Assert.False(res.Snapshot.IsLicensed);
                Assert.False(res.Snapshot.HeartbeatActive);
                Assert.Equal(0, fakeSession.StartHeartbeatCalls);
                Assert.Equal(pwfErrorCode, res.Error?.PwfErrorCode);
                Assert.False(store.HasSavedKey());
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void CustomerSelfServiceReset_UsesResetHardwareIdAsync_AndNeverExposesObsoleteRequestMethod()
        {
            Assert.NotNull(typeof(ILicensingService).GetMethod("ResetDeviceAsync"));
            Assert.NotNull(typeof(PwfLicensingService).GetMethod("ResetDeviceAsync"));
            Assert.NotNull(typeof(IPwfAuthSdkSession).GetMethod("ResetHardwareIdAsync"));
            Assert.Null(typeof(IPwfAuthSdkSession).GetMethod("RequestHardwareResetAsync"));
            Assert.Contains("ResetLicenseDevice", Enum.GetNames<IpcMessageType>());
        }

        [Fact]
        public async Task AdminReset_TerminatesOldDeviceHeartbeat_AndAllowsCleanReActivationThroughLoginFlow()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);

                var act1 = await svc.ActivateAsync("ERRV4-ADMIN-11111-22222-33333");
                Assert.True(act1.Success);
                Assert.True(svc.CurrentState.IsLicensed);

                // Admin resets HWID in PWF Auth Dashboard -> previous device session receives HWID_RESET on heartbeat
                fakeSession.RaiseSessionEnded(PwfErrorCodes.HwidReset, "Administrator reset hardware binding for this key.");

                Assert.False(svc.CurrentState.IsLicensed);
                Assert.False(svc.CurrentState.HeartbeatActive);
                Assert.Equal(LicenseActivationStatus.HwidMismatch, svc.CurrentState.Status);
                Assert.Contains("reset", svc.CurrentState.FailureReason, StringComparison.OrdinalIgnoreCase);

                // Customer activates via normal LoginAsync after admin reset -> session restores cleanly
                var reactivate = await svc.ActivateAsync("ERRV4-ADMIN-11111-22222-33333");
                Assert.True(reactivate.Success);
                Assert.True(reactivate.Snapshot.IsLicensed);
                Assert.True(reactivate.Snapshot.HeartbeatActive);
                Assert.Equal(2, fakeSession.LoginCalls);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Theory]
        [InlineData("CLOCK_SKEW", 400, LicenseActivationStatus.ClockSkew, "system clock")]
        [InlineData("OPEN_ACCESS_LIMIT", 429, LicenseActivationStatus.OpenAccessLimit, "capacity")]
        [InlineData("BLOCKED", 403, LicenseActivationStatus.AccessRestricted, "restricted")]
        [InlineData("KEY_REDEEMED", 403, LicenseActivationStatus.InvalidKey, "redeemed")]
        [InlineData("CLIENT_TOO_OLD", 426, LicenseActivationStatus.ClientUpdateRequired, "newer version")]
        public async Task ProtocolErrorCodes_MapToExactActionableStatuses(
            string pwfCode,
            int httpCode,
            LicenseActivationStatus expectedStatus,
            string expectedKeyword)
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        HttpStatusCode = httpCode,
                        Reply = new PwfParsedReply
                        {
                            Success = false,
                            ErrorCode = pwfCode,
                            Message = string.Empty
                        }
                    },
                    OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload { Version = "4.5.0", Sha256 = new string('a', 64), DownloadUrl = "https://pwfauth.com/dl.zip" }
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var res = await svc.ActivateAsync("ERRV4-ERRCD-11111-22222-33333");

                Assert.False(res.Success);
                Assert.Equal(expectedStatus, res.Status);
                Assert.False(res.Snapshot.IsLicensed);
                Assert.Contains(expectedKeyword, res.Message, StringComparison.OrdinalIgnoreCase);

                if (expectedStatus == LicenseActivationStatus.ClientUpdateRequired)
                {
                    var upd = await svc.CheckForAppUpdateAsync("4.2.0", "stable");
                    Assert.True(upd.Success);
                    Assert.True(upd.UpdateAvailable);
                    Assert.Equal(1, fakeSession.CheckUpdateCalls);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task NetworkTimeout_MapsToNetworkError_WithoutUnlocking()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = false,
                        ExceptionKind = PwfSdkExceptionKind.Timeout,
                        ExceptionMessage = "Connection to license server timed out."
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var res = await svc.ActivateAsync("ERRV4-NETWK-11111-22222-33333");

                Assert.False(res.Success);
                Assert.Equal(LicenseActivationStatus.NetworkError, res.Status);
                Assert.True(res.Error?.IsNetworkFailure);
                Assert.False(res.Snapshot.IsLicensed);
                Assert.Equal(0, fakeSession.StartHeartbeatCalls);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task HeartbeatSessionEnded_TerminatesActiveSessionAndEmitsStateChanged()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);

                var observed = new List<LicenseStateSnapshot>();
                svc.StateChanged += (_, snap) => observed.Add(snap);

                var act = await svc.ActivateAsync("ERRV4-HEART-11111-22222-33333");
                Assert.True(act.Success);
                Assert.True(svc.CurrentState.IsLicensed);

                fakeSession.RaiseSessionEnded(PwfErrorCodes.Paused, "License paused by administrator.");

                Assert.False(svc.CurrentState.IsLicensed);
                Assert.False(svc.CurrentState.HeartbeatActive);
                Assert.Equal(LicenseActivationStatus.Paused, svc.CurrentState.Status);
                Assert.Contains("paused", svc.CurrentState.FailureReason, StringComparison.OrdinalIgnoreCase);
                Assert.True(observed.Count >= 2);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task DpapiLicenseStore_EncryptsOnDisk_RejectsTampering_AndDeactivateClears()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                const string rawKey = "ERRV4-DPAPI-99999-88888-77777";
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                Assert.True(store.Save(rawKey));
                Assert.True(File.Exists(store.StorageFilePath));

                byte[] diskBytes = File.ReadAllBytes(store.StorageFilePath);
                string utf8Probe = Encoding.UTF8.GetString(diskBytes);
                Assert.DoesNotContain("ERRV4-DPAPI", utf8Probe, StringComparison.Ordinal);

                // Deactivate clears stored DPAPI key and signs out
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                await svc.ActivateAsync(rawKey);
                var deact = await svc.DeactivateLocalAsync();
                Assert.True(deact.Success);
                Assert.False(store.HasSavedKey());
                Assert.Equal(1, fakeSession.LogoutCalls);

                // Tampering with encrypted blob fails closed cleanly without throwing
                Assert.True(store.Save(rawKey));
                byte[] corrupt = File.ReadAllBytes(store.StorageFilePath);
                corrupt[^1] ^= 0xFF;
                File.WriteAllBytes(store.StorageFilePath, corrupt);
                Assert.False(store.TryLoad(out var parsedCorrupt));
                Assert.Null(parsedCorrupt);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void IpcAuthorizationPolicy_And_AppSecretValidation_FailClosed()
        {
            // Read-only status allowed for authenticated standard user + admin, denied unauthenticated
            Assert.True(IpcAuthorizationPolicy.IsReadOnlyOperation(IpcMessageType.GetLicenseStatus));
            Assert.True(IpcAuthorizationPolicy.IsAuthorized(IpcMessageType.GetLicenseStatus, callerAuthenticated: true, isClientAdmin: false, out _));
            Assert.False(IpcAuthorizationPolicy.IsAuthorized(IpcMessageType.GetLicenseStatus, callerAuthenticated: false, isClientAdmin: false, out _));

            // Customer-facing license commands are allowed for authenticated standard user + admin,
            // while unauthenticated callers remain denied and IsReadOnlyOperation remains false.
            foreach (IpcMessageType op in new[]
            {
                IpcMessageType.ActivateLicense,
                IpcMessageType.DeactivateLocalLicense,
                IpcMessageType.TrackPwfSocialClick
            })
            {
                Assert.False(IpcAuthorizationPolicy.IsReadOnlyOperation(op));
                Assert.True(IpcAuthorizationPolicy.IsUserLicenseOperation(op));
                Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(op));
                Assert.False(IpcAuthorizationPolicy.IsAuthorized(op, callerAuthenticated: false, isClientAdmin: false, out _));
                Assert.True(IpcAuthorizationPolicy.IsAuthorized(op, callerAuthenticated: true, isClientAdmin: false, out _));
                Assert.True(IpcAuthorizationPolicy.IsAuthorized(op, callerAuthenticated: true, isClientAdmin: true, out _));
            }

            // System-mutating operations MUST still require admin privilege
            foreach (IpcMessageType adminOp in new[]
            {
                IpcMessageType.ApplyTier,
                IpcMessageType.ExecuteOneClick,
                IpcMessageType.ApplyPowerPlan,
                IpcMessageType.SaveUnifiedSettings,
                IpcMessageType.DisableWindowsSecurity
            })
            {
                Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(adminOp));
                Assert.False(IpcAuthorizationPolicy.IsAuthorized(adminOp, callerAuthenticated: true, isClientAdmin: false, out _));
                Assert.True(IpcAuthorizationPolicy.IsAuthorized(adminOp, callerAuthenticated: true, isClientAdmin: true, out _));
            }

            // App secret validation enforces 64-char hex format
            Assert.True(PwfAppSecretResolver.IsValidAppSecret(ValidTestAppSecret));
            Assert.False(PwfAppSecretResolver.IsValidAppSecret("pwf_developer_key_must_never_pass"));
            Assert.False(PwfAppSecretResolver.IsValidAppSecret("short"));
        }

        [Fact]
        public void BackendServiceRegistration_RegistersSingleCentralizedLicensingService()
        {
            var services = new ServiceCollection();
            BackendServiceRegistration.RegisterBackendServices(services);
            using var provider = services.BuildServiceProvider();

            var s1 = provider.GetRequiredService<ILicensingService>();
            var s2 = provider.GetRequiredService<ILicensingService>();
            Assert.Same(s1, s2);
            Assert.IsType<PwfLicensingService>(s1);
        }

        [Fact]
        public async Task HasEntitlement_EnforcesActiveSessionAndNonExpiredMatchingAddon()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply
                        {
                            Success = true,
                            SessionId = "s-ent",
                            SupportId = "sup-ent",
                            Entitlements = new List<LicenseEntitlementInfo>
                            {
                                new() { Code = "pro_addon", Name = "Pro Addon", IsLifetime = true },
                                new() { Code = "expired_addon", Name = "Expired", IsLifetime = false, ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1) }
                            }
                        }
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                Assert.False(svc.HasEntitlement("pro_addon"));

                Assert.True((await svc.ActivateAsync("ERRV4-ENTTL-11111-22222-33333")).Success);
                Assert.True(svc.HasEntitlement("PRO_ADDON"));
                Assert.False(svc.HasEntitlement("expired_addon"));
                Assert.False(svc.HasEntitlement("missing_addon"));

                fakeSession.RaiseSessionEnded(PwfErrorCodes.Banned, "Key banned");
                Assert.False(svc.HasEntitlement("pro_addon"));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task HeartbeatSessionEnded_NetworkFailure_DistinguishesNetworkErrorAndLocksSession()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);

                LicenseStateSnapshot? lastEvent = null;
                svc.StateChanged += (_, snap) => lastEvent = snap;

                Assert.True((await svc.ActivateAsync("ERRV4-NETHB-11111-22222-33333")).Success);

                fakeSession.RaiseSessionEnded(string.Empty, "Lost connectivity to licensing server.", isNetworkFailure: true);

                Assert.False(svc.CurrentState.IsLicensed);
                Assert.Equal(LicenseActivationStatus.NetworkError, svc.CurrentState.Status);
                Assert.True(svc.CurrentState.LastError?.IsNetworkFailure);
                Assert.NotNull(lastEvent);
                Assert.False(lastEvent!.IsLicensed);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task NamedPipeServer_EnforcesLicensingAcrossLifecycle_WhileAllowingBootstrapOps()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession();
                using var licensing = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);

                using var host = new Microsoft.Extensions.Hosting.HostBuilder()
                    .ConfigureServices((_, services) =>
                    {
                        services.AddLogging();
                        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
                        services.AddSingleton<ILicensingService>(licensing);
                        services.AddSingleton<NamedPipeServer>();
                    })
                    .Build();

                var server = host.Services.GetRequiredService<NamedPipeServer>();

                // 1. Pre-activation: bootstrap & license endpoints MUST work
                var versionResp = await server.DispatchInProcessAsync(new IpcMessage { Type = IpcMessageType.GetVersion }, _ => { }, CancellationToken.None);
                Assert.True(versionResp.Success, versionResp.ErrorMessage);

                var statusResp = await server.DispatchInProcessAsync(new IpcMessage { Type = IpcMessageType.GetLicenseStatus }, _ => { }, CancellationToken.None);
                Assert.True(statusResp.Success, statusResp.ErrorMessage);

                var settingsReadResp = await server.DispatchInProcessAsync(new IpcMessage { Type = IpcMessageType.GetUnifiedSettings }, _ => { }, CancellationToken.None);
                Assert.True(settingsReadResp.Success, settingsReadResp.ErrorMessage);

                // 2. Pre-activation: protected optimization operations MUST fail closed
                foreach (IpcMessageType protectedOp in new[]
                {
                    IpcMessageType.PreviewTier,
                    IpcMessageType.ApplyTier,
                    IpcMessageType.DiscoverOneClick,
                    IpcMessageType.ExecuteOneClick,
                    IpcMessageType.ScanAdaptiveProcess,
                    IpcMessageType.V4GetMaximumPerformancePlan,
                    IpcMessageType.TriggerAutoOptimizeNow,
                    IpcMessageType.SaveUnifiedSettings
                })
                {
                    var blocked = await server.DispatchInProcessAsync(new IpcMessage { Type = protectedOp }, _ => { }, CancellationToken.None);
                    Assert.False(blocked.Success, $"Expected '{protectedOp}' to be blocked while unlicensed.");
                    Assert.Contains("LICENSE_REQUIRED", blocked.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
                }

                // 3. Activate via IPC -> protected operations authorize (GetUnifiedSettings / ScanAdaptiveProcess / GetLicenseStatus)
                string actPayload = System.Text.Json.JsonSerializer.Serialize(new LicenseActivationRequest
                {
                    LicenseKey = "ERRV4-PIPE1-11111-22222-33333",
                    RememberKey = true
                });
                var actResp = await server.DispatchInProcessAsync(
                    new IpcMessage { Type = IpcMessageType.ActivateLicense, Payload = actPayload },
                    _ => { },
                    CancellationToken.None);
                Assert.True(actResp.Success, actResp.ErrorMessage);
                Assert.True(licensing.CurrentState.IsLicensed);

                var unlockedScan = await server.DispatchInProcessAsync(
                    new IpcMessage { Type = IpcMessageType.ScanAdaptiveProcess },
                    _ => { },
                    CancellationToken.None);
                Assert.True(unlockedScan.Success, unlockedScan.ErrorMessage);

                // 4. Session termination immediately revokes protected access at execution time
                fakeSession.RaiseSessionEnded(PwfErrorCodes.Banned, "Key revoked.");
                var revokedScan = await server.DispatchInProcessAsync(
                    new IpcMessage { Type = IpcMessageType.ScanAdaptiveProcess },
                    _ => { },
                    CancellationToken.None);
                Assert.False(revokedScan.Success);
                Assert.Contains("LICENSE_REQUIRED:Banned", revokedScan.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void DpapiLicenseStore_LocalMachineScope_RestrictsUsersAclWhenSupported()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.LocalMachine);
                Assert.True(store.Save("ERRV4-ACL01-11111-22222-33333"));
                Assert.True(store.TryLoad(out var loaded));
                Assert.Equal("ERRV4-ACL01-11111-22222-33333", loaded?.LicenseKey);

                var fileSec = new FileInfo(store.StorageFilePath).GetAccessControl();
                var usersSid = new System.Security.Principal.SecurityIdentifier(
                    System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
                var rules = fileSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier));

                foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules)
                {
                    Assert.NotEqual(usersSid, rule.IdentityReference);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void IsLicensingExemptOperation_OnlyAllowsExpectedBootstrapAndLicensingOps()
        {
            var expectedExempt = new HashSet<IpcMessageType>
            {
                IpcMessageType.GetLicenseStatus,
                IpcMessageType.ActivateLicense,
                IpcMessageType.DeactivateLocalLicense,
                IpcMessageType.ResetLicenseDevice,
                IpcMessageType.RefreshPwfEcosystem,
                IpcMessageType.TrackPwfSocialClick,
                IpcMessageType.GetUpdateStatus,
                IpcMessageType.CheckForUpdates,
                IpcMessageType.DownloadUpdate,
                IpcMessageType.InstallUpdate,
                IpcMessageType.SkipUpdateVersion,
                IpcMessageType.SetUpdateChannel,
                IpcMessageType.GetVersion,
                IpcMessageType.GetDashboard,
                IpcMessageType.GetSystemInfo,
                IpcMessageType.GetHardwareInfo,
                IpcMessageType.GetCapabilities,
                IpcMessageType.GetUnifiedSettings,
                IpcMessageType.GetStartupRegistrationStatus,
                IpcMessageType.GetKernelTelemetry,
                IpcMessageType.SetTelemetrySubscriptionActive,
                IpcMessageType.ReportInteractiveSessionState
            };

            foreach (IpcMessageType msgType in Enum.GetValues<IpcMessageType>())
            {
                bool shouldBeExempt = expectedExempt.Contains(msgType);
                Assert.Equal(shouldBeExempt, NamedPipeServer.IsLicensingExemptOperation(msgType));
            }

            foreach (LicenseActivationStatus st in new[]
            {
                LicenseActivationStatus.Unactivated,
                LicenseActivationStatus.Validating,
                LicenseActivationStatus.Expired,
                LicenseActivationStatus.Banned,
                LicenseActivationStatus.Paused,
                LicenseActivationStatus.HwidMismatch,
                LicenseActivationStatus.SessionTerminated,
                LicenseActivationStatus.NetworkError
            })
            {
                string msg = InProcessBackend.BuildLicenseDenyReason(new LicenseStateSnapshot { Status = st, IsLicensed = false });
                Assert.Contains("LICENSE_REQUIRED", msg, StringComparison.Ordinal);
                Assert.Contains(st.ToString(), msg, StringComparison.Ordinal);
            }
        }

        [Fact]
        public async Task MissingOrMalformedAppSecret_FailsClosedWithSafeDiagnostic_NeverSilentSuccess()
        {
            string tempDir = CreateTempLicenseDir();
            string? priorEnv = Environment.GetEnvironmentVariable(PwfAppSecretResolver.EnvironmentVariableName);
            try
            {
                Environment.SetEnvironmentVariable(PwfAppSecretResolver.EnvironmentVariableName, null);
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                int sessions = 0;

                // 1. Missing App Secret -> Activate fails closed with APP_SECRET_NOT_CONFIGURED
                using (var svcMissing = new PwfLicensingService(store, _ => { sessions++; return new FakePwfSdkSession(); }, explicitAppSecret: null))
                {
                    var actRes = await svcMissing.ActivateAsync("ERRV4-CONFG-11111-22222-33333");
                    Assert.False(actRes.Success);
                    Assert.Equal(LicenseActivationStatus.ConfigurationMissing, actRes.Status);
                    Assert.False(actRes.Snapshot.IsLicensed);
                    Assert.Equal("APP_SECRET_NOT_CONFIGURED", actRes.Error?.Code);
                }

                // 2. Developer API key (`pwf_...`) supplied -> rejected with APP_SECRET_INVALID without leaking candidate value
                const string fakeDevKey = "pwf_live_developer_secret_never_allowed_0123456789abcdef";
                using (var svcDevKey = new PwfLicensingService(store, _ => { sessions++; return new FakePwfSdkSession(); }, explicitAppSecret: fakeDevKey))
                {
                    var res = await svcDevKey.ActivateAsync("ERRV4-CONFG-11111-22222-33333");
                    Assert.False(res.Success);
                    Assert.Equal(LicenseActivationStatus.ConfigurationMissing, res.Status);
                    Assert.Equal("APP_SECRET_INVALID", res.Error?.Code);
                    Assert.Contains("Developer API key", res.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(fakeDevKey, res.Message, StringComparison.Ordinal);
                }

                // 3. Malformed hex secret in env var -> fails closed on InitializeAsync with saved DPAPI key too
                Environment.SetEnvironmentVariable(PwfAppSecretResolver.EnvironmentVariableName, "not-64-hex-chars");
                Assert.True(store.Save("ERRV4-SAVED-11111-22222-33333"));
                using (var svcMalformedEnv = new PwfLicensingService(store, _ => { sessions++; return new FakePwfSdkSession(); }, explicitAppSecret: null))
                {
                    var initRes = await svcMalformedEnv.InitializeAsync();
                    Assert.False(initRes.Success);
                    Assert.Equal(LicenseActivationStatus.ConfigurationMissing, initRes.Status);
                    Assert.Equal("APP_SECRET_INVALID", initRes.Error?.Code);
                    Assert.False(svcMalformedEnv.CurrentState.IsLicensed);
                    Assert.DoesNotContain("not-64-hex-chars", initRes.Message, StringComparison.Ordinal);
                }

                Assert.Equal(0, sessions);
            }
            finally
            {
                Environment.SetEnvironmentVariable(PwfAppSecretResolver.EnvironmentVariableName, priorEnv);
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private sealed class FakeEcosystemSession : IPwfAuthSdkSession
        {
            public bool IsSignedIn { get; set; }
            public string? SessionId { get; set; } = "eco-sess";
            public string? SupportId { get; set; } = "eco-sup";
            public int HeartbeatIntervalSeconds { get; set; } = 30;
            public List<LicenseEntitlementInfo> MutableAddons { get; } = new();
            public IReadOnlyList<LicenseEntitlementInfo> Entitlements => MutableAddons;
            public Func<bool, PwfEcosystemFetchOutcome>? OnFetchEcosystem { get; set; }
            public int LastTrackedClickId { get; private set; }

            public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
            public event EventHandler? AddonsChanged;

            public Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default)
            {
                IsSignedIn = true;
                return Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = new PwfParsedReply { Success = true, SupportId = SupportId, SessionId = SessionId, Message = "Welcome from PWF Server!", HeartbeatIntervalSeconds = 30 }
                });
            }

            public Task<PwfEcosystemFetchOutcome> FetchEcosystemSnapshotAsync(bool includeAuthenticatedData, CancellationToken ct = default)
                => Task.FromResult(OnFetchEcosystem != null
                    ? OnFetchEcosystem(includeAuthenticatedData)
                    : new PwfEcosystemFetchOutcome { Success = true, Configuration = new PwfAppConfigurationSnapshot { ConnectionStatus = "Connected", LastSyncUtc = DateTimeOffset.UtcNow } });

            public Task<bool> TrackSocialClickAsync(int linkId, CancellationToken ct = default)
            {
                LastTrackedClickId = linkId;
                return Task.FromResult(linkId > 0);
            }

            public Task<PwfProtectedResourceInfo> FetchProtectedResourceMetadataAsync(string resourceName, CancellationToken ct = default)
                => Task.FromResult(new PwfProtectedResourceInfo
                {
                    Name = resourceName,
                    Available = IsSignedIn,
                    VerifiedSha256 = IsSignedIn,
                    Sha256 = IsSignedIn ? new string('c', 64) : null,
                    SizeBytes = IsSignedIn ? 4096 : 0,
                    StatusNote = IsSignedIn ? "Verified" : "Unauthenticated"
                });

            public void StartHeartbeat() { }
            public void StopHeartbeat() { }
            public Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default)
            {
                IsSignedIn = false;
                return Task.FromResult(new PwfLogoutOutcome { Success = true, Message = "Signed out." });
            }
            public void RaiseAddonsChanged() => AddonsChanged?.Invoke(this, EventArgs.Empty);
            public void RaiseSessionEnded(string code, string msg)
            {
                IsSignedIn = false;
                SessionEnded?.Invoke(this, new PwfSessionEndedInfo { ErrorCode = code, Message = msg, EndsSession = PwfErrorCodes.EndsSession(code) });
            }
            public void Dispose() { }
        }

        [Fact]
        public async Task EcosystemSync_ReusesDynamicSettings_CachesOfflineAsStale_TracksSocialClicks_AndUpdatesAddonsDynamically()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var fake = new FakeEcosystemSession
                {
                    OnFetchEcosystem = authenticated => new PwfEcosystemFetchOutcome
                    {
                        Success = true,
                        Configuration = new PwfAppConfigurationSnapshot
                        {
                            AppName = "ERROR OPTIMIZER CLOUD",
                            CurrentAppVersion = "4.2.0",
                            WelcomeMessage = "Custom Server Welcome!",
                            MaintenanceMode = true,
                            MaintenanceMessage = "Server notice",
                            LastSyncUtc = DateTimeOffset.UtcNow,
                            IsStaleCache = false,
                            ConnectionStatus = "Connected",
                            SocialLinks = new List<PwfSocialLinkInfo>
                            {
                                new() { LinkId = 7, Platform = "discord", Label = "Live Discord", Url = "https://discord.gg/updated-live", Enabled = true, DisplayOrder = 1 },
                                new() { LinkId = 8, Platform = "x", Label = "Disabled X", Url = "https://x.com/off", Enabled = false, DisplayOrder = 2 }
                            },
                            RemoteTexts = authenticated ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["key_banned"] = "Your key was blocked by support.",
                                ["running_refused"] = "Session interrupted by admin."
                            } : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                            CustomerSettings = new PwfCustomerMetadata
                            {
                                CustomerPortalUrl = "https://portal.pwfauth.com",
                                SelfResetEnabled = false,
                                ResetCooldownHours = 72
                            }
                        },
                        Addons = authenticated ? new List<LicenseEntitlementInfo>
                        {
                            new() { Code = "turbo_pack", Name = "Turbo Pack", IsLifetime = true }
                        } : null
                    }
                };

                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                using (var svc = new PwfLicensingService(store, _ => fake, ValidTestAppSecret))
                {
                    var actRes = await svc.ActivateAsync("ERRV4-ECOOO-11111-22222-33333", rememberKey: false);
                    Assert.True(actRes.Success);
                    Assert.Equal("ERROR OPTIMIZER CLOUD", actRes.Snapshot.Ecosystem.AppName);
                    Assert.Equal("https://discord.gg/updated-live", actRes.Snapshot.DiscordUrl);
                    Assert.Null(actRes.Snapshot.InstagramUrl); // Never falls back to hardcoded URLs
                    Assert.False(actRes.Snapshot.Ecosystem.IsStaleCache);
                    Assert.Equal("Connected", actRes.Snapshot.Ecosystem.ConnectionStatus);
                    Assert.False(actRes.Snapshot.Ecosystem.CustomerSettings.SelfResetEnabled);
                    Assert.Single(actRes.Snapshot.Entitlements);

                    // Social click tracking
                    Assert.True(await svc.TrackSocialClickAsync(7));
                    Assert.Equal(7, fake.LastTrackedClickId);

                    // AddonsChanged dynamic update
                    fake.MutableAddons.Add(new LicenseEntitlementInfo { Code = "studio_addon", Name = "Studio Addon", IsLifetime = false, DaysRemaining = 30 });
                    fake.RaiseAddonsChanged();
                    Assert.Contains(svc.CurrentState.Entitlements, e => e.Code == "studio_addon");

                    // Protected resource metadata requires signed-in session and preserves zero secret leakage
                    var resInfo = await svc.FetchProtectedResourceMetadataAsync("core-data.bin");
                    Assert.True(resInfo.Available);
                    Assert.True(resInfo.VerifiedSha256);
                }

                // Restart offline -> cached ecosystem loads as IsStaleCache = true (never marked fresh live Connected!)
                var offlineFake = new FakeEcosystemSession
                {
                    OnFetchEcosystem = _ => new PwfEcosystemFetchOutcome
                    {
                        Success = false,
                        IsNetworkOrServerError = true,
                        ErrorMessage = "Network offline"
                    }
                };
                using (var offlineSvc = new PwfLicensingService(new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser), _ => offlineFake, ValidTestAppSecret))
                {
                    var cachedBefore = offlineSvc.CurrentState.Ecosystem;
                    Assert.True(cachedBefore.IsStaleCache);
                    Assert.Equal("ERROR OPTIMIZER CLOUD", cachedBefore.AppName);
                    Assert.Equal("https://discord.gg/updated-live", offlineSvc.CurrentState.DiscordUrl);

                    var refreshOffline = await offlineSvc.RefreshEcosystemAsync();
                    Assert.False(refreshOffline.Success);
                    Assert.True(refreshOffline.Snapshot.Ecosystem.IsStaleCache);
                    Assert.Equal("Cached (Offline)", refreshOffline.Snapshot.Ecosystem.ConnectionStatus);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Theory]
        [InlineData("BLOCKED", 403, LicenseActivationStatus.AccessRestricted, false, "Policy block")]
        [InlineData("RULE_BLOCKED", 403, LicenseActivationStatus.AccessRestricted, false, "Rule blocked")]
        [InlineData("IP_BLOCKED", 403, LicenseActivationStatus.AccessRestricted, false, "IP address blocked")]
        [InlineData("VPN_BLOCKED", 403, LicenseActivationStatus.AccessRestricted, false, "VPN detected")]
        [InlineData("ACCESS_RESTRICTED", 403, LicenseActivationStatus.AccessRestricted, false, "Region blocked")]
        [InlineData("", 403, LicenseActivationStatus.InvalidKey, false, "Forbidden by edge gateway")]
        [InlineData("UNAUTHORIZED", 403, LicenseActivationStatus.InvalidKey, false, "Authentication rejected")]
        [InlineData("ACCESS_DENIED", 403, LicenseActivationStatus.InvalidKey, false, "Access denied")]
        [InlineData("INVALID_APP_SECRET", 403, LicenseActivationStatus.SecurityVerificationFailed, false, "App secret mismatch")]
        [InlineData("APP_REVOKED", 403, LicenseActivationStatus.SecurityVerificationFailed, false, "App revoked")]
        [InlineData("", 503, LicenseActivationStatus.NetworkError, true, "Service temporarily unavailable")]
        [InlineData("UPSTREAM_TIMEOUT", 502, LicenseActivationStatus.NetworkError, true, "Bad gateway")]
        public async Task Http403AndRemoteErrors_DistinguishRuleBlocksFromAuthSecurityAndServerErrors(
            string pwfCode,
            int httpStatusCode,
            LicenseActivationStatus expectedStatus,
            bool expectedNetworkFailure,
            string serverMessage)
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        HttpStatusCode = httpStatusCode,
                        Reply = new PwfParsedReply
                        {
                            Success = false,
                            ErrorCode = pwfCode,
                            Message = serverMessage
                        }
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var res = await svc.ActivateAsync("ERRV4-40300-11111-22222-33333");

                Assert.False(res.Success);
                Assert.Equal(expectedStatus, res.Status);
                Assert.False(res.Snapshot.IsLicensed);
                Assert.NotNull(res.Snapshot.LastError);
                Assert.Equal(expectedNetworkFailure, res.Snapshot.LastError!.IsNetworkFailure);
                Assert.Equal(httpStatusCode, res.Snapshot.LastError.HttpStatusCode);
                Assert.Contains(serverMessage, res.Message, StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task ClientTooOld_ForcedUpdate_BlocksProtectedIpcRoutesAndStaysLockedWhenUpdateCheckFailsOrIsUpToDate()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                int checkAttempt = 0;
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        HttpStatusCode = 426,
                        Reply = new PwfParsedReply
                        {
                            Success = false,
                            ErrorCode = "CLIENT_TOO_OLD",
                            Message = "Minimum client version 4.9.0 required."
                        }
                    },
                    OnCheckUpdate = (_, _) =>
                    {
                        checkAttempt++;
                        return checkAttempt == 1
                            ? new PwfUpdateCheckOutcome
                            {
                                IsResponseReturned = false,
                                Success = false,
                                ExceptionKind = PwfSdkExceptionKind.Network,
                                Message = "Update CDN unreachable"
                            }
                            : new PwfUpdateCheckOutcome
                            {
                                IsResponseReturned = true,
                                Success = true,
                                UpdateAvailable = false
                            };
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var services = new ServiceCollection()
                    .AddSingleton<ILicensingService>(svc)
                    .BuildServiceProvider();
                var pipeServer = new NamedPipeServer(
                    NullLogger<NamedPipeServer>.Instance,
                    services,
                    new ConfigurationBuilder().Build());

                var actRes = await svc.ActivateAsync("ERRV4-OLDCL-11111-22222-33333");
                Assert.False(actRes.Success);
                Assert.Equal(LicenseActivationStatus.ClientUpdateRequired, actRes.Status);
                Assert.True(actRes.Snapshot.LastError?.EndsSession);

                IpcMessageType[] protectedOps =
                {
                    IpcMessageType.ExecuteOneClick,
                    IpcMessageType.ApplyTier,
                    IpcMessageType.V4ExecuteMaximumPerformancePass,
                    IpcMessageType.SaveUnifiedSettings
                };

                foreach (IpcMessageType protectedOp in protectedOps)
                {
                    IpcResponse blocked = await pipeServer.RouteAsync(
                        new IpcMessage { Type = protectedOp },
                        _ => { },
                        CancellationToken.None,
                        isClientAdmin: true,
                        callerAuthenticated: true);
                    Assert.False(blocked.Success, $"Expected {protectedOp} to be blocked under CLIENT_TOO_OLD");
                    Assert.Contains("LICENSE_REQUIRED", blocked.ErrorMessage ?? string.Empty);
                }

                // Exempt status operations remain accessible so user can inspect state and install updates
                IpcResponse licStatus = await pipeServer.RouteAsync(
                    new IpcMessage { Type = IpcMessageType.GetLicenseStatus },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: true,
                    callerAuthenticated: true);
                Assert.True(licStatus.Success);

                // Even after failed update check or "up to date" response, restricted session stays locked
                var failedCheck = await svc.CheckForAppUpdateAsync("4.0.0", "stable");
                Assert.False(failedCheck.Success);
                var upToDateCheck = await svc.CheckForAppUpdateAsync("4.0.0", "stable");
                Assert.True(upToDateCheck.Success);
                Assert.False(upToDateCheck.UpdateAvailable);

                Assert.Equal(LicenseActivationStatus.ClientUpdateRequired, svc.CurrentState.Status);
                Assert.False(svc.CurrentState.IsLicensed);
                IpcResponse stillBlocked = await pipeServer.RouteAsync(
                    new IpcMessage { Type = IpcMessageType.ExecuteOneClick },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: true,
                    callerAuthenticated: true);
                Assert.False(stillBlocked.Success);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task EntitlementGate_EnforcesMappedOperationsEndToEnd_WithoutBlockingBaseFeatures()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply
                        {
                            Success = true,
                            SessionId = "s-ent-pipe",
                            SupportId = "sup-pipe",
                            Entitlements = new List<LicenseEntitlementInfo>
                            {
                                new() { Code = "pro_addon", Name = "Pro Addon", IsLifetime = true },
                                new() { Code = "expired_addon", Name = "Expired Addon", IsLifetime = false, ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) }
                            }
                        }
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var services = new ServiceCollection()
                    .AddSingleton<ILicensingService>(svc)
                    .BuildServiceProvider();
                var pipeServer = new NamedPipeServer(
                    NullLogger<NamedPipeServer>.Instance,
                    services,
                    new ConfigurationBuilder().Build());

                var overrides = new Dictionary<IpcMessageType, string>
                {
                    [IpcMessageType.V4ExecuteMaximumPerformancePass] = "pro_addon",
                    [IpcMessageType.ApexExecute] = "expired_addon"
                };

                // Inactive session denies all non-exempt ops regardless of overrides
                Assert.False(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.ExecuteOneClick, overrides, out string preDeny));
                Assert.Contains("LICENSE_REQUIRED", preDeny);

                Assert.True((await svc.ActivateAsync("ERRV4-PIPEE-11111-22222-33333")).Success);

                // Unmapped base operations always remain allowed without inventing addon codes
                Assert.Null(NamedPipeServer.GetRequiredEntitlementForOperation(IpcMessageType.ExecuteOneClick));
                Assert.True(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.ExecuteOneClick, overrides, out _));
                Assert.True(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.ApplyTier, overrides, out _));

                // Mapped operations verify real non-expired PWF Auth add-ons fail-closed
                Assert.True(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.V4ExecuteMaximumPerformancePass, overrides, out _));
                Assert.False(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.ApexExecute, overrides, out string expiredDeny));
                Assert.Contains("ENTITLEMENT_REQUIRED:expired_addon", expiredDeny);

                var missingOverrides = new Dictionary<IpcMessageType, string>
                {
                    [IpcMessageType.ApplyTier] = "enterprise_pack"
                };
                Assert.False(pipeServer.IsLicenseAuthorizedForMessage(IpcMessageType.ApplyTier, missingOverrides, out string missingDeny));
                Assert.Contains("ENTITLEMENT_REQUIRED:enterprise_pack", missingDeny);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task CustomerSelfServiceHwidReset_RequiresConfirmation_HandlesCooldownAndNetworkFailures_AndAllowsCleanReActivation()
        {
            Assert.Null(typeof(PwfAuthSdkSession).GetMethod("RequestHardwareResetAsync"));
            Assert.NotNull(typeof(PwfAuthSdkSession).GetMethod("ResetHardwareIdAsync"));

            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                DateTimeOffset expectedNextReset = DateTimeOffset.UtcNow.AddHours(720);
                int resetAttempt = 0;
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogin = _ => resetAttempt == 0
                        ? new PwfSdkCallOutcome
                        {
                            IsResponseReturned = true,
                            Reply = new PwfParsedReply { Success = false, ErrorCode = PwfErrorCodes.HwidMismatch, Message = "Bound to old PC." }
                        }
                        : new PwfSdkCallOutcome
                        {
                            IsResponseReturned = true,
                            Reply = new PwfParsedReply { Success = true, SupportId = "48271935", SessionId = "sess-new-pc" }
                        },
                    OnResetHardwareId = (key, reason) =>
                    {
                        resetAttempt++;
                        if (resetAttempt == 1)
                        {
                            return new PwfSdkCallOutcome
                            {
                                IsResponseReturned = true,
                                Reply = new PwfParsedReply
                                {
                                    Success = false,
                                    ErrorCode = PwfErrorCodes.RateLimited,
                                    Message = "Wait 719 hours before resetting again.",
                                    NextResetAtUtc = expectedNextReset
                                }
                            };
                        }
                        if (resetAttempt == 2)
                        {
                            return new PwfSdkCallOutcome
                            {
                                ExceptionKind = PwfSdkExceptionKind.Network,
                                ExceptionMessage = "Timed out contacting PWF Auth."
                            };
                        }
                        return new PwfSdkCallOutcome
                        {
                            IsResponseReturned = true,
                            Reply = new PwfParsedReply
                            {
                                Success = true,
                                Message = "Hardware binding cleared.",
                                NextResetAtUtc = expectedNextReset
                            }
                        };
                    }
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var services = new ServiceCollection().AddSingleton<ILicensingService>(svc).BuildServiceProvider();
                var pipeServer = new NamedPipeServer(NullLogger<NamedPipeServer>.Instance, services, new ConfigurationBuilder().Build());

                const string key = "ERRV4-SELF1-11111-22222-33333";

                // 1. Activate fails with HWID mismatch on new PC
                LicenseOperationResult mismatch = await svc.ActivateAsync(key);
                Assert.False(mismatch.Success);
                Assert.Equal(LicenseActivationStatus.HwidMismatch, mismatch.Status);

                // 2. Unconfirmed reset via NamedPipeServer is rejected without calling SDK
                IpcResponse unconfirmedIpc = await pipeServer.RouteAsync(
                    new IpcMessage
                    {
                        Type = IpcMessageType.ResetLicenseDevice,
                        Payload = System.Text.Json.JsonSerializer.Serialize(new LicenseDeviceResetRequest { LicenseKey = key, Confirmed = false })
                    },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: false,
                    callerAuthenticated: true);
                Assert.True(unconfirmedIpc.Success);
                var unconfirmedRes = System.Text.Json.JsonSerializer.Deserialize<LicenseOperationResult>(unconfirmedIpc.Data!);
                Assert.NotNull(unconfirmedRes);
                Assert.False(unconfirmedRes!.Success);
                Assert.Equal(0, fakeSession.ResetHardwareIdCalls);

                // 3. Cooldown error from PWF Auth maps to ResetCooldown and preserves NextResetAtUtc
                LicenseOperationResult cooldownRes = await svc.ResetDeviceAsync(key, "New PC", confirmed: true);
                Assert.False(cooldownRes.Success);
                Assert.Equal(LicenseActivationStatus.ResetCooldown, cooldownRes.Status);
                Assert.Contains("719", cooldownRes.Message);
                Assert.Equal(expectedNextReset, cooldownRes.Snapshot.NextResetAtUtc);

                // 4. Network error never reports success
                LicenseOperationResult netRes = await svc.ResetDeviceAsync(key, "New PC", confirmed: true);
                Assert.False(netRes.Success);
                Assert.Equal(LicenseActivationStatus.NetworkError, netRes.Status);

                // 5. Confirmed IPC reset succeeds via PwfClient.ResetHardwareIdAsync (non-admin interactive user)
                IpcResponse okIpc = await pipeServer.RouteAsync(
                    new IpcMessage
                    {
                        Type = IpcMessageType.ResetLicenseDevice,
                        Payload = System.Text.Json.JsonSerializer.Serialize(new LicenseDeviceResetRequest { LicenseKey = key, Reason = "Switched PC", Confirmed = true })
                    },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: false,
                    callerAuthenticated: true);
                Assert.True(okIpc.Success);
                var okRes = System.Text.Json.JsonSerializer.Deserialize<LicenseOperationResult>(okIpc.Data!);
                Assert.NotNull(okRes);
                Assert.True(okRes!.Success);
                Assert.Equal(LicenseActivationStatus.Unactivated, okRes.Status);
                Assert.False(svc.CurrentState.IsLicensed);
                Assert.Equal(3, fakeSession.ResetHardwareIdCalls);

                // 6. Normal LoginAsync activates cleanly on the new PC after reset
                LicenseOperationResult activated = await svc.ActivateAsync(key);
                Assert.True(activated.Success);
                Assert.True(svc.CurrentState.IsLicensed);
                Assert.Equal("48271935", svc.CurrentState.SupportId);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task AdminReset_SessionEndedRevokesOldSessionImmediately()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var fakeSession = new FakePwfSdkSession();
                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var services = new ServiceCollection().AddSingleton<ILicensingService>(svc).BuildServiceProvider();
                var pipeServer = new NamedPipeServer(NullLogger<NamedPipeServer>.Instance, services, new ConfigurationBuilder().Build());

                Assert.True((await svc.ActivateAsync("ERRV4-ADM01-11111-22222-33333")).Success);

                // SessionEnded HWID_RESET immediately locks UI and IPC access
                fakeSession.RaiseSessionEnded(PwfErrorCodes.HwidReset, "Admin reset hardware binding.");
                Assert.False(svc.CurrentState.IsLicensed);
                Assert.Equal(LicenseActivationStatus.HwidMismatch, svc.CurrentState.Status);

                IpcResponse denied = await pipeServer.RouteAsync(
                    new IpcMessage { Type = IpcMessageType.ExecuteOneClick },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: true,
                    callerAuthenticated: true);
                Assert.False(denied.Success);
                Assert.Contains("LICENSE_REQUIRED", denied.ErrorMessage ?? string.Empty);

                // Reactivation works cleanly through LoginAsync
                Assert.True((await svc.ActivateAsync("ERRV4-ADM01-11111-22222-33333")).Success);
                Assert.True(svc.CurrentState.IsLicensed);
                Assert.Equal(2, fakeSession.LoginCalls);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task DeactivateLocal_LocksImmediately_InvokesRemoteLogout_PreservesHwid_AndAllowsReactivation()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var logoutGate = new TaskCompletionSource<PwfLogoutOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                var fakeSession = new FakePwfSdkSession
                {
                    OnLogout = _ => logoutGate.Task
                };

                using var svc = new PwfLicensingService(store, _ => fakeSession, ValidTestAppSecret);
                var services = new ServiceCollection().AddSingleton<ILicensingService>(svc).BuildServiceProvider();
                var pipeServer = new NamedPipeServer(NullLogger<NamedPipeServer>.Instance, services, new ConfigurationBuilder().Build());

                Assert.True((await svc.ActivateAsync("ERRV4-DEACT-11111-22222-33333", rememberKey: true)).Success);
                Assert.True(svc.CurrentState.IsLicensed);
                int stopsBeforeLogout = fakeSession.StopHeartbeatCalls;

                // Start deactivation: local access & heartbeats MUST lock IMMEDIATELY before LogoutAsync completes
                Task<LicenseOperationResult> pendingLogout = svc.DeactivateLocalAsync();

                Assert.False(svc.CurrentState.IsLicensed);
                Assert.False(svc.CurrentState.HeartbeatActive);
                Assert.True(fakeSession.StopHeartbeatCalls > stopsBeforeLogout);

                IpcResponse lockedDuringLogout = await pipeServer.RouteAsync(
                    new IpcMessage { Type = IpcMessageType.ExecuteOneClick },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: true,
                    callerAuthenticated: true);
                Assert.False(lockedDuringLogout.Success);

                // Duplicate concurrent logout call coalesces onto single in-flight operation
                Task<LicenseOperationResult> dupLogout = svc.DeactivateLocalAsync();

                // Stale heartbeat or addon events while deactivated MUST NOT restore authorization
                fakeSession.RaiseAddonsChanged();
                fakeSession.RaiseSessionEnded(PwfErrorCodes.NetworkLost, "Late heartbeat", isNetworkFailure: true);
                Assert.False(svc.CurrentState.IsLicensed);

                logoutGate.SetResult(new PwfLogoutOutcome { Success = true, Message = "Remote session ended." });
                LicenseOperationResult res1 = await pendingLogout;
                LicenseOperationResult res2 = await dupLogout;

                Assert.True(res1.Success);
                Assert.Same(res1, res2);
                Assert.Equal(1, fakeSession.LogoutCalls);
                Assert.False(svc.CurrentState.IsLicensed);
                Assert.Equal(LicenseActivationStatus.Unactivated, svc.CurrentState.Status);
                Assert.Null(svc.CurrentState.SessionId);
                Assert.Empty(svc.CurrentState.Entitlements);
                Assert.False(store.HasSavedKey());
                Assert.False(store.IsPendingRemoteLogout());
                Assert.NotNull(svc.CurrentState.DeviceName);

                // Reactivation works cleanly through normal LoginAsync
                Assert.True((await svc.ActivateAsync("ERRV4-DEACT-11111-22222-33333")).Success);
                Assert.True(svc.CurrentState.IsLicensed);
                Assert.Equal(2, fakeSession.LoginCalls);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task DeactivateLocal_WhenRemoteLogoutFails_NeverReportsSuccess_RetainsReconciliationAcrossRestart_AndBlocksRaceConditions()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);
                var offlineSession = new FakePwfSdkSession
                {
                    OnLogout = _ => Task.FromResult(new PwfLogoutOutcome
                    {
                        Success = false,
                        IsNetworkOrServerError = true,
                        ErrorCode = "NETWORK",
                        Message = "Server unreachable"
                    })
                };

                using (var svc = new PwfLicensingService(store, _ => offlineSession, ValidTestAppSecret))
                {
                    Assert.True((await svc.ActivateAsync("ERRV4-OFFLN-11111-22222-33333", rememberKey: false)).Success);

                    LicenseOperationResult logoutRes = await svc.DeactivateLocalAsync();
                    Assert.False(logoutRes.Success);
                    Assert.Equal(LicenseActivationStatus.NetworkError, logoutRes.Status);
                    Assert.False(svc.CurrentState.IsLicensed);
                    Assert.Null(svc.CurrentState.SessionId);
                    Assert.False(store.HasSavedKey());
                    Assert.True(store.IsPendingRemoteLogout());
                    Assert.Contains("remote session logout failed", logoutRes.Message, StringComparison.OrdinalIgnoreCase);

                    // Late addon/heartbeat events cannot restore access
                    offlineSession.RaiseAddonsChanged();
                    Assert.False(svc.CurrentState.IsLicensed);
                }

                // Simulate app restart once connectivity recovers: InitializeAsync MUST NOT unlock auto-login,
                // MUST reconcile remote logout cleanly via session login + logout, and clear pending state.
                var onlineReconcileSession = new FakePwfSdkSession();
                using (var restartedSvc = new PwfLicensingService(new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser), _ => onlineReconcileSession, ValidTestAppSecret))
                {
                    LicenseOperationResult initRes = await restartedSvc.InitializeAsync();
                    Assert.False(initRes.Success);
                    Assert.False(restartedSvc.CurrentState.IsLicensed);
                    Assert.Equal(LicenseActivationStatus.Unactivated, restartedSvc.CurrentState.Status);
                    Assert.Equal(1, onlineReconcileSession.LoginCalls);
                    Assert.Equal(1, onlineReconcileSession.LogoutCalls);
                    Assert.False(store.IsPendingRemoteLogout());
                    Assert.False(store.HasSavedKey());

                    // Explicit re-activation uses normal LoginAsync
                    LicenseOperationResult reactivate = await restartedSvc.ActivateAsync("ERRV4-OFFLN-11111-22222-33333");
                    Assert.True(reactivate.Success);
                    Assert.True(restartedSvc.CurrentState.IsLicensed);
                    Assert.Equal(2, onlineReconcileSession.LoginCalls);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task SavedActivation_StartsAsValidatingBeforeInitialize_RetriesViaUseSavedKey_AndSupportsActiveReset()
        {
            string tempDir = CreateTempLicenseDir();
            try
            {
                const string key = "ERRV4-PERS1-11111-22222-33333";
                var store = new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser);

                // 1. Fresh install has no saved key -> starts Unactivated
                var freshSession = new FakePwfSdkSession();
                using (var freshSvc = new PwfLicensingService(store, _ => freshSession, ValidTestAppSecret))
                {
                    Assert.False(freshSvc.CurrentState.HasSavedKey);
                    Assert.Equal(LicenseActivationStatus.Unactivated, freshSvc.CurrentState.Status);

                    // Unactivated empty-key reset must fail closed
                    var emptyReset = await freshSvc.ResetDeviceAsync("", "Missing", confirmed: true);
                    Assert.False(emptyReset.Success);
                    Assert.Equal(LicenseActivationStatus.InvalidKey, emptyReset.Status);

                    // Invalid activation does NOT mark customer as activated
                    freshSession.OnLogin = _ => new PwfSdkCallOutcome
                    {
                        IsResponseReturned = true,
                        Reply = new PwfParsedReply { Success = false, ErrorCode = "INVALID_KEY", Message = "Invalid license key." }
                    };
                    var badAct = await freshSvc.ActivateAsync("ERRV4-BADKY-00000-00000", rememberKey: true);
                    Assert.False(badAct.Success);
                    Assert.False(store.HasSavedKey());

                    // Valid first activation persists key
                    freshSession.OnLogin = null;
                    var goodAct = await freshSvc.ActivateAsync(key, rememberKey: true);
                    Assert.True(goodAct.Success);
                    Assert.True(store.HasSavedKey());
                }

                // 2. Restart when boot network transiently fails -> constructor starts in Validating (never Unactivated),
                // then IPC ActivateLicense(useSavedKey=true) retries saved DPAPI key and unlocks cleanly
                int attempt = 0;
                var restartSession = new FakePwfSdkSession
                {
                    OnLogin = _ =>
                    {
                        attempt++;
                        if (attempt == 1)
                        {
                            return new PwfSdkCallOutcome
                            {
                                ExceptionKind = PwfSdkExceptionKind.Network,
                                ExceptionMessage = "Boot network not ready yet."
                            };
                        }
                        return new PwfSdkCallOutcome
                        {
                            IsResponseReturned = true,
                            Reply = new PwfParsedReply { Success = true, SupportId = "SUP-RESTORED", SessionId = "sess-restored" }
                        };
                    }
                };

                using var restartedSvc = new PwfLicensingService(new DpapiLicenseStore(tempDir, DataProtectionScope.CurrentUser), _ => restartSession, ValidTestAppSecret);
                Assert.True(restartedSvc.CurrentState.HasSavedKey);
                Assert.Equal(LicenseActivationStatus.Validating, restartedSvc.CurrentState.Status);

                var services = new ServiceCollection().AddSingleton<ILicensingService>(restartedSvc).BuildServiceProvider();
                var pipeServer = new NamedPipeServer(NullLogger<NamedPipeServer>.Instance, services, new ConfigurationBuilder().Build());

                var bootFail = await restartedSvc.InitializeAsync();
                Assert.False(bootFail.Success);
                Assert.Equal(LicenseActivationStatus.NetworkError, bootFail.Status);
                Assert.True(restartedSvc.CurrentState.HasSavedKey);

                IpcResponse retryIpc = await pipeServer.RouteAsync(
                    new IpcMessage
                    {
                        Type = IpcMessageType.ActivateLicense,
                        Payload = System.Text.Json.JsonSerializer.Serialize(new LicenseActivationRequest { LicenseKey = "", RememberKey = true, UseSavedKey = true })
                    },
                    _ => { },
                    CancellationToken.None,
                    isClientAdmin: false,
                    callerAuthenticated: true);
                Assert.True(retryIpc.Success);
                var retryRes = System.Text.Json.JsonSerializer.Deserialize<LicenseOperationResult>(retryIpc.Data!);
                Assert.NotNull(retryRes);
                Assert.True(retryRes!.Success);
                Assert.Equal(LicenseActivationStatus.Active, restartedSvc.CurrentState.Status);

                // 3. Active user can confirm HWID reset via saved key without retyping key
                var resetRes = await restartedSvc.ResetDeviceAsync("", "Transfer PC", confirmed: true);
                Assert.True(resetRes.Success);
                Assert.Equal(1, restartSession.ResetHardwareIdCalls);
                Assert.Equal(LicenseActivationStatus.Unactivated, restartedSvc.CurrentState.Status);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
