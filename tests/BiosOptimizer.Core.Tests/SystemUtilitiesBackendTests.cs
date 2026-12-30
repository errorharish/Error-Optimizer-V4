using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests;

public class SystemUtilitiesBackendTests
{
    private sealed class StubPackageManager : IPackageManager
    {
        public List<InstalledPackage> GetInstalledPackages() => new();
        public InstalledPackage? GetPackage(string name) => null;
        public InstalledPackage? GetPackage(string name, bool activeUserOnly) => null;
        public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };
        public bool RemovePackage(string fullName, bool allUsers) => false;
        public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers) => new(false, false, "Stub", "0x0", "Stub");
        public bool RestorePackage(string familyName) => false;
    }

    [Fact]
    public void NetworkDiagnosticsService_DetectInterfaces_ReturnsValidAdapterAndTrafficStats()
    {
        var adapters = new NetworkDiagnosticsService().DetectInterfaces();
        Assert.NotNull(adapters);
        foreach (var adapter in adapters)
        {
            Assert.False(string.IsNullOrWhiteSpace(adapter.Name));
            Assert.True(adapter.BytesReceived >= 0);
            Assert.True(adapter.BytesSent >= 0);
            Assert.True(adapter.UnicastPacketsReceived >= 0);
            Assert.True(adapter.UnicastPacketsSent >= 0);
        }
    }

    [Fact]
    public async Task InstalledApplicationsService_ScansRealProgramsAndFeaturesRegistry()
    {
        var svc = new InstalledApplicationsService(new StubPackageManager());
        var res = await svc.ScanInstalledApplicationsAsync();
        Assert.NotNull(res);
        Assert.NotNull(res.Apps);
        Assert.NotEmpty(res.Apps);
        Assert.All(res.Apps.Take(20), app =>
        {
            Assert.False(string.IsNullOrWhiteSpace(app.AppKey));
            Assert.False(string.IsNullOrWhiteSpace(app.Name));
        });
    }

    [Fact]
    public async Task InstalledApplicationsService_RejectsUnconfirmedUninstall()
    {
        var svc = new InstalledApplicationsService(new StubPackageManager());
        var res = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
        {
            AppKeys = new() { "REG:HKLM:NonExistentApp" },
            Confirmed = false
        });
        Assert.False(res.Success);
    }
}
