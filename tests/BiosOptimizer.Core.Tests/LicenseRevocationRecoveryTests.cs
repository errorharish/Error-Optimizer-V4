#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Licensing;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests;

public sealed class LicenseRevocationRecoveryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _statePath;

    public LicenseRevocationRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "eo-revocation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _statePath = Path.Combine(_tempDir, "license-revocation-recovery.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Theory]
    [InlineData(LicenseActivationStatus.Expired, true)]
    [InlineData(LicenseActivationStatus.InvalidKey, true)]
    [InlineData(LicenseActivationStatus.Banned, true)]
    [InlineData(LicenseActivationStatus.SessionTerminated, true)]
    [InlineData(LicenseActivationStatus.HwidMismatch, true)]
    [InlineData(LicenseActivationStatus.NetworkError, false)]
    [InlineData(LicenseActivationStatus.Unactivated, false)]
    [InlineData(LicenseActivationStatus.Validating, false)]
    [InlineData(LicenseActivationStatus.Maintenance, false)]
    [InlineData(LicenseActivationStatus.Active, false)]
    public void IsRevocationOrExpiryStatus_ClassifiesCorrectly(LicenseActivationStatus status, bool expected)
    {
        Assert.Equal(expected, LicenseRevocationRecoveryCoordinator.IsRevocationOrExpiryStatus(status));
    }

    [Fact]
    public async Task ExpiredLicense_StopsEngines_RestoresBackups_AndIsIdempotent()
    {
        int stopCalls = 0;
        int restoreCalls = 0;
        var coordinator = new LicenseRevocationRecoveryCoordinator(
            _statePath,
            _ => { stopCalls++; return Task.FromResult(new List<string> { "AutoOptimize", "AI.ProcessKiller", "AI.Workload", "AI.PowerPlan" }); },
            _ => { restoreCalls++; return Task.FromResult(new RevocationRollbackOutcome { RestoredItems = { "Registry:TestKey" } }); });

        var expired = new LicenseStateSnapshot { IsLicensed = false, Status = LicenseActivationStatus.Expired, FailureReason = "License expired" };
        var r1 = await coordinator.HandleLicenseStateChangedAsync(expired);
        var r2 = await coordinator.HandleLicenseStateChangedAsync(expired);

        Assert.Equal("Completed", r1.State);
        Assert.True(r1.AuthorizationLocked);
        Assert.True(coordinator.IsAuthorizationLocked);
        Assert.Equal(4, r1.EnginesStopped.Count);
        Assert.Single(r1.RestoredItems);
        Assert.Equal(1, stopCalls);
        Assert.Equal(1, restoreCalls);
        Assert.Equal(r1.RevocationEventId, r2.RevocationEventId);
    }

    [Fact]
    public async Task TransientNetworkError_DoesNotLockOrRollback()
    {
        int stopCalls = 0;
        int restoreCalls = 0;
        var coordinator = new LicenseRevocationRecoveryCoordinator(
            _statePath,
            _ => { stopCalls++; return Task.FromResult(new List<string>()); },
            _ => { restoreCalls++; return Task.FromResult(new RevocationRollbackOutcome()); });

        var netErr = new LicenseStateSnapshot { IsLicensed = false, Status = LicenseActivationStatus.NetworkError, FailureReason = "Timeout" };
        var r = await coordinator.HandleLicenseStateChangedAsync(netErr);

        Assert.Equal("Idle", r.State);
        Assert.False(r.AuthorizationLocked);
        Assert.False(coordinator.IsAuthorizationLocked);
        Assert.Equal(0, stopCalls);
        Assert.Equal(0, restoreCalls);
    }

    [Fact]
    public async Task InterruptedRecovery_ResumesSafelyOnRestart_AndRenewalUnlocksCleanly()
    {
        // Simulate crash mid-rollback persisted on disk
        var crashed = new LicenseRevocationRecoveryReport
        {
            State = "InProgress",
            AuthorizationLocked = true,
            RevocationEventId = "evt-crash-1",
            TriggerStatus = "Banned",
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        File.WriteAllText(_statePath, JsonSerializer.Serialize(crashed));

        int restoreCalls = 0;
        var coordinator = new LicenseRevocationRecoveryCoordinator(
            _statePath,
            _ => Task.FromResult(new List<string> { "AutoOptimize" }),
            _ =>
            {
                restoreCalls++;
                return Task.FromResult(new RevocationRollbackOutcome
                {
                    RestoredItems = { "PowerPlan:Balanced" },
                    NonReversibleItems = { "TempCleanup:DeletedFiles" }
                });
            });

        Assert.True(coordinator.IsAuthorizationLocked);

        var resumed = await coordinator.HandleLicenseStateChangedAsync(
            new LicenseStateSnapshot { IsLicensed = false, Status = LicenseActivationStatus.Banned });

        Assert.Equal(1, restoreCalls);
        Assert.Equal("evt-crash-1", resumed.RevocationEventId);
        Assert.Equal("Partial", resumed.State);
        Assert.Single(resumed.NonReversibleItems);

        // Renewal clears lock without triggering another rollback
        var renewed = await coordinator.HandleLicenseStateChangedAsync(
            new LicenseStateSnapshot { IsLicensed = true, Status = LicenseActivationStatus.Active });

        Assert.Equal("Idle", renewed.State);
        Assert.False(renewed.AuthorizationLocked);
        Assert.False(coordinator.IsAuthorizationLocked);
        Assert.Equal(1, restoreCalls);
    }
}
