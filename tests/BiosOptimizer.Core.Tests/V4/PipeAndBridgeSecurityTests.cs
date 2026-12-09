using System;
using System.IO;
using System.Linq;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.IPC.Security;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4;

public sealed class PipeAndBridgeSecurityTests
{
    [Fact]
    public void IpcAuthorizationPolicy_UnauthenticatedCaller_AlwaysDeniedForAllOperations()
    {
        foreach (IpcMessageType msgType in Enum.GetValues<IpcMessageType>())
        {
            bool allowedAsNonAdmin = IpcAuthorizationPolicy.IsAuthorized(msgType, callerAuthenticated: false, isClientAdmin: false, out string deny1);
            bool allowedEvenWithAdminFlag = IpcAuthorizationPolicy.IsAuthorized(msgType, callerAuthenticated: false, isClientAdmin: true, out string deny2);

            Assert.False(allowedAsNonAdmin, $"Unauthenticated non-admin caller was allowed for {msgType}");
            Assert.False(allowedEvenWithAdminFlag, $"Unauthenticated caller was allowed for {msgType}");
            Assert.NotEmpty(deny1);
            Assert.NotEmpty(deny2);
        }
    }

    [Fact]
    public void IpcAuthorizationPolicy_UndefinedEnumValue_FailsClosed()
    {
        var unknown = (IpcMessageType)999999;
        Assert.False(IpcAuthorizationPolicy.IsDefinedMessageType(unknown));
        Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(unknown));
        Assert.False(IpcAuthorizationPolicy.IsAuthorized(unknown, callerAuthenticated: true, isClientAdmin: true, out string reason));
        Assert.Contains("Undefined IPC operation", reason);
    }

    [Theory]
    [InlineData(IpcMessageType.SetServiceStartupType)]
    [InlineData(IpcMessageType.ChangeServiceState)]
    [InlineData(IpcMessageType.DisableStartupItem)]
    [InlineData(IpcMessageType.EnableStartupItem)]
    [InlineData(IpcMessageType.TerminateProcesses)]
    [InlineData(IpcMessageType.ApplyBiosSetting)]
    [InlineData(IpcMessageType.ApplyRegistryTweak)]
    [InlineData(IpcMessageType.RestoreRegistryTweak)]
    [InlineData(IpcMessageType.ApplyRamRegistryValue)]
    [InlineData(IpcMessageType.RollbackRamRegistryValue)]
    [InlineData(IpcMessageType.ApplyGpuRegistryValue)]
    [InlineData(IpcMessageType.RollbackGpuRegistryValue)]
    [InlineData(IpcMessageType.SaveUnifiedSettings)]
    [InlineData(IpcMessageType.ResetUnifiedSettings)]
    [InlineData(IpcMessageType.SetStartupRegistration)]
    [InlineData(IpcMessageType.SaveAutoOptimizeConfig)]
    [InlineData(IpcMessageType.TriggerAutoOptimizeNow)]
    [InlineData(IpcMessageType.DebloatExecuteUnified)]
    [InlineData(IpcMessageType.DebloatUninstallApps)]
    [InlineData(IpcMessageType.DebloatDisableWindowsUpdate)]
    [InlineData(IpcMessageType.DebloatRestoreWindowsUpdate)]
    [InlineData(IpcMessageType.DisableWindowsSecurity)]
    [InlineData(IpcMessageType.RestoreWindowsSecurity)]
    [InlineData(IpcMessageType.ExecuteOneClick)]
    [InlineData(IpcMessageType.ExecuteSystemTool)]
    [InlineData(IpcMessageType.V4ExecuteMaximumPerformancePass)]
    [InlineData(IpcMessageType.V4ExecuteFullOptimization)]
    [InlineData(IpcMessageType.V4RollbackMaximumPerformance)]
    [InlineData(IpcMessageType.WorkloadApply)]
    [InlineData(IpcMessageType.WorkloadRevert)]
    [InlineData(IpcMessageType.ApexExecute)]
    [InlineData(IpcMessageType.ApexRollback)]
    [InlineData(IpcMessageType.ExecuteStartupMasterWorkflows)]
    [InlineData(IpcMessageType.GovernStartupTarget)]
    [InlineData(IpcMessageType.EnforceUniversalLifecycle)]
    [InlineData(IpcMessageType.RestoreAdaptiveProcessAll)]
    [InlineData(IpcMessageType.SetAdaptiveProcessSetting)]
    [InlineData(IpcMessageType.CreateRestorePoint)]
    [InlineData(IpcMessageType.RestoreBackup)]
    [InlineData(IpcMessageType.DeleteBackup)]
    [InlineData(IpcMessageType.RequestUefiReboot)]
    [InlineData(IpcMessageType.ScheduleSystemRestart)]
    [InlineData(IpcMessageType.FlushDnsCache)]
    [InlineData(IpcMessageType.EmulatorDebloatSafeDebloat)]
    [InlineData(IpcMessageType.EmulatorPerfApply)]
    public void IpcAuthorizationPolicy_MutatingOperations_DeniedForNonAdmin_AllowedForAdmin(IpcMessageType mutatingOp)
    {
        Assert.False(IpcAuthorizationPolicy.IsReadOnlyOperation(mutatingOp));
        Assert.True(IpcAuthorizationPolicy.RequiresAdminPrivilege(mutatingOp));

        Assert.False(IpcAuthorizationPolicy.IsAuthorized(mutatingOp, callerAuthenticated: true, isClientAdmin: false, out string denyReason));
        Assert.Contains("requires elevated administrative privileges", denyReason);

        Assert.True(IpcAuthorizationPolicy.IsAuthorized(mutatingOp, callerAuthenticated: true, isClientAdmin: true, out string allowReason));
        Assert.Empty(allowReason);
    }

    [Theory]
    [InlineData(IpcMessageType.GetVersion)]
    [InlineData(IpcMessageType.GetDashboard)]
    [InlineData(IpcMessageType.GetOptimizationScore)]
    [InlineData(IpcMessageType.GetCapabilities)]
    [InlineData(IpcMessageType.GetHardwareInfo)]
    [InlineData(IpcMessageType.GetUnifiedSettings)]
    [InlineData(IpcMessageType.GetWindowsSecurityStatus)]
    [InlineData(IpcMessageType.GetStartupExecutionStatus)]
    [InlineData(IpcMessageType.EvaluateSystemHealth)]
    [InlineData(IpcMessageType.EvaluateAboutCatalog)]
    public void IpcAuthorizationPolicy_ReadOnlyQueries_AllowedForAuthenticatedStandardCaller(IpcMessageType readOp)
    {
        Assert.True(IpcAuthorizationPolicy.IsReadOnlyOperation(readOp));
        Assert.False(IpcAuthorizationPolicy.RequiresAdminPrivilege(readOp));
        Assert.True(IpcAuthorizationPolicy.IsAuthorized(readOp, callerAuthenticated: true, isClientAdmin: false, out string denyReason));
        Assert.Empty(denyReason);
    }

    [Fact]
    public void SourceHardeningContracts_NamedPipeAndWebView2GuardsArePresent()
    {
        string repoRoot = FindRepoRoot();

        string pipeServerPath = Path.Combine(repoRoot, "src", "BiosOptimizer.Service", "NamedPipeServer.cs");
        string pipeCode = File.ReadAllText(pipeServerPath);
        Assert.Contains("bool callerAuthenticated = false;", pipeCode);
        Assert.Contains("bool isClientAdmin = false;", pipeCode);
        Assert.Contains("IpcAuthorizationPolicy.IsAuthorized", pipeCode);
        Assert.Contains("ApplicationIntegrityGuard.VerifyCurrentProcessReleaseIntegrity()", pipeCode);
        Assert.DoesNotContain("bool isClientAdmin = true;", pipeCode);

        string mainWindowPath = Path.Combine(repoRoot, "prototype_standalone", "host", "MainWindow.xaml.cs");
        string mainWindowCode = File.ReadAllText(mainWindowPath);
        Assert.Contains("AreHostObjectsAllowed = false", mainWindowCode);
        Assert.Contains("e.Source", mainWindowCode);
        Assert.Contains("VirtualHostName", mainWindowCode);
        Assert.Contains("MaxDepth = 32", mainWindowCode);

        string releaseDir = Path.Combine(repoRoot, "dist", "release");
        string standaloneDir = Path.Combine(repoRoot, "dist", "standalone");
        Assert.True(File.Exists(Path.Combine(releaseDir, "ERROR OPTIMIZER V4 SETUP.exe")));
        Assert.True(File.Exists(Path.Combine(standaloneDir, "ERROR OPTIMIZER V4 Standalone.exe")));
        Assert.False(Directory.Exists(Path.Combine(repoRoot, "dist", "win-x64")),
            "Legacy competing dist\\win-x64 directory must not exist.");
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
