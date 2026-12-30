#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.Core.Implementations.Updates;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.IPC.Security;
using BiosOptimizer.Safety;
using PWFAuth;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class AutoUpdateServiceTests : IDisposable
    {
        private sealed class TestReleaseIntegrityVerifier : IReleaseIntegrityVerifier
        {
            public ReleaseIntegrityCheckOutcome VerifyReleaseDirectory(string directoryPath)
            {
                var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(directoryPath, enforceManifestOverride: true);
                return new ReleaseIntegrityCheckOutcome(
                    report.IsIntegrityVerified && report.IsCryptographicallyVerified,
                    report.Status == ReleaseIntegrityStatus.ManifestSignatureInvalid,
                    report.VerifiedFileCount,
                    report.DiagnosticSummary);
            }
        }

        private static readonly IReleaseIntegrityVerifier TestRsaVerifier = new TestReleaseIntegrityVerifier();

        private readonly string _tempRoot;

        public AutoUpdateServiceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "eo_update_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        private sealed class FakeHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

            public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_handler(request));
        }

        private static string Sha256Hex(byte[] bytes)
            => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        private sealed class FakeVerifierForTests : IReleaseIntegrityVerifier
        {
            public bool AllowVerified { get; set; } = true;

            public ReleaseIntegrityCheckOutcome VerifyReleaseDirectory(string directoryPath)
            {
                if (!AllowVerified)
                {
                    return new ReleaseIntegrityCheckOutcome(false, true, 0, "Simulated RSA verification failure.");
                }
                int count = Directory.Exists(directoryPath)
                    ? Directory.GetFiles(directoryPath, "*", SearchOption.AllDirectories).Length
                    : 0;
                return new ReleaseIntegrityCheckOutcome(true, false, count, $"Verified {count} files (test RSA signer).");
            }
        }

        private static byte[] CreateUniversalZip(
            string version,
            byte[] exeBytes,
            byte[]? extraHtmlBytes = null,
            string? rootRoleOverride = null)
        {
            string role = rootRoleOverride ?? "UnifiedInstall";
            using var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string path, byte[] data)
                {
                    var e = z.CreateEntry(path);
                    using var s = e.Open();
                    s.Write(data, 0, data.Length);
                }

                Add("ERROR OPTIMIZER V4.exe", exeBytes);
                if (extraHtmlBytes != null)
                {
                    Add("frontend/index.html", extraHtmlBytes);
                }

                string unifiedManifest = JsonSerializer.Serialize(new ReleaseIntegrityManifest
                {
                    Product = "ERROR OPTIMIZER V4",
                    Version = version,
                    GeneratedUtc = DateTimeOffset.UtcNow.ToString("o"),
                    RootRole = role,
                    Files = new List<ReleaseIntegrityEntry>
                    {
                        new() { RelativePath = "ERROR OPTIMIZER V4.exe", Sha256 = Sha256Hex(exeBytes), Size = exeBytes.Length, Required = true }
                    }
                });
                Add("release_integrity.json", Encoding.UTF8.GetBytes(unifiedManifest));
                Add("release_integrity.sig", new byte[] { 1, 2, 3, 4 });

                string stManifest = JsonSerializer.Serialize(new ReleaseIntegrityManifest
                {
                    Product = "ERROR OPTIMIZER V4",
                    Version = version,
                    GeneratedUtc = DateTimeOffset.UtcNow.ToString("o"),
                    RootRole = "Standalone",
                    Files = new List<ReleaseIntegrityEntry>
                    {
                        new() { RelativePath = "ERROR OPTIMIZER V4 Standalone.exe", Sha256 = Sha256Hex(exeBytes), Size = exeBytes.Length, Required = true }
                    }
                });
                Add("standalone/release_integrity.json", Encoding.UTF8.GetBytes(stManifest));
                Add("standalone/release_integrity.sig", new byte[] { 1, 2, 3, 4 });
            }
            return ms.ToArray();
        }

        [Fact]
        public async Task CheckForUpdates_ReportsUpToDate_WhenPwfAuthReturnsNoNewerRelease()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = true,
                    UpdateAvailable = false,
                    Message = "Up to date"
                }
            };
            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "uptodate_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-UPTODATE-11111", rememberKey: false)).Success);

            using var svc = new AutoUpdateService(
                licensingService: lic,
                updatesDirectoryOverride: _tempRoot,
                installedVersionOverride: "4.0.0.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var res = await svc.CheckForUpdatesAsync();

            Assert.True(res.Success);
            Assert.False(res.Snapshot.UpdateAvailable);
            Assert.Equal(UpdateStatePhase.UpToDate, res.Snapshot.Phase);
            // Must probe each channel at most once (never duplicate "0.0.0" traffic)
            Assert.Equal(3, fakeSdk.RecordedCalls.Count);
            Assert.DoesNotContain(fakeSdk.RecordedCalls, c => c.Version == "0.0.0");
        }

        [Fact]
        public async Task OptionalUpdate_CanBeSkipped_AndMandatoryCannotBeSkipped()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            bool isMandatory = false;
            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, ch) => ch == "stable"
                    ? new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload
                        {
                            Version = "4.0.1.0",
                            Channel = "stable",
                            IsMandatory = isMandatory,
                            Changelog = "Important release",
                            DownloadUrl = "https://cdn.pwfauth.com/v401.zip",
                            Sha256 = new string('a', 64),
                            PackageSizeBytes = 1024
                        }
                    }
                    : new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false }
            };
            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "skip_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-SKIP-11111", rememberKey: false)).Success);

            using var svc = new AutoUpdateService(
                licensingService: lic,
                updatesDirectoryOverride: _tempRoot,
                installedVersionOverride: "4.0.0.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var checkOptional = await svc.CheckForUpdatesAsync();
            Assert.True(checkOptional.Success);
            Assert.True(checkOptional.Snapshot.UpdateAvailable);
            Assert.False(checkOptional.Snapshot.IsSkipped);

            var skipRes = await svc.SkipVersionAsync("4.0.1.0");
            Assert.True(skipRes.Success);
            Assert.True(skipRes.Snapshot.IsSkipped);
            Assert.Equal("4.0.1.0", skipRes.Snapshot.SkippedVersion);

            // Mandatory updates ignore skipped state and reject SkipVersionAsync
            isMandatory = true;
            var checkCritical = await svc.CheckForUpdatesAsync();
            Assert.True(checkCritical.Success);
            Assert.True(checkCritical.Snapshot.UpdateAvailable);
            Assert.False(checkCritical.Snapshot.IsSkipped);

            var skipCritical = await svc.SkipVersionAsync("4.0.1.0");
            Assert.False(skipCritical.Success);
        }

        [Fact]
        public async Task CheckForUpdates_FailsClosed_OnOfflineServer_AndInvalidPwfPayloads()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

            // 1. Offline / network failure
            var offlineSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = false,
                    Success = false,
                    Message = "Connection refused"
                }
            };
            using var offlineLic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "off_lic"), DataProtectionScope.CurrentUser),
                _ => offlineSdk,
                testSecret);
            Assert.True((await offlineLic.ActivateAsync("KEY-OFF-11111", rememberKey: false)).Success);

            using var offlineSvc = new AutoUpdateService(
                licensingService: offlineLic,
                updatesDirectoryOverride: Path.Combine(_tempRoot, "offline"),
                installedVersionOverride: "4.0.0.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var offlineRes = await offlineSvc.CheckForUpdatesAsync();
            Assert.False(offlineRes.Success);
            Assert.Equal(UpdateStatePhase.Failed, offlineRes.Snapshot.Phase);

            // 2. Non-HTTPS download URL rejected
            offlineSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.0.1.0",
                    Channel = "stable",
                    DownloadUrl = "http://insecure.example.com/app.zip",
                    Sha256 = new string('a', 64),
                    PackageSizeBytes = 1024
                }
            };
            var badUrlRes = await offlineSvc.CheckForUpdatesAsync();
            Assert.False(badUrlRes.Success);
            Assert.Contains("HTTPS", badUrlRes.Message, StringComparison.OrdinalIgnoreCase);

            // 3. Invalid SHA-256 digest rejected
            offlineSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.0.1.0",
                    Channel = "stable",
                    DownloadUrl = "https://cdn.pwfauth.com/app.zip",
                    Sha256 = "not-a-valid-sha256",
                    PackageSizeBytes = 1024
                }
            };
            var badHashRes = await offlineSvc.CheckForUpdatesAsync();
            Assert.False(badHashRes.Success);
            Assert.Contains("SHA-256", badHashRes.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task DownloadUpdate_RejectsSizeMismatch_Sha256Mismatch_AndUnsignedZipPackage()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            byte[] validZip = CreateUniversalZip("4.0.1.0", Encoding.UTF8.GetBytes("real-signed-binary-content"));
            string expectedHash = Sha256Hex(validZip);
            byte[] servedBytes = validZip[..10];

            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, ch) => ch == "stable"
                    ? new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload
                        {
                            Version = "4.0.1.0",
                            Channel = "stable",
                            DownloadUrl = "https://cdn.pwfauth.com/pkg.zip",
                            Sha256 = expectedHash,
                            PackageSizeBytes = validZip.Length
                        }
                    }
                    : new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false }
            };
            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "dl_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-DL-11111", rememberKey: false)).Success);

            var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(servedBytes)
            });

            var verifier = new FakeVerifierForTests { AllowVerified = true };
            using var svc = new AutoUpdateService(
                licensingService: lic,
                integrityVerifier: verifier,
                updatesDirectoryOverride: Path.Combine(_tempRoot, "dl"),
                installedVersionOverride: "4.0.0.0",
                distributionOverride: UpdateDistributionKind.Standalone,
                httpHandlerOverride: handler);

            Assert.True((await svc.CheckForUpdatesAsync()).Success);

            // 1. Interrupted / truncated stream -> SIZE_MISMATCH
            servedBytes = validZip[..10];
            var truncatedRes = await svc.DownloadUpdateAsync();
            Assert.False(truncatedRes.Success);
            Assert.Equal("SIZE_MISMATCH", truncatedRes.Snapshot.VerificationStatus);
            Assert.Null(truncatedRes.Snapshot.StagedPackagePath);

            // 2. Wrong SHA-256 -> SHA256_MISMATCH
            servedBytes = new byte[validZip.Length];
            Array.Fill(servedBytes, (byte)'X');
            var mismatchRes = await svc.DownloadUpdateAsync();
            Assert.False(mismatchRes.Success);
            Assert.Equal("SHA256_MISMATCH", mismatchRes.Snapshot.VerificationStatus);
            Assert.Null(mismatchRes.Snapshot.StagedPackagePath);

            // 3. Matching SHA-256 when RSA signature fails -> SIGNATURE_INVALID
            servedBytes = validZip;
            verifier.AllowVerified = false;
            var badRsaRes = await svc.DownloadUpdateAsync();
            Assert.False(badRsaRes.Success);
            Assert.Equal("SIGNATURE_INVALID", badRsaRes.Snapshot.VerificationStatus);
            Assert.Null(badRsaRes.Snapshot.StagedPackagePath);

            // 4. Valid RSA signature & SHA-256 -> Verified
            verifier.AllowVerified = true;
            var okRes = await svc.DownloadUpdateAsync();
            Assert.True(okRes.Success, okRes.Message);
            Assert.Equal("Verified", okRes.Snapshot.VerificationStatus);
            Assert.Equal(UpdateStatePhase.Verified, okRes.Snapshot.Phase);
            Assert.True(Directory.Exists(okRes.Snapshot.StagedPackagePath));
        }

        [Fact]
        public void UpdateInstallerRunner_StandaloneAndSetupInstall_RollbackOnFailure_AndPreserveSettingsAndDpapiLicense()
        {
            string appDir = Path.Combine(_tempRoot, "app");
            string dataDir = Path.Combine(_tempRoot, "programdata");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(Path.Combine(dataDir, "licensing"));
            string targetExe = Path.Combine(appDir, "ERROR OPTIMIZER V4.exe");
            string settingsPath = Path.Combine(dataDir, "settings.json");
            string licensePath = Path.Combine(dataDir, "licensing", "license.dat");
            string stateFile = Path.Combine(_tempRoot, "updates", "update_state.json");
            string backupDir = Path.Combine(_tempRoot, "updates", "backup");

            File.WriteAllText(targetExe, "OLD-BINARY-V4.0.0");
            File.WriteAllText(settingsPath, "{\"startWithWindows\":true}");
            File.WriteAllText(licensePath, "ENCRYPTED-DPAPI-BLOB");

            string newPkg = Path.Combine(_tempRoot, "staging", "NEW-V4.0.1.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(newPkg)!);
            File.WriteAllText(newPkg, "NEW-BINARY-V4.0.1");

            // 1. Standalone successful update + verify
            var okReq = new UpdateApplyRequest
            {
                ParentPid = 0,
                DistributionKind = UpdateDistributionKind.Standalone,
                TargetExePath = targetExe,
                TargetInstallDir = appDir,
                PackagePath = newPkg,
                BackupDir = Path.Combine(backupDir, "ok"),
                ExpectedVersion = "4.0.1.0",
                StateFilePath = stateFile,
            };
            var okOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                okReq,
                startupVerifierOverride: (_, _) => true);

            Assert.True(okOutcome.Succeeded);
            Assert.False(okOutcome.RolledBack);
            Assert.Equal("NEW-BINARY-V4.0.1", File.ReadAllText(targetExe));
            Assert.Equal("{\"startWithWindows\":true}", File.ReadAllText(settingsPath));
            Assert.Equal("ENCRYPTED-DPAPI-BLOB", File.ReadAllText(licensePath));

            // 2. Startup verification failure after replacement -> automatic rollback to NEW-BINARY-V4.0.1
            string badPkg = Path.Combine(_tempRoot, "staging", "BROKEN-V4.0.2.exe");
            File.WriteAllText(badPkg, "BROKEN-BINARY-V4.0.2");
            var rollbackReq = new UpdateApplyRequest
            {
                ParentPid = 0,
                DistributionKind = UpdateDistributionKind.Standalone,
                TargetExePath = targetExe,
                TargetInstallDir = appDir,
                PackagePath = badPkg,
                BackupDir = Path.Combine(backupDir, "rollback"),
                ExpectedVersion = "4.0.2.0",
                StateFilePath = stateFile,
            };
            var rollbackOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                rollbackReq,
                startupVerifierOverride: (_, _) => false);

            Assert.False(rollbackOutcome.Succeeded);
            Assert.True(rollbackOutcome.RolledBack);
            Assert.Equal("NEW-BINARY-V4.0.1", File.ReadAllText(targetExe));
            Assert.True(UpdateInstallerRunner.LoadState(stateFile).RollbackOccurred);
            Assert.Equal("{\"startWithWindows\":true}", File.ReadAllText(settingsPath));
            Assert.Equal("ENCRYPTED-DPAPI-BLOB", File.ReadAllText(licensePath));

            // 3. InstalledSetup install failure -> preserves original binary and reports rolled back
            string setupPkg = Path.Combine(_tempRoot, "staging", "Setup_V4.0.2.exe");
            File.WriteAllText(setupPkg, "FAKE-SETUP");
            var setupFailReq = new UpdateApplyRequest
            {
                ParentPid = 0,
                DistributionKind = UpdateDistributionKind.InstalledSetup,
                TargetExePath = targetExe,
                TargetInstallDir = appDir,
                PackagePath = setupPkg,
                BackupDir = Path.Combine(backupDir, "setupfail"),
                ExpectedVersion = "4.0.2.0",
                StateFilePath = stateFile,
            };
            var setupFailOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                setupFailReq,
                installExecutorOverride: _ => false,
                startupVerifierOverride: (_, _) => true);

            Assert.False(setupFailOutcome.Succeeded);
            Assert.True(setupFailOutcome.RolledBack);
            Assert.Equal("NEW-BINARY-V4.0.1", File.ReadAllText(targetExe));
            Assert.Equal("{\"startWithWindows\":true}", File.ReadAllText(settingsPath));
            Assert.Equal("ENCRYPTED-DPAPI-BLOB", File.ReadAllText(licensePath));
        }

        private sealed class FakeLicensingSessionForUpdates : IPwfAuthSdkSession
        {
            public bool IsSignedIn { get; set; } = true;
            public string? SessionId { get; set; } = "sess-upd";
            public string? SupportId { get; set; } = "sup-upd";
            public int HeartbeatIntervalSeconds { get; set; } = 30;
            public string? LastChannelPassed { get; private set; }
            public string? LastVersionPassed { get; private set; }
            public List<(string Version, string Channel)> RecordedCalls { get; } = new();
            public Func<string, string, PwfUpdateCheckOutcome>? OnCheckUpdate { get; set; }

#pragma warning disable CS0067
            public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
#pragma warning restore CS0067

            public Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default)
            {
                IsSignedIn = true;
                return Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = new PwfParsedReply { Success = true, SupportId = "sup-upd", SessionId = "sess-upd", HeartbeatIntervalSeconds = 30 }
                });
            }

            public Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default)
            {
                LastVersionPassed = currentVersion;
                LastChannelPassed = channel;
                RecordedCalls.Add((currentVersion, channel));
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

            public void StartHeartbeat() { }
            public void StopHeartbeat() { }
            public Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default)
            {
                IsSignedIn = false;
                return Task.FromResult(new PwfLogoutOutcome { Success = true, Message = "Signed out." });
            }
            public void Dispose() { }
        }

        [Fact]
        public async Task PwfAuthProvider_UsesAuthenticatedSession_StableChannel_NoCustomManifestNeeded()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string licDir = Path.Combine(_tempRoot, "lic");
            string updDir = Path.Combine(_tempRoot, "pwf_upd");
            var fakeSdk = new FakeLicensingSessionForUpdates();
            using var licSvc = new PwfLicensingService(new DpapiLicenseStore(licDir, DataProtectionScope.CurrentUser), _ => fakeSdk, testSecret);

            using var svc = new AutoUpdateService(
                licensingService: licSvc,
                updatesDirectoryOverride: updDir,
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            Assert.Equal("PWFAuth", svc.CurrentState.ProviderName);
            Assert.True(svc.CurrentState.Configured);
            Assert.Null(svc.CurrentState.ManifestUrl);

            // 1. Unauthenticated license session fails closed when checking PWF Auth updates
            var unauth = await svc.CheckForUpdatesAsync();
            Assert.False(unauth.Success);
            Assert.Contains("license session", unauth.Message, StringComparison.OrdinalIgnoreCase);

            // Activate valid session
            Assert.True((await licSvc.ActivateAsync("ERRV4-VALID-11111-22222-33333", rememberKey: false)).Success);

            // 2. No update available from PWF Auth stable channel
            var noUpd = await svc.CheckForUpdatesAsync();
            Assert.True(noUpd.Success);
            Assert.False(noUpd.Snapshot.UpdateAvailable);
            Assert.Equal(UpdateStatePhase.UpToDate, noUpd.Snapshot.Phase);
            Assert.Equal("4.2.0", fakeSdk.RecordedCalls[0].Version);
            Assert.Equal("stable", fakeSdk.RecordedCalls[0].Channel);

            // 3. PWF Auth mandatory update returned -> mapped to CriticalSecurity & non-skippable
            fakeSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.3.0",
                    Channel = "stable",
                    Changelog = "- Critical fix",
                    IsMandatory = true,
                    DownloadUrl = "https://cdn.pwfauth.com/releases/eo_4.3.0.zip",
                    Sha256 = new string('b', 64),
                    PackageSizeBytes = 1024
                }
            };
            var mandUpd = await svc.CheckForUpdatesAsync();
            Assert.True(mandUpd.Success);
            Assert.True(mandUpd.Snapshot.UpdateAvailable);
            Assert.Equal(UpdateClassification.CriticalSecurity, mandUpd.Snapshot.Classification);
            Assert.Equal("- Critical fix", mandUpd.Snapshot.Changelog);
            Assert.False((await svc.SkipVersionAsync("4.3.0")).Success);

            // 4. Rate limited response handled cleanly
            fakeSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = false,
                ErrorCode = PwfErrorCodes.RateLimited,
                HttpStatusCode = 429,
                Message = "Too many requests"
            };
            var rateRes = await svc.CheckForUpdatesAsync();
            Assert.False(rateRes.Success);
            Assert.Contains("rate limit", rateRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(licSvc.CurrentState.IsLicensed);

            // 5. Session expired response ends active licensing session cleanly
            fakeSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = false,
                ErrorCode = PwfErrorCodes.SessionExpired,
                Message = "Session expired on server"
            };
            var expRes = await svc.CheckForUpdatesAsync();
            Assert.False(expRes.Success);
            Assert.False(licSvc.CurrentState.IsLicensed);
            Assert.Equal(LicenseActivationStatus.SessionTerminated, licSvc.CurrentState.Status);
        }

        [Fact]
        public async Task PwfAuthZipDownload_FailsClosed_OnSha256Mismatch_MissingOrInvalidRsa_UnsupportedFormat_AndZipSlip()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var fakeSdk = new FakeLicensingSessionForUpdates();
            using var licSvc = new PwfLicensingService(new DpapiLicenseStore(Path.Combine(_tempRoot, "lic_zip"), DataProtectionScope.CurrentUser), _ => fakeSdk, testSecret);
            Assert.True((await licSvc.ActivateAsync("ERRV4-VALID-11111-22222-33333", rememberKey: false)).Success);

            byte[] MakeZipBytes(Action<ZipArchive> populate)
            {
                using var ms = new MemoryStream();
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                    populate(z);
                return ms.ToArray();
            }

            // Test 1: Unsigned / tampered RSA signature ZIP fails closed (RSA_INTEGRITY_FAILED / SIGNATURE_INVALID)
            byte[] badRsaZip = MakeZipBytes(z =>
            {
                var exeEntry = z.CreateEntry("ERROR OPTIMIZER V4 Standalone.exe");
                using (var s = new StreamWriter(exeEntry.Open())) s.Write("FAKE-EXE");
                var manEntry = z.CreateEntry("release_integrity.json");
                using (var s = new StreamWriter(manEntry.Open()))
                    s.Write("{\"Product\":\"ERROR OPTIMIZER V4\",\"RootRole\":\"Standalone\",\"Files\":[{\"RelativePath\":\"ERROR OPTIMIZER V4 Standalone.exe\",\"Sha256\":\"aaaa\",\"Size\":8,\"Required\":true}]}");
                var sigEntry = z.CreateEntry("release_integrity.sig");
                using (var s = sigEntry.Open()) s.Write(new byte[256]);
            });

            byte[] currentServedBytes = badRsaZip;
            var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(currentServedBytes)
            });

            fakeSdk.OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.3.0",
                    Channel = "stable",
                    DownloadUrl = "https://cdn.pwfauth.com/eo_update.zip",
                    Sha256 = Sha256Hex(currentServedBytes),
                    PackageSizeBytes = currentServedBytes.Length
                }
            };

            using var svc = new AutoUpdateService(
                updatesDirectoryOverride: Path.Combine(_tempRoot, "upd_zip"),
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone,
                httpHandlerOverride: handler,
                licensingService: licSvc,
                integrityVerifier: TestRsaVerifier);

            Assert.True((await svc.CheckForUpdatesAsync()).Success);
            var badRsaRes = await svc.DownloadUpdateAsync();
            Assert.False(badRsaRes.Success);
            Assert.Equal(UpdateStatePhase.Failed, badRsaRes.Snapshot.Phase);
            Assert.Equal("SIGNATURE_INVALID", badRsaRes.Snapshot.VerificationStatus);
            Assert.Null(badRsaRes.Snapshot.StagedPackagePath);

            // Test 2: ZipSlip traversal entry rejected cleanly
            byte[] zipSlipBytes = MakeZipBytes(z =>
            {
                var evil = z.CreateEntry("../../outside.dll");
                using (var s = new StreamWriter(evil.Open())) s.Write("pwn");
            });
            currentServedBytes = zipSlipBytes;
            Assert.True((await svc.CheckForUpdatesAsync()).Success);
            var slipRes = await svc.DownloadUpdateAsync();
            Assert.False(slipRes.Success);
            Assert.Equal("INVALID_ZIP_PACKAGE", slipRes.Snapshot.VerificationStatus);

            // Test 3: Non-ZIP binary served over PWFAuth fails closed (UNSUPPORTED_PACKAGE_FORMAT)
            currentServedBytes = Encoding.UTF8.GetBytes("MZ_NOT_A_ZIP_BINARY");
            Assert.True((await svc.CheckForUpdatesAsync()).Success);
            var nonZipRes = await svc.DownloadUpdateAsync();
            Assert.False(nonZipRes.Success);
            Assert.Equal("UNSUPPORTED_PACKAGE_FORMAT", nonZipRes.Snapshot.VerificationStatus);
        }

        [Fact]
        public void UpdateInstallerRunner_DirectoryUpdates_WorkForStandaloneAndSetup_AndEnforceRsaWhenRequested()
        {
            string standaloneDir = Path.Combine(_tempRoot, "st_app");
            string setupDir = Path.Combine(_tempRoot, "setup_app");
            string stagedStandalone = Path.Combine(_tempRoot, "staged_st");
            string stagedSetup = Path.Combine(_tempRoot, "staged_setup");
            string stateFile = Path.Combine(_tempRoot, "state.json");
            Directory.CreateDirectory(standaloneDir);
            Directory.CreateDirectory(setupDir);
            Directory.CreateDirectory(Path.Combine(stagedStandalone, "frontend"));
            Directory.CreateDirectory(Path.Combine(stagedSetup, "frontend"));

            string stExe = Path.Combine(standaloneDir, "ERROR OPTIMIZER V4 Standalone.exe");
            File.WriteAllText(stExe, "OLD-ST-EXE");
            File.WriteAllText(Path.Combine(standaloneDir, "unrelated_user_note.txt"), "KEEP-ME");

            File.WriteAllText(Path.Combine(stagedStandalone, "ERROR OPTIMIZER V4 Standalone.exe"), "NEW-ST-EXE");
            File.WriteAllText(Path.Combine(stagedStandalone, "frontend", "index.html"), "<html>v4.3</html>");

            // 1. RequireRsaIntegrity = true with missing signature must fail closed before touching files
            var rsaMissingOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                new UpdateApplyRequest
                {
                    ParentPid = 0,
                    DistributionKind = UpdateDistributionKind.Standalone,
                    TargetExePath = stExe,
                    TargetInstallDir = standaloneDir,
                    PackagePath = stagedStandalone,
                    BackupDir = Path.Combine(_tempRoot, "bak_rsa"),
                    ExpectedVersion = "4.3.0",
                    StateFilePath = stateFile,
                    RequireRsaIntegrity = true
                },
                integrityVerifier: TestRsaVerifier);
            Assert.False(rsaMissingOutcome.Succeeded);
            Assert.Contains("RSA-SHA256", rsaMissingOutcome.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("OLD-ST-EXE", File.ReadAllText(stExe));

            // 2. Standalone verified directory swap updates EXE + assets and preserves unrelated files
            var stOk = UpdateInstallerRunner.ExecuteApplyAndVerify(
                new UpdateApplyRequest
                {
                    ParentPid = 0,
                    DistributionKind = UpdateDistributionKind.Standalone,
                    TargetExePath = stExe,
                    TargetInstallDir = standaloneDir,
                    PackagePath = stagedStandalone,
                    BackupDir = Path.Combine(_tempRoot, "bak_st"),
                    ExpectedVersion = "4.3.0",
                    StateFilePath = stateFile,
                    RequireRsaIntegrity = false
                },
                startupVerifierOverride: (_, _) => true);
            Assert.True(stOk.Succeeded);
            Assert.Equal("NEW-ST-EXE", File.ReadAllText(stExe));
            Assert.Equal("<html>v4.3</html>", File.ReadAllText(Path.Combine(standaloneDir, "frontend", "index.html")));
            Assert.Equal("KEEP-ME", File.ReadAllText(Path.Combine(standaloneDir, "unrelated_user_note.txt")));

            // 3. InstalledSetup directory update & startup-failure rollback
            string setupExe = Path.Combine(setupDir, "ERROR OPTIMIZER V4.exe");
            File.WriteAllText(setupExe, "OLD-SETUP-EXE");
            File.WriteAllText(Path.Combine(setupDir, "unins000.exe"), "UNINSTALLER");
            File.WriteAllText(Path.Combine(stagedSetup, "ERROR OPTIMIZER V4.exe"), "NEW-SETUP-EXE");
            File.WriteAllText(Path.Combine(stagedSetup, "frontend", "index.html"), "<html>v4.3-setup</html>");

            var setupFail = UpdateInstallerRunner.ExecuteApplyAndVerify(
                new UpdateApplyRequest
                {
                    ParentPid = 0,
                    DistributionKind = UpdateDistributionKind.InstalledSetup,
                    TargetExePath = setupExe,
                    TargetInstallDir = setupDir,
                    PackagePath = stagedSetup,
                    BackupDir = Path.Combine(_tempRoot, "bak_setup"),
                    ExpectedVersion = "4.3.0",
                    StateFilePath = stateFile,
                    RequireRsaIntegrity = false
                },
                startupVerifierOverride: (_, _) => false);
            Assert.False(setupFail.Succeeded);
            Assert.True(setupFail.RolledBack);
            Assert.Equal("OLD-SETUP-EXE", File.ReadAllText(setupExe));
            Assert.Equal("UNINSTALLER", File.ReadAllText(Path.Combine(setupDir, "unins000.exe")));
        }

        [Fact]
        public void UpdateIpcOperations_EnforceReadOnlyVsAdminAuthorization()
        {
            Assert.True(IpcAuthorizationPolicy.IsReadOnlyOperation(IpcMessageType.GetUpdateStatus));
            Assert.True(IpcAuthorizationPolicy.IsReadOnlyOperation(IpcMessageType.CheckForUpdates));
            Assert.True(IpcAuthorizationPolicy.IsReadOnlyOperation(IpcMessageType.RefreshPwfEcosystem));
            Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.GetUpdateStatus));
            Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.CheckForUpdates));
            Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.RefreshPwfEcosystem));
            Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.TrackPwfSocialClick));

            Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.DownloadUpdate));
            Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.InstallUpdate));
            Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.SkipUpdateVersion));
            Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(IpcMessageType.SetUpdateChannel));
        }

        [Fact]
        public void PwfResponse_ParseUpdateResponse_ParsesCheckUpdateJsonFields()
        {
            const string json = """
            {
              "success": true,
              "update_available": true,
              "update": {
                "version": "4.3.0",
                "channel": "stable",
                "changelog": "- Faster scan",
                "mandatory": true,
                "download_url": "https://cdn.pwfauth.com/eo.zip",
                "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "size_bytes": 123456,
                "released_at": "2026-12-14T10:00:00Z"
              }
            }
            """;
            var resp = PwfResponse.Parse(json);
            var parsed = PwfAuthSdkSession.ParseUpdateResponse(resp, "stable");

            Assert.True(parsed.Success);
            Assert.True(parsed.UpdateAvailable);
            Assert.NotNull(parsed.Update);
            Assert.Equal("4.3.0", parsed.Update!.Version);
            Assert.Equal("stable", parsed.Update.Channel);
            Assert.Equal("- Faster scan", parsed.Update.Changelog);
            Assert.True(parsed.Update.IsMandatory);
            Assert.Equal("https://cdn.pwfauth.com/eo.zip", parsed.Update.DownloadUrl);
            Assert.Equal(123456L, parsed.Update.PackageSizeBytes);
            Assert.Equal("2026-12-14T10:00:00Z", parsed.Update.ReleaseDateUtc);
        }

        [Fact]
        public async Task PwfAuthUniversalZip_VerifiesAndAppliesForBothStandaloneAndInstalledSetup_WhenSigned()
        {
            string privKeyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ErrorOptimizer_BuildKeys",
                "release_manifest_private.xml");

            if (!File.Exists(privKeyPath))
            {
                // Private key absent in ephemeral CI: prove ApplicationIntegrityGuard still enforces fail-closed RSA signature
                string unverifiedDir = Path.Combine(_tempRoot, "ci_unverified");
                Directory.CreateDirectory(unverifiedDir);
                File.WriteAllText(Path.Combine(unverifiedDir, "ERROR OPTIMIZER V4.exe"), "DUMMY");
                var ciReport = ApplicationIntegrityGuard.VerifyInstallationIntegrity(unverifiedDir, enforceManifestOverride: true);
                Assert.False(ciReport.IsIntegrityVerified);
                Assert.Equal(ReleaseIntegrityStatus.ManifestMissing, ciReport.Status);
                return;
            }

            string privXml = File.ReadAllText(privKeyPath);
            byte[] exeBytes = Encoding.UTF8.GetBytes("SIGNED-EO-V4.3.0-PAYLOAD");
            byte[] htmlBytes = Encoding.UTF8.GetBytes("<html>v4.3.0</html>");

            static byte[] SignJson(byte[] jsonBytes, string rsaPrivXml)
            {
                using var rsa = RSA.Create();
                rsa.FromXmlString(rsaPrivXml);
                return rsa.SignData(jsonBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            string exeSha = Sha256Hex(exeBytes);
            string htmlSha = Sha256Hex(htmlBytes);

            byte[] unifiedManifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ReleaseIntegrityManifest
            {
                Product = "ERROR OPTIMIZER V4",
                Version = "4.3.0",
                GeneratedUtc = DateTimeOffset.UtcNow.ToString("o"),
                RootRole = "UnifiedInstall",
                Files = new List<ReleaseIntegrityEntry>
                {
                    new() { RelativePath = "ERROR OPTIMIZER V4.exe", Sha256 = exeSha, Size = exeBytes.Length, Required = true },
                    new() { RelativePath = "frontend/index.html", Sha256 = htmlSha, Size = htmlBytes.Length, Required = true },
                }
            }));
            byte[] unifiedSigBytes = SignJson(unifiedManifestBytes, privXml);

            byte[] standaloneManifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ReleaseIntegrityManifest
            {
                Product = "ERROR OPTIMIZER V4",
                Version = "4.3.0",
                GeneratedUtc = DateTimeOffset.UtcNow.ToString("o"),
                RootRole = "Standalone",
                Files = new List<ReleaseIntegrityEntry>
                {
                    new() { RelativePath = "ERROR OPTIMIZER V4 Standalone.exe", Sha256 = exeSha, Size = exeBytes.Length, Required = true },
                    new() { RelativePath = "frontend/index.html", Sha256 = htmlSha, Size = htmlBytes.Length, Required = true },
                }
            }));
            byte[] standaloneSigBytes = SignJson(standaloneManifestBytes, privXml);

            byte[] universalZip;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    void AddEntry(string path, byte[] data)
                    {
                        var e = z.CreateEntry(path);
                        using var s = e.Open();
                        s.Write(data, 0, data.Length);
                    }
                    AddEntry("ERROR OPTIMIZER V4.exe", exeBytes);
                    AddEntry("frontend/index.html", htmlBytes);
                    AddEntry("release_integrity.json", unifiedManifestBytes);
                    AddEntry("release_integrity.sig", unifiedSigBytes);
                    AddEntry("standalone/release_integrity.json", standaloneManifestBytes);
                    AddEntry("standalone/release_integrity.sig", standaloneSigBytes);
                }
                universalZip = ms.ToArray();
            }

            foreach (UpdateDistributionKind distKind in new[] { UpdateDistributionKind.Standalone, UpdateDistributionKind.InstalledSetup })
            {
                string caseRoot = Path.Combine(_tempRoot, "signed_" + distKind);
                var fakeSdk = new FakeLicensingSessionForUpdates
                {
                    OnCheckUpdate = (_, _) => new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload
                        {
                            Version = "4.3.0",
                            Channel = "stable",
                            DownloadUrl = "https://cdn.pwfauth.com/ERROR_OPTIMIZER_V4_PWF_UPDATE.zip",
                            Sha256 = Sha256Hex(universalZip),
                            PackageSizeBytes = universalZip.Length
                        }
                    }
                };
                using var licSvc = new PwfLicensingService(new DpapiLicenseStore(Path.Combine(caseRoot, "lic"), DataProtectionScope.CurrentUser), _ => fakeSdk, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
                Assert.True((await licSvc.ActivateAsync("ERRV4-VALID-11111-22222-33333", rememberKey: false)).Success);

                var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(universalZip)
                });

                using var updSvc = new AutoUpdateService(
                    updatesDirectoryOverride: Path.Combine(caseRoot, "upd"),
                    installedVersionOverride: "4.2.0",
                    distributionOverride: distKind,
                    httpHandlerOverride: handler,
                    licensingService: licSvc,
                    integrityVerifier: TestRsaVerifier);

                Assert.True((await updSvc.CheckForUpdatesAsync()).Success);
                var dlRes = await updSvc.DownloadUpdateAsync();
                Assert.True(dlRes.Success, dlRes.Message);
                Assert.Equal("Verified", dlRes.Snapshot.VerificationStatus);
                Assert.True(Directory.Exists(dlRes.Snapshot.StagedPackagePath));

                // Apply staged RSA-verified directory with RequireRsaIntegrity = true
                string installDir = Path.Combine(caseRoot, "install");
                Directory.CreateDirectory(installDir);
                string exeName = distKind == UpdateDistributionKind.Standalone
                    ? "ERROR OPTIMIZER V4 Standalone.exe"
                    : "ERROR OPTIMIZER V4.exe";
                string targetExe = Path.Combine(installDir, exeName);
                File.WriteAllText(targetExe, "OLD-4.2.0");

                var applyOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                    new UpdateApplyRequest
                    {
                        ParentPid = 0,
                        DistributionKind = distKind,
                        TargetExePath = targetExe,
                        TargetInstallDir = installDir,
                        PackagePath = dlRes.Snapshot.StagedPackagePath!,
                        BackupDir = Path.Combine(caseRoot, "bak"),
                        ExpectedVersion = "4.3.0",
                        StateFilePath = Path.Combine(caseRoot, "upd", "update_state.json"),
                        RequireRsaIntegrity = true
                    },
                    startupVerifierOverride: (_, _) => true,
                    integrityVerifier: TestRsaVerifier);

                Assert.True(applyOutcome.Succeeded, applyOutcome.Message);
                Assert.Equal(exeBytes, File.ReadAllBytes(targetExe));
                Assert.Equal(htmlBytes, File.ReadAllBytes(Path.Combine(installDir, "frontend", "index.html")));
            }
        }

        [Fact]
        public async Task PwfAuthUpdateChannels_RolloutThrottling_CompatibilityAndScheduledMandatory_WorkAccurately()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string updDir = Path.Combine(_tempRoot, "chan_upd");
            var fakeSdk = new FakeLicensingSessionForUpdates();
            using var licSvc = new PwfLicensingService(new DpapiLicenseStore(Path.Combine(_tempRoot, "chan_lic"), DataProtectionScope.CurrentUser), _ => fakeSdk, testSecret);
            Assert.True((await licSvc.ActivateAsync("ERRV4-VALID-11111-22222-33333", rememberKey: false)).Success);

            using var svc = new AutoUpdateService(
                licensingService: licSvc,
                updatesDirectoryOverride: updDir,
                installedVersionOverride: "4.1.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            // 1. Channel switching validates allowed channels and calls CheckUpdateAsync on beta / alpha
            Assert.False((await svc.SetChannelAsync("nightly")).Success);

            fakeSdk.OnCheckUpdate = (ver, ch) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.3.0",
                    Channel = ch,
                    IsMandatory = false,
                    ScheduledMandatoryAtUtc = DateTimeOffset.UtcNow.AddHours(-1).ToString("o"), // Past enforcement deadline -> mandatory
                    DownloadUrl = "https://cdn.pwfauth.com/beta.zip",
                    Sha256 = new string('d', 64),
                    PackageSizeBytes = 1024
                }
            };
            fakeSdk.RecordedCalls.Clear();
            var betaRes = await svc.SetChannelAsync("beta");
            Assert.True(betaRes.Success);
            Assert.Contains(("4.1.0", "beta"), fakeSdk.RecordedCalls);
            Assert.Equal(UpdateClassification.CriticalSecurity, betaRes.Snapshot.Classification);
            Assert.False((await svc.SkipVersionAsync("4.3.0")).Success); // Cannot skip past scheduled mandatory deadline

            // 2. Rollout 0% holds non-mandatory update cleanly
            fakeSdk.OnCheckUpdate = (_, ch) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.4.0",
                    Channel = ch,
                    IsMandatory = false,
                    RolloutPercentage = 0,
                    DownloadUrl = "https://cdn.pwfauth.com/alpha.zip",
                    Sha256 = new string('e', 64),
                    PackageSizeBytes = 1024
                }
            };
            var alphaRolloutZero = await svc.SetChannelAsync("alpha");
            Assert.True(alphaRolloutZero.Success);
            Assert.False(alphaRolloutZero.Snapshot.UpdateAvailable);
            Assert.Equal("StagedRollout", alphaRolloutZero.Snapshot.VerificationStatus);

            // 3. Incompatible minimum version fails closed
            fakeSdk.OnCheckUpdate = (_, ch) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.5.0",
                    Channel = ch,
                    MinimumCompatibleVersion = "4.2.0",
                    DownloadUrl = "https://cdn.pwfauth.com/minver.zip",
                    Sha256 = new string('f', 64),
                    PackageSizeBytes = 1024
                }
            };
            var incompatRes = await svc.CheckForUpdatesAsync();
            Assert.False(incompatRes.Success);
            Assert.False(incompatRes.Snapshot.Compatible);
            Assert.Equal("INCOMPATIBLE", incompatRes.Snapshot.VerificationStatus);

            // 4. Unsupported CPU arch fails closed
            fakeSdk.OnCheckUpdate = (_, ch) => new PwfUpdateCheckOutcome
            {
                IsResponseReturned = true,
                Success = true,
                UpdateAvailable = true,
                Update = new PwfUpdatePayload
                {
                    Version = "4.5.0",
                    Channel = ch,
                    SupportedArch = "Arm64Only",
                    DownloadUrl = "https://cdn.pwfauth.com/arm.zip",
                    Sha256 = new string('f', 64),
                    PackageSizeBytes = 1024
                }
            };
            var archRes = await svc.CheckForUpdatesAsync();
            Assert.False(archRes.Success);
            Assert.False(archRes.Snapshot.Compatible);
        }

        [Fact]
        public async Task ParseUpdateResponse_And_AutoUpdateService_PropagateNotificationTitleMessageAndMandatoryFlag()
        {
            string rawJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                message = "Security hotfix available from PWF Auth.",
                update = new
                {
                    version = "4.7.0",
                    channel = "stable",
                    notification_title = "Critical Update 4.7.0 Ready",
                    notification_message = "Applies urgent SafetyKernel and licensing improvements.",
                    changelog = "- Fixed driver latency stall",
                    mandatory = true,
                    download_url = "https://cdn.pwfauth.com/releases/v4.7.0.zip",
                    sha256 = new string('a', 64),
                    size_bytes = 2048
                }
            });

            PwfResponse parsedResp = PwfResponse.Parse(rawJson);
            PwfUpdateCheckOutcome parsed = PwfAuthSdkSession.ParseUpdateResponse(parsedResp, "stable");

            Assert.True(parsed.Success);
            Assert.True(parsed.UpdateAvailable);
            Assert.NotNull(parsed.Update);
            Assert.True(parsed.Update!.IsMandatory);
            Assert.Equal("Critical Update 4.7.0 Ready", parsed.Update.NotificationTitle);
            Assert.Equal("Applies urgent SafetyKernel and licensing improvements.", parsed.Update.NotificationMessage);

            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, _) => parsed
            };
            using var licensing = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "notif_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                new string('c', 64));
            await licensing.ActivateAsync("KEY-NOTIF-12345");

            using var svc = new AutoUpdateService(
                licensingService: licensing,
                integrityVerifier: TestRsaVerifier,
                updatesDirectoryOverride: Path.Combine(_tempRoot, "notif"),
                installedVersionOverride: "4.0.0.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var checkRes = await svc.CheckForUpdatesAsync();
            Assert.True(checkRes.Success);
            Assert.True(checkRes.Snapshot.UpdateAvailable);
            Assert.True(checkRes.Snapshot.IsMandatory);
            Assert.Equal(UpdateClassification.CriticalSecurity, checkRes.Snapshot.Classification);
            Assert.Equal("Critical Update 4.7.0 Ready", checkRes.Snapshot.NotificationTitle);
            Assert.Equal("Applies urgent SafetyKernel and licensing improvements.", checkRes.Snapshot.NotificationMessage);
        }

        [Fact]
        public void ParseUpdateResponse_ResolvesRelativePwfDownloadUrl_WithoutRewritingInsecureHttpUrls()
        {
            var pwfBase = new Uri("https://pwfauth.com", UriKind.Absolute);

            // 1. Live PWF Auth relative download_url resolves onto the authenticated HTTPS BaseUrl
            string relJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                update = new
                {
                    version = "4.2.1",
                    channel = "stable",
                    is_mandatory = true,
                    mandatory_after = "2026-12-20T00:00:00Z",
                    min_app_version = "4.0.0",
                    file_size = 82547971L,
                    sha256 = new string('b', 64),
                    download_url = "api/update/download.php?v=4.2.1"
                }
            });

            PwfUpdateCheckOutcome relParsed = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(relJson), "stable", pwfBase);
            Assert.True(relParsed.Success);
            Assert.NotNull(relParsed.Update);
            Assert.Equal("https://pwfauth.com/api/update/download.php?v=4.2.1", relParsed.Update!.DownloadUrl);
            Assert.Equal("4.0.0", relParsed.Update.MinimumCompatibleVersion);
            Assert.Equal("2026-12-20T00:00:00Z", relParsed.Update.ScheduledMandatoryAtUtc);
            Assert.True(AutoUpdateService.TryValidatePwfUpdatePayload(relParsed.Update, "4.2.0", allowNonHttpsInTests: false, out _));

            // 2. Explicit http:// URL is preserved verbatim (never upgraded to https://) and rejected
            string httpJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                update = new
                {
                    version = "4.2.1",
                    channel = "stable",
                    file_size = 2048L,
                    sha256 = new string('b', 64),
                    download_url = "http://pwfauth.com/api/update/download.php?v=4.2.1"
                }
            });

            PwfUpdateCheckOutcome httpParsed = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(httpJson), "stable", pwfBase);
            Assert.Equal("http://pwfauth.com/api/update/download.php?v=4.2.1", httpParsed.Update!.DownloadUrl);
            Assert.False(AutoUpdateService.TryValidatePwfUpdatePayload(httpParsed.Update, "4.2.0", allowNonHttpsInTests: false, out string httpErr));
            Assert.Equal("PWF Auth update download URL must use HTTPS.", httpErr);

            // 3. Protocol-relative URL is rejected (must not resolve via BaseUri)
            string protoRelJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                update = new
                {
                    version = "4.2.1",
                    channel = "stable",
                    file_size = 2048L,
                    sha256 = new string('b', 64),
                    download_url = "//evil.example.com/pkg.zip"
                }
            });

            PwfUpdateCheckOutcome protoParsed = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(protoRelJson), "stable", pwfBase);
            Assert.False(AutoUpdateService.TryValidatePwfUpdatePayload(protoParsed.Update, "4.2.0", allowNonHttpsInTests: false, out string protoErr));
            Assert.Equal("PWF Auth update download URL must use HTTPS.", protoErr);
        }

        [Fact]
        public async Task PwfAuthDownload_AttachesSessionAuthHeaders_OnlyToTrustedPwfHost_AndSupportsForcedUpdateFallback()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string privKeyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ErrorOptimizer_BuildKeys",
                "release_manifest_private.xml");
            if (!File.Exists(privKeyPath))
                return;

            byte[] exeBytes = Encoding.UTF8.GetBytes("SIGNED-V4.2.1");
            string exeSha = Sha256Hex(exeBytes);
            string privXml = File.ReadAllText(privKeyPath);
            using var rsa = RSA.Create();
            rsa.FromXmlString(privXml);

            byte[] unifiedManifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new ReleaseIntegrityManifest
            {
                Product = "ERROR OPTIMIZER V4",
                Version = "4.2.1",
                GeneratedUtc = DateTimeOffset.UtcNow.ToString("o"),
                RootRole = "UnifiedInstall",
                Files = new List<ReleaseIntegrityEntry>
                {
                    new() { RelativePath = "ERROR OPTIMIZER V4.exe", Sha256 = exeSha, Size = exeBytes.Length, Required = true }
                }
            }));
            byte[] unifiedSig = rsa.SignData(unifiedManifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            byte[] zipBytes;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    void Add(string p, byte[] d)
                    {
                        using var s = z.CreateEntry(p).Open();
                        s.Write(d, 0, d.Length);
                    }
                    Add("ERROR OPTIMIZER V4.exe", exeBytes);
                    Add("release_integrity.json", unifiedManifest);
                    Add("release_integrity.sig", unifiedSig);
                }
                zipBytes = ms.ToArray();
            }

            // Scenario 1: Trusted PWF Auth host receives X-App-Secret + X-Session-Id; third-party host receives neither
            string? capturedSecret = null;
            string? capturedSession = null;
            string? capturedLicKey = null;

            var fakeSdk1 = new FakeLicensingSessionForUpdates
            {
                SessionId = "sess-live-421",
                OnCheckUpdate = (_, ch) => PwfAuthSdkSession.ParseUpdateResponse(
                    PwfResponse.Parse(JsonSerializer.Serialize(new
                    {
                        success = true,
                        update_available = true,
                        update = new
                        {
                            version = "4.2.1",
                            channel = ch,
                            is_mandatory = true,
                            file_size = (long)zipBytes.Length,
                            sha256 = Sha256Hex(zipBytes),
                            download_url = "api/update/download.php?v=4.2.1"
                        }
                    })),
                    ch,
                    new Uri("https://pwfauth.com", UriKind.Absolute))
            };
            using var lic1 = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "auth_lic1"), DataProtectionScope.CurrentUser),
                _ => fakeSdk1,
                testSecret);
            Assert.True((await lic1.ActivateAsync("KEY-AUTH-11111", rememberKey: false)).Success);

            var handler1 = new FakeHttpMessageHandler(req =>
            {
                capturedSecret = req.Headers.TryGetValues("X-App-Secret", out var sVals) ? string.Join(",", sVals) : null;
                capturedSession = req.Headers.TryGetValues("X-Session-Id", out var sidVals) ? string.Join(",", sidVals) : null;
                capturedLicKey = req.Headers.TryGetValues("X-License-Key", out var kVals) ? string.Join(",", kVals) : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            });

            using var upd1 = new AutoUpdateService(
                updatesDirectoryOverride: Path.Combine(_tempRoot, "auth_upd1"),
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.InstalledSetup,
                httpHandlerOverride: handler1,
                licensingService: lic1,
                integrityVerifier: TestRsaVerifier);

            var chk1 = await upd1.CheckForUpdatesAsync();
            Assert.True(chk1.Success, chk1.Message);
            Assert.Equal("4.2.1", chk1.Snapshot.LatestVersion);
            Assert.Equal("https://pwfauth.com/api/update/download.php?v=4.2.1", chk1.Snapshot.DownloadUrl);

            var dl1 = await upd1.DownloadUpdateAsync();
            Assert.True(dl1.Success, dl1.Message);
            Assert.Equal(testSecret, capturedSecret);
            Assert.Equal("sess-live-421", capturedSession);
            Assert.Null(capturedLicKey);

            // Non-PWF CDN URL must NOT receive X-App-Secret or X-Session-Id
            Assert.False(lic1.TryGetUpdateDownloadAuth(new Uri("https://cdn.example.com/pkg.zip"), allowNonHttpsInTests: false, out _));

            // Scenario 2: Forced update (CLIENT_TOO_OLD) falls back to X-App-Secret + X-License-Key when SessionId is null
            var fakeSdk2 = new FakeLicensingSessionForUpdates
            {
                IsSignedIn = false,
                SessionId = null
            };
            using var lic2 = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "auth_lic2"), DataProtectionScope.CurrentUser),
                _ => new FakeForcedUpdateSdkSession(zipSha: Sha256Hex(zipBytes), zipSize: zipBytes.Length),
                testSecret);
            var forcedAct = await lic2.ActivateAsync("KEY-FORCED-22222", rememberKey: true);
            Assert.Equal(LicenseActivationStatus.ClientUpdateRequired, forcedAct.Status);

            Assert.True(lic2.TryGetUpdateDownloadAuth(new Uri("https://pwfauth.com/api/update/download.php?v=4.2.1"), allowNonHttpsInTests: false, out var forcedAuth));
            Assert.NotNull(forcedAuth);
            Assert.Equal(testSecret, forcedAuth!.AppSecret);
            Assert.Null(forcedAuth.SessionId);
            Assert.Equal("KEY-FORCED-22222", forcedAuth.LicenseKey);
        }

        [Fact]
        public async Task ThreeChannelSystem_MaintainsIndependentVersions_PreventsCrossChannelLeakage_ExcludesDrafts_AndPersistsSelectionAcrossRestart()
        {
            // 1. SemVer pre-release ordering
            Assert.True(AutoUpdateService.CompareVersions("4.3.0", "4.3.0-beta.1") > 0);
            Assert.True(AutoUpdateService.CompareVersions("4.3.0-beta.2", "4.3.0-beta.1") > 0);
            Assert.True(AutoUpdateService.CompareVersions("4.3.0-beta.1", "4.3.0-alpha.9") > 0);
            Assert.Equal(0, AutoUpdateService.CompareVersions("4.2.1", "4.2.1.0"));

            // 2. Draft and unpublished releases fail closed in ParseUpdateResponse
            string draftJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                update = new
                {
                    version = "4.9.0-alpha.1",
                    channel = "alpha",
                    is_draft = true,
                    file_size = 2048L,
                    sha256 = new string('a', 64),
                    download_url = "api/update/download.php?v=4.9.0-alpha.1"
                }
            });
            var draftParsed = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(draftJson), "alpha", new Uri("https://pwfauth.com"));
            Assert.True(draftParsed.Success);
            Assert.False(draftParsed.UpdateAvailable);
            Assert.Null(draftParsed.Update);

            // 3. Independent channels + strict isolation + persistence across service restarts
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string updDir = Path.Combine(_tempRoot, "three_chan_upd");
            string licDir = Path.Combine(_tempRoot, "three_chan_lic");
            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (ver, ch) =>
                {
                    if (ch == "stable")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = AutoUpdateService.CompareVersions("4.2.1", ver) > 0,
                            Update = AutoUpdateService.CompareVersions("4.2.1", ver) > 0
                                ? new PwfUpdatePayload
                                {
                                    Version = "4.2.1",
                                    Channel = "stable",
                                    IsMandatory = true,
                                    Changelog = "Stable release",
                                    DownloadUrl = "https://pwfauth.com/api/update/download.php?v=4.2.1",
                                    Sha256 = new string('a', 64),
                                    PackageSizeBytes = 1024
                                }
                                : null
                        };
                    }
                    if (ch == "beta")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = AutoUpdateService.CompareVersions("4.3.0-beta.1", ver) > 0,
                            Update = AutoUpdateService.CompareVersions("4.3.0-beta.1", ver) > 0
                                ? new PwfUpdatePayload
                                {
                                    Version = "4.3.0-beta.1",
                                    Channel = "beta",
                                    IsMandatory = false,
                                    RolloutPercentage = 100,
                                    Changelog = "Beta preview",
                                    DownloadUrl = "https://pwfauth.com/api/update/download.php?v=4.3.0-beta.1",
                                    Sha256 = new string('b', 64),
                                    PackageSizeBytes = 2048
                                }
                                : null
                        };
                    }
                    // alpha has no published release
                    return new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = false,
                        Message = "You are on the latest version"
                    };
                }
            };

            using var licSvc = new PwfLicensingService(new DpapiLicenseStore(licDir, DataProtectionScope.CurrentUser), _ => fakeSdk, testSecret);
            Assert.True((await licSvc.ActivateAsync("ERRV4-THREE-CHAN-11111", rememberKey: false)).Success);

            using (var svc1 = new AutoUpdateService(
                licensingService: licSvc,
                updatesDirectoryOverride: updDir,
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone))
            {
                Assert.Equal("stable", svc1.CurrentState.ReleaseChannel);

                var res1 = await svc1.CheckForUpdatesAsync();
                Assert.True(res1.Success);
                Assert.Equal("4.2.1", res1.Snapshot.LatestVersion);
                Assert.Equal(3, res1.Snapshot.Channels.Count);
                Assert.True(res1.Snapshot.Channels[0].Published);
                Assert.Equal("4.2.1", res1.Snapshot.Channels[0].LatestVersion);
                Assert.True(res1.Snapshot.Channels[0].UpdateAvailable);
                Assert.True(res1.Snapshot.Channels[1].Published);
                Assert.Equal("4.3.0-beta.1", res1.Snapshot.Channels[1].LatestVersion);
                Assert.True(res1.Snapshot.Channels[1].UpdateAvailable);
                Assert.False(res1.Snapshot.Channels[2].Published);
                Assert.Null(res1.Snapshot.Channels[2].LatestVersion);
                Assert.Equal("No Release", res1.Snapshot.Channels[2].StatusLabel);

                // Switch to Beta -> updates active snapshot immediately to Beta release
                var resBeta = await svc1.SetChannelAsync("beta");
                Assert.True(resBeta.Success);
                Assert.Equal("beta", resBeta.Snapshot.ReleaseChannel);
                Assert.Equal("4.3.0-beta.1", resBeta.Snapshot.LatestVersion);
                Assert.False(resBeta.Snapshot.IsMandatory);

                // Cross-channel leakage guard: if server misbehaves and returns stable on alpha check, fail closed
                var prevHandler = fakeSdk.OnCheckUpdate!;
                fakeSdk.OnCheckUpdate = (v, ch) => ch == "alpha"
                    ? new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload
                        {
                            Version = "4.2.1",
                            Channel = "stable", // Wrong channel!
                            DownloadUrl = "https://pwfauth.com/api/update/download.php?v=4.2.1",
                            Sha256 = new string('a', 64),
                            PackageSizeBytes = 1024
                        }
                    }
                    : prevHandler(v, ch);

                var resAlphaLeak = await svc1.SetChannelAsync("alpha");
                Assert.False(resAlphaLeak.Success);
                Assert.Contains("Refusing cross-channel update", resAlphaLeak.Message, StringComparison.OrdinalIgnoreCase);

                // Switch back to beta before simulated restart
                fakeSdk.OnCheckUpdate = prevHandler;
                Assert.True((await svc1.SetChannelAsync("beta")).Success);
            }

            // Simulate application restart: new AutoUpdateService instance reloads persisted 'beta' channel
            using (var svcRestarted = new AutoUpdateService(
                licensingService: licSvc,
                updatesDirectoryOverride: updDir,
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone))
            {
                Assert.Equal("beta", svcRestarted.CurrentState.ReleaseChannel);
                var afterRestartCheck = await svcRestarted.CheckForUpdatesAsync();
                Assert.True(afterRestartCheck.Success);
                Assert.Equal("beta", afterRestartCheck.Snapshot.ReleaseChannel);
                Assert.Equal("4.3.0-beta.1", afterRestartCheck.Snapshot.LatestVersion);
            }
        }

        [Fact]
        public async Task GlobalStartupDiscovery_PropagatesAdminMetadataAcrossChannels_ExcludesUnpublished_AndBlocksUnauthorizedCrossChannelDownload()
        {
            // 1. ParseUpdateResponse preserves distinct Admin release_notes + description + release_title, and excludes unpublished states
            string richJson = JsonSerializer.Serialize(new
            {
                success = true,
                update_available = true,
                message = "OK",
                update = new
                {
                    version = "4.3.0-beta.2",
                    channel = "beta",
                    release_title = "Beta 4.3.0-beta.2 Preview",
                    description = "Admin-configured beta summary.",
                    release_notes = "- Item 1 from Admin\n- Item 2 from Admin",
                    mandatory = false,
                    released_at = "2026-12-16T01:00:00Z",
                    size_bytes = 4096L,
                    sha256 = new string('b', 64),
                    download_url = "https://pwfauth.com/api/update/download.php?v=4.3.0-beta.2"
                }
            });
            var richOutcome = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(richJson), "beta");
            Assert.True(richOutcome.Success);
            Assert.True(richOutcome.UpdateAvailable);
            Assert.NotNull(richOutcome.Update);
            Assert.Equal("Beta 4.3.0-beta.2 Preview", richOutcome.Update!.NotificationTitle);
            Assert.Equal("Admin-configured beta summary.", richOutcome.Update.NotificationMessage);
            Assert.Equal("- Item 1 from Admin\n- Item 2 from Admin", richOutcome.Update.Changelog);

            foreach (object badUpdate in new object[]
            {
                new { version = "4.9.0", channel = "alpha", is_published = false, download_url = "https://pwfauth.com/a.zip", sha256 = new string('a', 64) },
                new { version = "4.9.1", channel = "alpha", status = "unpublished", download_url = "https://pwfauth.com/b.zip", sha256 = new string('a', 64) },
                new { version = "4.9.2", channel = "alpha", is_draft = "true", download_url = "https://pwfauth.com/c.zip", sha256 = new string('a', 64) },
            })
            {
                string raw = JsonSerializer.Serialize(new { success = true, update_available = true, update = badUpdate });
                var excluded = PwfAuthSdkSession.ParseUpdateResponse(PwfResponse.Parse(raw), "alpha");
                Assert.True(excluded.Success);
                Assert.False(excluded.UpdateAvailable);
                Assert.Null(excluded.Update);
            }

            // 2. Startup check on 'stable' discovers 'beta' & 'alpha' metadata without switching active channel or allowing unauthorized download
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (ver, ch) =>
                {
                    if (ch == "beta")
                    {
                        return richOutcome;
                    }
                    if (ch == "alpha" && AutoUpdateService.CompareVersions("4.4.0-alpha.1", ver) > 0)
                    {
                        return PwfAuthSdkSession.ParseUpdateResponse(
                            PwfResponse.Parse(JsonSerializer.Serialize(new
                            {
                                success = true,
                                update_available = true,
                                update = new
                                {
                                    version = "4.4.0-alpha.1",
                                    channel = "alpha",
                                    notification_title = "Alpha Build 4.4.0-alpha.1",
                                    notification_message = "Early telemetry testing.",
                                    changelog = "- Alpha change A",
                                    is_mandatory = true,
                                    released_at = "2026-12-16T02:00:00Z",
                                    size_bytes = 8192L,
                                    sha256 = new string('c', 64),
                                    download_url = "https://pwfauth.com/api/update/download.php?v=4.4.0-alpha.1"
                                }
                            })),
                            "alpha");
                    }
                    return new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false };
                }
            };

            using var licSvc = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "global_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await licSvc.ActivateAsync("ERRV4-GLOBAL-11111", rememberKey: false)).Success);

            using var updSvc = new AutoUpdateService(
                licensingService: licSvc,
                updatesDirectoryOverride: Path.Combine(_tempRoot, "global_upd"),
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var check = await updSvc.CheckForUpdatesAsync();
            Assert.True(check.Success);
            Assert.Equal("stable", check.Snapshot.ReleaseChannel);
            Assert.False(check.Snapshot.UpdateAvailable);

            var beta = Assert.Single(check.Snapshot.Channels, c => c.Channel == "beta");
            Assert.True(beta.Published);
            Assert.True(beta.UpdateAvailable);
            Assert.Equal("4.3.0-beta.2", beta.LatestVersion);
            Assert.Equal("Beta 4.3.0-beta.2 Preview", beta.NotificationTitle);
            Assert.Equal("Admin-configured beta summary.", beta.NotificationMessage);
            Assert.Equal("- Item 1 from Admin\n- Item 2 from Admin", beta.ReleaseNotes);
            Assert.Equal("2026-12-16T01:00:00Z", beta.ReleaseDateUtc);
            Assert.False(beta.IsMandatory);

            var alpha = Assert.Single(check.Snapshot.Channels, c => c.Channel == "alpha");
            Assert.True(alpha.Published);
            Assert.True(alpha.UpdateAvailable);
            Assert.Equal("4.4.0-alpha.1", alpha.LatestVersion);
            Assert.Equal("Alpha Build 4.4.0-alpha.1", alpha.NotificationTitle);
            Assert.True(alpha.IsMandatory);
            Assert.Equal(UpdateClassification.CriticalSecurity, alpha.Classification);

            // Attempted download on 'stable' when no 'stable' update exists must fail closed (never touches beta/alpha)
            var dlFail = await updSvc.DownloadUpdateAsync();
            Assert.False(dlFail.Success);
            Assert.Equal("stable", updSvc.CurrentState.ReleaseChannel);
        }

        private sealed class FakeForcedUpdateSdkSession : IPwfAuthSdkSession
        {
            private readonly string _zipSha;
            private readonly long _zipSize;
            public FakeForcedUpdateSdkSession(string zipSha, long zipSize) { _zipSha = zipSha; _zipSize = zipSize; }
            public bool IsSignedIn => false;
            public string? SessionId => null;
            public string? SupportId => null;
            public int HeartbeatIntervalSeconds => 0;
#pragma warning disable CS0067
            public event EventHandler<PwfSessionEndedInfo>? SessionEnded;
#pragma warning restore CS0067
            public Task<PwfSdkCallOutcome> LoginAsync(string licenseKey, CancellationToken ct = default) =>
                Task.FromResult(new PwfSdkCallOutcome
                {
                    IsResponseReturned = true,
                    Reply = new PwfParsedReply { Success = false, ErrorCode = "CLIENT_TOO_OLD", Message = "Update required." }
                });
            public Task<PwfUpdateCheckOutcome> CheckUpdateAsync(string currentVersion, string channel = "stable", CancellationToken ct = default) =>
                Task.FromResult(new PwfUpdateCheckOutcome
                {
                    IsResponseReturned = true,
                    Success = true,
                    UpdateAvailable = true,
                    Update = new PwfUpdatePayload
                    {
                        Version = "4.2.1",
                        Channel = channel,
                        IsMandatory = true,
                        DownloadUrl = "https://pwfauth.com/api/update/download.php?v=4.2.1",
                        Sha256 = _zipSha,
                        PackageSizeBytes = _zipSize
                    }
                });
            public void StartHeartbeat() { }
            public void StopHeartbeat() { }
            public Task<PwfLogoutOutcome> LogoutAsync(CancellationToken ct = default) => Task.FromResult(new PwfLogoutOutcome { Success = true });
            public void Dispose() { }
        }

        [Fact]
        public async Task Lifecycle_420To421_Upgrade_RestartRefresh_And_AlreadyInstalled_SuppressesRepeatUpdate()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            string updatesDir = Path.Combine(_tempRoot, "lifecycle_421");
            string installDir = Path.Combine(_tempRoot, "app_421");
            Directory.CreateDirectory(installDir);
            string targetExe = Path.Combine(installDir, "ERROR OPTIMIZER V4 Standalone.exe");
            File.WriteAllText(targetExe, "BINARY-4.2.0");

            byte[] newExeBytes = Encoding.UTF8.GetBytes("BINARY-4.2.1-PAYLOAD");
            byte[] zipBytes = CreateUniversalZip("4.2.1", newExeBytes, Encoding.UTF8.GetBytes("<html>4.2.1</html>"));
            string zipSha = Sha256Hex(zipBytes);

            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (ver, ch) =>
                {
                    if (ch == "stable" && AutoUpdateService.CompareVersions("4.2.1", ver) > 0)
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = true,
                            Update = new PwfUpdatePayload
                            {
                                Version = "4.2.1",
                                Channel = "stable",
                                Changelog = "- Bugfix release",
                                DownloadUrl = "https://cdn.pwfauth.com/eo-4.2.1.zip",
                                Sha256 = zipSha,
                                PackageSizeBytes = zipBytes.Length
                            }
                        };
                    }
                    return new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false };
                }
            };

            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "life_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-LIFE-11111", rememberKey: false)).Success);

            var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });
            var verifier = new FakeVerifierForTests { AllowVerified = true };

            string stateFile = Path.Combine(updatesDir, "update_state.json");
            UpdateInstallerRunner.SaveState(stateFile, new PersistedUpdateState
            {
                SkippedVersion = "4.2.0",
                SelectedChannel = "stable"
            });

            UpdateApplyRequest? capturedReq = null;
            using (var v420 = new AutoUpdateService(
                licensingService: lic,
                integrityVerifier: verifier,
                updatesDirectoryOverride: updatesDir,
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone,
                httpHandlerOverride: handler,
                detachedLauncherOverride: req => capturedReq = req))
            {
                var check = await v420.CheckForUpdatesAsync();
                Assert.True(check.Success);
                Assert.True(check.Snapshot.UpdateAvailable);

                var dl = await v420.DownloadUpdateAsync();
                Assert.True(dl.Success, dl.Message);

                var prep = await v420.PrepareAndLaunchInstallerAsync();
                Assert.True(prep.Success, prep.Message);
                Assert.True(prep.LaunchUpdaterDetached);
                Assert.NotNull(capturedReq);

                // Concurrent install call while launch already armed must be blocked cleanly
                var dup = await v420.PrepareAndLaunchInstallerAsync();
                Assert.False(dup.Success);
            }

            var applyReq = new UpdateApplyRequest
            {
                ParentPid = 0,
                DistributionKind = UpdateDistributionKind.Standalone,
                TargetExePath = targetExe,
                TargetInstallDir = installDir,
                PackagePath = capturedReq!.PackagePath,
                BackupDir = capturedReq.BackupDir,
                ExpectedVersion = "4.2.1",
                StateFilePath = stateFile,
                RequireRsaIntegrity = true
            };

            var applyOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                applyReq,
                startupVerifierOverride: (_, ver) =>
                {
                    UpdateInstallerRunner.MarkCurrentProcessVerified(stateFile, ver);
                    return true;
                },
                integrityVerifier: verifier,
                deployedVersionVerifierOverride: (_, ver) => ver == "4.2.1");

            Assert.True(applyOutcome.Succeeded, applyOutcome.Message);
            Assert.Equal(newExeBytes, File.ReadAllBytes(targetExe));

            // Simulate restarted 4.2.1 host: fresh metadata check reports UpToDate and clears skipped state
            using var v421 = new AutoUpdateService(
                licensingService: lic,
                integrityVerifier: verifier,
                updatesDirectoryOverride: updatesDir,
                installedVersionOverride: "4.2.1",
                distributionOverride: UpdateDistributionKind.Standalone,
                httpHandlerOverride: handler);

            var postState = UpdateInstallerRunner.LoadState(stateFile);
            Assert.Null(postState.SkippedVersion);

            var postCheck = await v421.CheckForUpdatesAsync();
            Assert.True(postCheck.Success);
            Assert.False(postCheck.Snapshot.UpdateAvailable);
            Assert.Equal(UpdateStatePhase.UpToDate, postCheck.Snapshot.Phase);
            Assert.False((await v421.DownloadUpdateAsync()).Success);
        }

        [Fact]
        public void ExecuteApplyAndVerify_RejectsMismatchedInstallDir_DeployedVersionMismatch_IncompleteInstall_AndCleansNewlyAddedFilesOnRollback()
        {
            string appDir = Path.Combine(_tempRoot, "dir_a");
            string wrongDir = Path.Combine(_tempRoot, "dir_b");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(Path.Combine(appDir, "frontend", "assets"));
            Directory.CreateDirectory(wrongDir);
            string targetExe = Path.Combine(appDir, "ERROR OPTIMIZER V4.exe");
            File.WriteAllText(targetExe, "ORIGINAL-4.2.0");
            File.WriteAllText(Path.Combine(appDir, "frontend", "assets", "old-bundle.js"), "OLD-JS");
            string stateFile = Path.Combine(_tempRoot, "mismatch_state.json");
            string backupDir = Path.Combine(_tempRoot, "mismatch_backup");

            // Build staged directory with a newly introduced file and replacement frontend asset
            string stagedDir = Path.Combine(_tempRoot, "staged_421");
            Directory.CreateDirectory(Path.Combine(stagedDir, "frontend", "assets"));
            File.WriteAllText(Path.Combine(stagedDir, "ERROR OPTIMIZER V4.exe"), "NEW-4.2.1");
            File.WriteAllText(Path.Combine(stagedDir, "frontend", "assets", "new-bundle.js"), "NEW-JS");
            File.WriteAllText(Path.Combine(stagedDir, "newly-added.dll"), "NEW-DLL");

            // 1. Wrong installation directory -> refused cleanly prior to mutation
            var badDirOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(new UpdateApplyRequest
            {
                ParentPid = 0,
                DistributionKind = UpdateDistributionKind.InstalledSetup,
                TargetExePath = targetExe,
                TargetInstallDir = wrongDir,
                PackagePath = stagedDir,
                BackupDir = backupDir,
                ExpectedVersion = "4.2.1",
                StateFilePath = stateFile
            });
            Assert.False(badDirOutcome.Succeeded);
            Assert.Contains("does not match installation directory", badDirOutcome.Message);
            Assert.Equal("ORIGINAL-4.2.0", File.ReadAllText(targetExe));

            // 2. Deployed build version mismatch -> rolls back, restores old asset, removes partial newly added files
            var versionFailOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                new UpdateApplyRequest
                {
                    ParentPid = 0,
                    DistributionKind = UpdateDistributionKind.Standalone,
                    TargetExePath = targetExe,
                    TargetInstallDir = appDir,
                    PackagePath = stagedDir,
                    BackupDir = backupDir,
                    ExpectedVersion = "4.2.1",
                    StateFilePath = stateFile
                },
                startupVerifierOverride: (_, _) => true,
                deployedVersionVerifierOverride: (_, _) => false);
            Assert.False(versionFailOutcome.Succeeded);
            Assert.True(versionFailOutcome.RolledBack);
            Assert.Equal("ORIGINAL-4.2.0", File.ReadAllText(targetExe));
            Assert.Equal("OLD-JS", File.ReadAllText(Path.Combine(appDir, "frontend", "assets", "old-bundle.js")));
            Assert.False(File.Exists(Path.Combine(appDir, "newly-added.dll")));
            Assert.False(File.Exists(Path.Combine(appDir, "frontend", "assets", "new-bundle.js")));
            Assert.True(UpdateInstallerRunner.LoadState(stateFile).RollbackOccurred);

            // 3. Installer did not complete (startup verification aborted / premature restart attempt) -> rolls back
            var incompleteOutcome = UpdateInstallerRunner.ExecuteApplyAndVerify(
                new UpdateApplyRequest
                {
                    ParentPid = 0,
                    DistributionKind = UpdateDistributionKind.Standalone,
                    TargetExePath = targetExe,
                    TargetInstallDir = appDir,
                    PackagePath = stagedDir,
                    BackupDir = backupDir,
                    ExpectedVersion = "4.2.1",
                    StateFilePath = stateFile
                },
                installExecutorOverride: _ => false,
                startupVerifierOverride: (_, _) => true);
            Assert.False(incompleteOutcome.Succeeded);
            Assert.True(incompleteOutcome.RolledBack);

            // 4. Concurrent updater instance / multiple-instance conflict blocked by UpdateApply mutex
            bool? blockedWhileHeld = null;
            using (var externalMutex = new Mutex(initiallyOwned: true, UpdateInstallerRunner.ApplyMutexName))
            {
                var worker = new Thread(() =>
                {
                    var res = UpdateInstallerRunner.ExecuteApplyAndVerify(new UpdateApplyRequest
                    {
                        ParentPid = 0,
                        DistributionKind = UpdateDistributionKind.Standalone,
                        TargetExePath = targetExe,
                        TargetInstallDir = appDir,
                        PackagePath = stagedDir,
                        BackupDir = backupDir,
                        ExpectedVersion = "4.2.1",
                        StateFilePath = stateFile
                    });
                    blockedWhileHeld = !res.Succeeded && res.Message.Contains("already in progress", StringComparison.OrdinalIgnoreCase);
                });
                worker.Start();
                worker.Join();
                externalMutex.ReleaseMutex();
            }
            Assert.True(blockedWhileHeld);
        }

        [Fact]
        public async Task CheckForUpdates_InvalidatesStaleStagingState_AndPreservesStableChannelWhileDiscoveringBetaAndAlpha()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            byte[] zipBytes = CreateUniversalZip("4.2.1", Encoding.UTF8.GetBytes("PKG-4.2.1"));
            string hash1 = Sha256Hex(zipBytes);
            bool stableHasUpdate = true;

            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (_, ch) =>
                {
                    if (ch == "stable")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = stableHasUpdate,
                            Update = stableHasUpdate
                                ? new PwfUpdatePayload
                                {
                                    Version = "4.2.1",
                                    Channel = "stable",
                                    DownloadUrl = "https://cdn.pwfauth.com/eo-stable.zip",
                                    Sha256 = hash1,
                                    PackageSizeBytes = zipBytes.Length
                                }
                                : null
                        };
                    }
                    if (ch == "beta")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = true,
                            Update = new PwfUpdatePayload
                            {
                                Version = "4.3.0-beta.2",
                                Channel = "beta",
                                Changelog = "- Beta fix",
                                DownloadUrl = "https://cdn.pwfauth.com/eo-beta.zip",
                                Sha256 = hash1,
                                PackageSizeBytes = zipBytes.Length
                            }
                        };
                    }
                    return new PwfUpdateCheckOutcome
                    {
                        IsResponseReturned = true,
                        Success = true,
                        UpdateAvailable = true,
                        Update = new PwfUpdatePayload
                        {
                            Version = "4.4.0-alpha.1",
                            Channel = "alpha",
                            Changelog = "- Alpha feature",
                            DownloadUrl = "https://cdn.pwfauth.com/eo-alpha.zip",
                            Sha256 = hash1,
                            PackageSizeBytes = zipBytes.Length
                        }
                    };
                }
            };

            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "stale_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-STALE-11111", rememberKey: false)).Success);

            var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });

            using var svc = new AutoUpdateService(
                licensingService: lic,
                integrityVerifier: new FakeVerifierForTests { AllowVerified = true },
                updatesDirectoryOverride: Path.Combine(_tempRoot, "stale_cache"),
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone,
                httpHandlerOverride: handler);

            Assert.True((await svc.CheckForUpdatesAsync()).Snapshot.UpdateAvailable);
            Assert.True((await svc.DownloadUpdateAsync()).Success);
            Assert.NotNull(svc.CurrentState.StagedPackagePath);

            // Server reports Stable up-to-date while Beta & Alpha publish newer previews:
            // Active channel remains "stable", stale staging clears cleanly, and Beta/Alpha are discovered in Channels
            stableHasUpdate = false;
            var secondCheck = await svc.CheckForUpdatesAsync();
            Assert.True(secondCheck.Success);
            Assert.Equal("stable", secondCheck.Snapshot.ReleaseChannel);
            Assert.False(secondCheck.Snapshot.UpdateAvailable);
            Assert.Equal(UpdateStatePhase.UpToDate, secondCheck.Snapshot.Phase);
            Assert.Null(secondCheck.Snapshot.StagedPackagePath);
            Assert.True(secondCheck.Snapshot.Channels[1].Published);
            Assert.True(secondCheck.Snapshot.Channels[1].UpdateAvailable);
            Assert.Equal("4.3.0-beta.2", secondCheck.Snapshot.Channels[1].LatestVersion);
            Assert.True(secondCheck.Snapshot.Channels[2].Published);
            Assert.True(secondCheck.Snapshot.Channels[2].UpdateAvailable);
            Assert.Equal("4.4.0-alpha.1", secondCheck.Snapshot.Channels[2].LatestVersion);
        }

        [Fact]
        public async Task CheckForUpdates_WhenPrimaryOrSecondaryChannelFails_MarksUnavailableWithoutHidingOtherChannels()
        {
            const string testSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var fakeSdk = new FakeLicensingSessionForUpdates
            {
                OnCheckUpdate = (ver, ch) =>
                {
                    if (ch == "stable")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = false,
                            ErrorCode = "SERVER_ERROR",
                            HttpStatusCode = 503,
                            Message = "Stable channel maintenance"
                        };
                    }
                    if (ch == "beta")
                    {
                        return new PwfUpdateCheckOutcome
                        {
                            IsResponseReturned = true,
                            Success = true,
                            UpdateAvailable = true,
                            Update = new PwfUpdatePayload
                            {
                                Version = "4.3.0-beta.1",
                                Channel = "beta",
                                Changelog = "Beta fix",
                                DownloadUrl = "https://pwfauth.com/api/update/download.php?v=4.3.0-beta.1",
                                Sha256 = new string('b', 64),
                                PackageSizeBytes = 1024
                            }
                        };
                    }
                    return new PwfUpdateCheckOutcome { IsResponseReturned = true, Success = true, UpdateAvailable = false };
                }
            };

            using var lic = new PwfLicensingService(
                new DpapiLicenseStore(Path.Combine(_tempRoot, "chan_err_lic"), DataProtectionScope.CurrentUser),
                _ => fakeSdk,
                testSecret);
            Assert.True((await lic.ActivateAsync("KEY-CHANERR-11111", rememberKey: false)).Success);

            using var svc = new AutoUpdateService(
                licensingService: lic,
                integrityVerifier: new FakeVerifierForTests { AllowVerified = true },
                updatesDirectoryOverride: Path.Combine(_tempRoot, "chan_err_upd"),
                installedVersionOverride: "4.2.0",
                distributionOverride: UpdateDistributionKind.Standalone);

            var res = await svc.CheckForUpdatesAsync();
            Assert.False(res.Success);
            Assert.Equal("stable", res.Snapshot.ReleaseChannel);
            Assert.Equal(UpdateStatePhase.Failed, res.Snapshot.Phase);

            // Failed active channel accurately reported as unavailable; beta update and alpha no-release still discovered
            Assert.Equal("Channel Unavailable", res.Snapshot.Channels[0].StatusLabel);
            Assert.Contains("maintenance", res.Snapshot.Channels[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.True(res.Snapshot.Channels[1].Published);
            Assert.True(res.Snapshot.Channels[1].UpdateAvailable);
            Assert.Equal("4.3.0-beta.1", res.Snapshot.Channels[1].LatestVersion);
            Assert.Equal("No Release", res.Snapshot.Channels[2].StatusLabel);
        }
    }
}
