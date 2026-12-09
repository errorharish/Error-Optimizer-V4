using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace BiosOptimizer.Safety.Tests;

public sealed class SecurityHardeningAndIntegrityTests : IDisposable
{
    private readonly string _tempRoot;

    public SecurityHardeningAndIntegrityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"EO_IntegrityTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }
        catch
        {
            // Ignore cleanup locks
        }
    }

    [Fact]
    public void PublicManifestKeyXml_DoesNotContainPrivateRsaParameters()
    {
        string pub = ApplicationIntegrityGuard.PublicManifestKeyXml;
        Assert.Contains("<Modulus>", pub);
        Assert.Contains("<Exponent>", pub);
        Assert.DoesNotContain("<D>", pub);
        Assert.DoesNotContain("<P>", pub);
        Assert.DoesNotContain("<Q>", pub);
        Assert.DoesNotContain("<DP>", pub);
        Assert.DoesNotContain("<DQ>", pub);
        Assert.DoesNotContain("<InverseQ>", pub);
    }

    [Fact]
    public void VerifyInstallationIntegrity_SignedTempRelease_PassesAndIgnoresUserData()
    {
        using var rsa = RSA.Create(2048);
        string pubXml = rsa.ToXmlString(false);

        string appDir = Path.Combine(_tempRoot, "valid_install");
        string coreDir = Path.Combine(appDir, "core");
        Directory.CreateDirectory(coreDir);

        string binA = Path.Combine(appDir, "app_payload.bin");
        string binB = Path.Combine(coreDir, "service_payload.bin");
        File.WriteAllBytes(binA, Encoding.UTF8.GetBytes("protected-host-binary-v4"));
        File.WriteAllBytes(binB, Encoding.UTF8.GetBytes("protected-service-binary-v4"));

        // Simulate local user logs/settings that are NOT in the release manifest
        string userLog = Path.Combine(appDir, "user_diagnostic.log");
        File.WriteAllText(userLog, "user-runtime-state-preserved");

        WriteSignedTestManifest(appDir, rsa,
            ("app_payload.bin", binA),
            ("core/service_payload.bin", binB));

        var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(
            appDir,
            enforceManifestOverride: true,
            publicKeyXml: pubXml);

        Assert.True(report.IsIntegrityVerified, report.DiagnosticSummary);
        Assert.True(report.IsCryptographicallyVerified);
        Assert.Equal(ReleaseIntegrityStatus.Verified, report.Status);
        Assert.Equal(2, report.VerifiedFileCount);
        Assert.Empty(report.Violations);
        // Must NEVER modify or delete user logs/settings
        Assert.True(File.Exists(userLog));
        Assert.Equal("user-runtime-state-preserved", File.ReadAllText(userLog));
    }

    [Fact]
    public void VerifyInstallationIntegrity_TamperedProtectedFile_FailsClosed()
    {
        using var rsa = RSA.Create(2048);
        string pubXml = rsa.ToXmlString(false);

        string appDir = Path.Combine(_tempRoot, "tampered_file");
        Directory.CreateDirectory(appDir);
        string protectedFile = Path.Combine(appDir, "core_engine.dll");
        File.WriteAllBytes(protectedFile, Encoding.UTF8.GetBytes("original-protected-bytes"));

        WriteSignedTestManifest(appDir, rsa, ("core_engine.dll", protectedFile));

        // Tamper with binary after signing
        File.WriteAllBytes(protectedFile, Encoding.UTF8.GetBytes("tampered-payload-bytes!!"));

        var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(
            appDir,
            enforceManifestOverride: true,
            publicKeyXml: pubXml);

        Assert.False(report.IsIntegrityVerified);
        Assert.False(report.IsCryptographicallyVerified);
        Assert.Equal(ReleaseIntegrityStatus.FileHashMismatch, report.Status);
        Assert.NotEmpty(report.Violations);
    }

    [Fact]
    public void VerifyInstallationIntegrity_ForgedOrBadSignature_FailsClosed()
    {
        using var legitimateRsa = RSA.Create(2048);
        using var attackerRsa = RSA.Create(2048);
        string legitimatePubXml = legitimateRsa.ToXmlString(false);

        string appDir = Path.Combine(_tempRoot, "forged_sig");
        Directory.CreateDirectory(appDir);
        string protectedFile = Path.Combine(appDir, "core_engine.dll");
        File.WriteAllBytes(protectedFile, Encoding.UTF8.GetBytes("malicious-replacement"));

        // Attacker signs forged manifest with attacker key
        WriteSignedTestManifest(appDir, attackerRsa, ("core_engine.dll", protectedFile));

        var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(
            appDir,
            enforceManifestOverride: true,
            publicKeyXml: legitimatePubXml);

        Assert.False(report.IsIntegrityVerified);
        Assert.Equal(ReleaseIntegrityStatus.ManifestSignatureInvalid, report.Status);
    }

    [Fact]
    public void VerifyInstallationIntegrity_MissingProtectedFile_FailsClosed()
    {
        using var rsa = RSA.Create(2048);
        string pubXml = rsa.ToXmlString(false);

        string appDir = Path.Combine(_tempRoot, "missing_file");
        Directory.CreateDirectory(appDir);
        string protectedFile = Path.Combine(appDir, "critical.dll");
        File.WriteAllBytes(protectedFile, Encoding.UTF8.GetBytes("critical-data"));

        WriteSignedTestManifest(appDir, rsa, ("critical.dll", protectedFile));
        File.Delete(protectedFile);

        var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(
            appDir,
            enforceManifestOverride: true,
            publicKeyXml: pubXml);

        Assert.False(report.IsIntegrityVerified);
        Assert.Equal(ReleaseIntegrityStatus.FileMissing, report.Status);
    }

    [Fact]
    public void VerifyInstallationIntegrity_MissingManifestWhenEnforced_FailsClosed_AndSkipsWhenDebugNotEnforced()
    {
        string appDir = Path.Combine(_tempRoot, "no_manifest");
        Directory.CreateDirectory(appDir);

        var enforcedReport = ApplicationIntegrityGuard.VerifyInstallationIntegrity(appDir, enforceManifestOverride: true);
        Assert.False(enforcedReport.IsIntegrityVerified);
        Assert.Equal(ReleaseIntegrityStatus.ManifestMissing, enforcedReport.Status);

        var debugReport = ApplicationIntegrityGuard.VerifyInstallationIntegrity(appDir, enforceManifestOverride: false);
        Assert.True(debugReport.IsIntegrityVerified);
        Assert.Equal(ReleaseIntegrityStatus.SkippedNotEnforced, debugReport.Status);
    }

    [Fact]
    public void VerifyInstallationIntegrity_ForbiddenDebugArtifactsInEnforcedRelease_FailsClosed()
    {
        using var rsa = RSA.Create(2048);
        string pubXml = rsa.ToXmlString(false);

        string appDir = Path.Combine(_tempRoot, "debug_leak");
        Directory.CreateDirectory(Path.Combine(appDir, "core"));
        string okFile = Path.Combine(appDir, "payload.bin");
        File.WriteAllBytes(okFile, Encoding.UTF8.GetBytes("clean"));
        WriteSignedTestManifest(appDir, rsa, ("payload.bin", okFile));

        File.WriteAllText(Path.Combine(appDir, "core", "appsettings.Development.json"), "{}");

        var report = ApplicationIntegrityGuard.VerifyInstallationIntegrity(
            appDir,
            enforceManifestOverride: true,
            publicKeyXml: pubXml);

        Assert.False(report.IsIntegrityVerified);
        Assert.Equal(ReleaseIntegrityStatus.ForbiddenArtifactPresent, report.Status);
    }

    [Fact]
    [Trait("Category", "ReleaseArtifacts")]
    public void VerifyInstallationIntegrity_LiveStagingOutputs_PassProductionPublicKeyVerification()
    {
        string repoRoot = FindRepoRoot();
        string stagingRoot = Path.Combine(repoRoot, "publish_staging", "win-x64");
        string standaloneRoot = Path.Combine(repoRoot, "dist", "standalone");

        Assert.True(Directory.Exists(stagingRoot), $"Expected staging dir at {stagingRoot}");
        Assert.True(Directory.Exists(standaloneRoot), $"Expected canonical standalone dir at {standaloneRoot}");
        Assert.True(File.Exists(Path.Combine(standaloneRoot, "ERROR OPTIMIZER V4 Standalone.exe")));
        // Single-process release: the engine is hosted by the app, so no separate core service folder ships.
        Assert.False(Directory.Exists(Path.Combine(stagingRoot, "core")));
        Assert.False(Directory.Exists(Path.Combine(standaloneRoot, "core")));

        var rootReport = ApplicationIntegrityGuard.VerifyInstallationIntegrity(stagingRoot, enforceManifestOverride: true);
        var standaloneReport = ApplicationIntegrityGuard.VerifyInstallationIntegrity(standaloneRoot, enforceManifestOverride: true);

        Assert.True(rootReport.IsIntegrityVerified, rootReport.DiagnosticSummary);
        Assert.True(standaloneReport.IsIntegrityVerified, standaloneReport.DiagnosticSummary);
        Assert.Equal(ReleaseIntegrityStatus.Verified, rootReport.Status);
        Assert.Equal(ReleaseIntegrityStatus.Verified, standaloneReport.Status);
        Assert.True(rootReport.VerifiedFileCount > 10);
        Assert.Equal(rootReport.VerifiedFileCount, standaloneReport.VerifiedFileCount);

        // No CA cert is installed in this environment; must report Unsigned honestly rather than faking Trusted
        Assert.NotEqual(AuthenticodeStatus.Trusted, rootReport.AuthenticodeHostStatus);
        Assert.True(
            rootReport.AuthenticodeHostStatus == AuthenticodeStatus.Unsigned ||
            rootReport.AuthenticodeHostStatus == AuthenticodeStatus.UntrustedOrInvalid);
    }

    private static void WriteSignedTestManifest(string rootDir, RSA rsa, params (string Rel, string Full)[] files)
    {
        var manifest = new ReleaseIntegrityManifest
        {
            Product = "ERROR OPTIMIZER V4",
            Version = "4.2.0-test",
            GeneratedUtc = DateTime.UtcNow.ToString("o"),
            RootRole = "TestInstall"
        };

        foreach (var (rel, full) in files)
        {
            manifest.Files.Add(new ReleaseIntegrityEntry
            {
                RelativePath = rel,
                Sha256 = ApplicationIntegrityGuard.ComputeSha256Hex(full),
                Size = new FileInfo(full).Length,
                Required = true
            });
        }

        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
        byte[] sigBytes = rsa.SignData(jsonBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        File.WriteAllBytes(Path.Combine(rootDir, ApplicationIntegrityGuard.DefaultManifestFileName), jsonBytes);
        File.WriteAllBytes(Path.Combine(rootDir, ApplicationIntegrityGuard.DefaultSignatureFileName), sigBytes);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "ErrorOptimizerSetup.iss")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate repository root from test base directory.");
    }
}
